using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal static class UpdateDownloadTests
    {
        private static int assertions;
        private static string temporary;
        private static readonly Version ReleaseVersion = UpdateClient.NormalizeVersion(Assembly.GetExecutingAssembly().GetName().Version);
        private const string PackageName = "WechatMentions-0.6.0-win-x64.zip";
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        private static void Check(bool value, string message)
        { assertions++; if (!value) throw new Exception("FAILED: " + message); }

        private static void Reject(Action action, string code, string message)
        {
            try { action(); }
            catch (UpdateException error) { Check(error.Code == code, message + " (actual " + error.Code + ")"); return; }
            throw new Exception("FAILED: accepted " + message);
        }

        private sealed class Transport : IUpdateTransport
        {
            internal readonly Dictionary<string, Func<UpdateHttpResponse>> Responses = new Dictionary<string, Func<UpdateHttpResponse>>(StringComparer.Ordinal);
            internal readonly List<string> Requests = new List<string>();
            internal void Add(string url, byte[] data)
            { Responses[url] = delegate { return Response(200, data); }; }
            public UpdateHttpResponse Send(Uri uri, bool metadata, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Check(metadata == (uri.Host == "api.github.com"), "metadata headers only on metadata origin");
                Requests.Add(uri.AbsoluteUri);
                Func<UpdateHttpResponse> result;
                if (!Responses.TryGetValue(uri.AbsoluteUri, out result)) throw new Exception("Unexpected synthetic URL: " + uri.Host);
                return result();
            }
        }

        private sealed class ProgressCapture : IProgress<UpdateProgress>
        {
            internal readonly HashSet<string> Phases = new HashSet<string>();
            public void Report(UpdateProgress progress)
            { Check(progress.Completed >= 0 && progress.Total >= progress.Completed, "progress bounded"); Phases.Add(progress.Phase); }
        }

        private sealed class CancelStream : MemoryStream
        {
            private readonly CancellationTokenSource cancellation;
            internal CancelStream(byte[] data, CancellationTokenSource cancellation) : base(data) { this.cancellation = cancellation; }
            public override int Read(byte[] buffer, int offset, int count)
            { int result = base.Read(buffer, offset, count); cancellation.Cancel(); return result; }
        }

        private static UpdateHttpResponse Response(int status, byte[] data)
        { return new UpdateHttpResponse { Status = status, Length = data.Length, Body = new MemoryStream(data) }; }

        private static string DirectoryName(string name)
        { string result = Path.Combine(temporary, name + "-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(result); return result; }

        private static string Hash(byte[] data)
        { using (SHA256 hash = SHA256.Create()) return UpdatePackage.Hex(hash.ComputeHash(data)); }

        private static byte[] Bytes(string text) { return Utf8.GetBytes(text); }

        private static string Json(string tag, bool draft, bool prerelease, object[] assets)
        {
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object> {
                { "tag_name", tag }, { "draft", draft }, { "prerelease", prerelease }, { "body", "合成更新说明" }, { "assets", assets }
            });
        }

        private static object Asset(string name, long size, string tag, string digest)
        {
            return new Dictionary<string, object> { { "name", name }, { "size", size }, { "state", "uploaded" },
                { "browser_download_url", "https://github.com/" + UpdateClient.Repository + "/releases/download/" + tag + "/" + name }, { "digest", digest } };
        }

        private static void MetadataTests()
        {
            Version version;
            Check(UpdateClient.TryParseStableVersion("v0.10.2", out version) && version > new Version(0, 9, 9, 0), "numeric version order");
            foreach (string tag in new[] { "0.6.0", "v0.6.0-rc1", "v0.6.0+1", "v0.6", "v00.6.0", "v0.6.0.1", "v65536.0.0", "v1.2.3\n" })
                Check(!UpdateClient.TryParseStableVersion(tag, out version), "reject unstable version " + tag);
            Check(UpdateClient.ParseRelease(Json("v0.5.3", false, false, new object[0])).Version == new Version(0, 5, 3, 0), "old no-updater release still parsed");
            Check(UpdateClient.ParseRelease(Json("v0.6.0", true, false, new object[0])) == null, "ignore draft");
            Check(UpdateClient.ParseRelease(Json("v0.6.0", false, true, new object[0])) == null, "ignore prerelease");
            Check(UpdateClient.ParseRelease(Json("v0.6.0-rc1", false, false, new object[0])) == null, "ignore nonstable tag");
            Reject(delegate { UpdateClient.ParseRelease("{"); }, "metadata_invalid", "invalid JSON");
            object asset = Asset(PackageName, 1, "v0.6.0", null);
            Reject(delegate { UpdateClient.ParseRelease(Json("v0.6.0", false, false, new[] { asset, asset })); }, "duplicate_asset", "duplicate package assets");
            Reject(delegate { UpdateClient.ParseRelease(Json("v0.6.0", false, false, new[] { Asset(PackageName, UpdateClient.MaximumPackageBytes + 1, "v0.6.0", null) })); }, "asset_size", "oversize metadata asset");
            Reject(delegate { UpdateClient.ParseRelease(Json("v0.6.0", false, false, new[] { Asset(PackageName, 1, "v0.6.0", "md5:abc") })); }, "asset_digest", "unsupported digest");
            Dictionary<string, object> unsafeAsset = (Dictionary<string, object>)Asset(PackageName, 1, "v0.6.0", null);
            unsafeAsset["browser_download_url"] = "https://github.com/other/project/releases/download/v0.6.0/" + PackageName;
            Reject(delegate { UpdateClient.ParseRelease(Json("v0.6.0", false, false, new object[] { unsafeAsset })); }, "unsafe_source", "wrong repository");
            foreach (string url in new[] { "http://github.com/a", "https://github.com.evil.test/a", "https://user@release-assets.githubusercontent.com/a", "https://release-assets.githubusercontent.com:444/a", "https://objects.githubusercontent.com/a#x", "https://api.github.com/other" })
                Check(!UpdateClient.IsTrustedUri(new Uri(url), false), "reject untrusted redirect URL");
            Check(UpdateClient.IsTrustedUri(new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1?sig=synthetic"), false), "allow official signed asset CDN URL");
            HttpWebRequest request = UpdateWebTransport.CreateRequest(new Uri(UpdateClient.MetadataUrl), true);
            Check(!request.AllowAutoRedirect && !request.UseDefaultCredentials && !request.PreAuthenticate && request.Credentials == null && request.CookieContainer == null, "HTTP does not forward credentials or follow redirects automatically");
            Check(request.Headers["Authorization"] == null && request.UserAgent == "WechatMentions-Updater", "only fixed anonymous user agent");
            Check(request.Timeout == 30000 && request.ReadWriteTimeout == 30000, "bounded network timeout");

            Transport transport = new Transport();
            transport.Add(UpdateClient.MetadataUrl, Bytes(Json("v0.5.3", false, false, new object[0])));
            UpdateClient client = new UpdateClient(transport, ReleaseVersion);
            Check(client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult().Version < ReleaseVersion, "current0.6 compares older public release safely");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { return Response(404, new byte[0]); };
            Check(client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult() == null, "no published release");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { return Response(429, new byte[0]); };
            Reject(delegate { client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); }, "rate_limited", "rate limiting");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { return new UpdateHttpResponse { Status = 200, Length = 3 * 1024 * 1024, Body = new MemoryStream() }; };
            Reject(delegate { client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); }, "response_limit", "bounded metadata response");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { return new UpdateHttpResponse { Status = 302, Location = "https://example.invalid/metadata", Body = new MemoryStream() }; };
            Reject(delegate { client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); }, "unsafe_redirect", "metadata redirect rejected before second request");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { throw new WebException("synthetic timeout", WebExceptionStatus.Timeout); };
            Reject(delegate { client.CheckAsync(CancellationToken.None).GetAwaiter().GetResult(); }, "network_timeout", "network timeout safe error");
            CancellationTokenSource canceled = new CancellationTokenSource(); canceled.Cancel();
            try { client.CheckAsync(canceled.Token).GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { Check(true, "check cancellation"); }
        }

        private static string Fixture()
        {
            string root = DirectoryName("payload");
            File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(root, "WechatMentions.exe"));
            File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(root, "WechatMentions.Updater.exe"));
            string[] files = { "WechatMentions.exe.config", "WechatMentions.Updater.exe.config", "reader/WechatMentions.Reader.exe",
                "reader/_internal/base_library.zip", "reader/ffmpeg/ffmpeg.exe", "reader/_internal/python310.dll", "docs/usage.md", "licenses/Example/LICENSE", "使用说明.md" };
            foreach (string name in files)
            {
                string path = Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, "Synthetic fixture; not executable and contains no user data.", Utf8);
            }
            Manifest(root);
            return root;
        }

        private static void Manifest(string root)
        {
            List<string> lines = new List<string>();
            foreach (string path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            {
                string relative = path.Substring(root.Length + 1).Replace('\\', '/');
                if (relative == "SHA256.txt") continue;
                lines.Add(UpdatePackage.Sha256(path) + "  " + relative);
            }
            lines.Sort(StringComparer.Ordinal);
            File.WriteAllText(Path.Combine(root, "SHA256.txt"), String.Join("\r\n", lines) + "\r\n", Utf8);
        }

        private static byte[] Archive(string root)
        {
            using (MemoryStream data = new MemoryStream())
            {
                using (ZipArchive zip = new ZipArchive(data, ZipArchiveMode.Create, true))
                    foreach (string path in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                    {
                        ZipArchiveEntry entry = zip.CreateEntry(path.Substring(root.Length + 1).Replace('\\', '/'));
                        using (Stream output = entry.Open()) { byte[] body = File.ReadAllBytes(path); output.Write(body, 0, body.Length); }
                    }
                return data.ToArray();
            }
        }

        private static void PackageTests()
        {
            foreach (string path in new[] { "../file", "/root", "C:/evil", "reader/a:stream", "reader//x", "reader/./x", "reader/..\\x", "reader/CON.txt", "reader/LPT¹", "reader/a. ", "reader/a.", "reader/a?", "reader/a\n" })
                Reject(delegate { UpdatePackage.SafeRelativePath(path); }, "unsafe_path", "unsafe path");
            Check(UpdatePackage.SafeRelativePath("reader\\_internal\\test.dll") == "reader/_internal/test.dll", "canonical Windows separators");
            Check(!UpdatePackage.IsWithin(temporary + "-neighbor", temporary) && !UpdatePackage.IsWithin(temporary, temporary), "within is strict and segment aware");
            string root = Fixture();
            Dictionary<string, string> checkedFiles = UpdatePackage.ValidateDirectory(root, ReleaseVersion);
            Check(checkedFiles.ContainsKey("SHA256.txt") && !UpdatePackage.ReadManifest(root).ContainsKey("SHA256.txt"), "validated map includes computed manifest hash");
            using (CancellationTokenSource canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                try { UpdatePackage.Sha256(Path.Combine(root, "WechatMentions.exe"), canceled.Token); throw new Exception("hash cancellation ignored"); }
                catch (OperationCanceledException) { Check(true, "file hashing observes cancellation"); }
            }
            Reject(delegate { UpdatePackage.ValidateDirectory(root, new Version(0, 6, 1, 0)); }, "program_version", "mismatched PE version");
            Reject(delegate { UpdatePackage.ValidateDirectory(root, new Version(0, 5, 3, 0)); }, "unsupported_version", "old package unsupported for online install");
            File.AppendAllText(Path.Combine(root, "docs", "usage.md"), "tampered");
            Reject(delegate { UpdatePackage.ValidateDirectory(root, ReleaseVersion); }, "file_checksum", "modified manifest file");
            Manifest(root);
            File.WriteAllText(Path.Combine(root, "docs", "extra.md"), "unlisted");
            Reject(delegate { UpdatePackage.ValidateDirectory(root, ReleaseVersion); }, "manifest_coverage", "unlisted file");
            File.Delete(Path.Combine(root, "docs", "extra.md"));
            File.Copy(Path.Combine(root, "WechatMentions.exe"), Path.Combine(root, "reader", "evil.exe")); Manifest(root);
            Reject(delegate { UpdatePackage.ValidateDirectory(root, ReleaseVersion); }, "unexpected_executable", "unknown executable");
            File.Delete(Path.Combine(root, "reader", "evil.exe"));
            File.WriteAllText(Path.Combine(root, "docs", "run.ps1"), "synthetic"); Manifest(root);
            Reject(delegate { UpdatePackage.ValidateDirectory(root, ReleaseVersion); }, "unexpected_file", "script payload");
            File.Delete(Path.Combine(root, "docs", "run.ps1"));
            File.Delete(Path.Combine(root, "WechatMentions.Updater.exe.config")); Manifest(root);
            Reject(delegate { UpdatePackage.ValidateDirectory(root, ReleaseVersion); }, "required_file", "missing updater config");
            File.AppendAllText(Path.Combine(root, "SHA256.txt"), new string('0', 64) + "  reader/WechatMentions.Reader.exe\r\n");
            Reject(delegate { UpdatePackage.ReadManifest(root); }, "manifest_invalid", "duplicate manifest entry");

            ZipReject(new[] { "../evil" }, null, "unsafe_path");
            ZipReject(new[] { "reader/A.dll", "reader/a.dll" }, null, "duplicate_path");
            ZipReject(new[] { "reader\\a.dll", "reader/a.dll" }, null, "duplicate_path");
            ZipReject(new[] { "reader/data", "reader/data/file.txt" }, null, "path_collision");
            ZipReject(new[] { "reader/link.txt" }, new[] { unchecked((int)0xA1FF0000) }, "unsafe_link");
            ZipReject(new[] { "reader/link.txt" }, new[] { (int)FileAttributes.ReparsePoint }, "unsafe_link");
            ZipReject(new[] { "reader/dir/" }, null, "package_limit");
            ZipReject(new[] { "reader/extra.exe" }, null, "unexpected_executable");
            ZipReject(new[] { "reader/extra.zip" }, null, "unexpected_file");
            byte[] bomb = new byte[3 * 1024 * 1024];
            string bombPath = Path.Combine(temporary, "bomb.zip");
            using (ZipArchive zip = ZipFile.Open(bombPath, ZipArchiveMode.Create))
            using (Stream output = zip.CreateEntry("docs/bomb.txt", CompressionLevel.Optimal).Open()) output.Write(bomb, 0, bomb.Length);
            Reject(delegate { UpdatePackage.Extract(bombPath, DirectoryName("bomb-result"), null, CancellationToken.None); }, "package_limit", "compression bomb ratio");
        }

        private static void ZipReject(string[] names, int[] attributes, string code)
        {
            string archive = Path.Combine(temporary, "unsafe-" + Guid.NewGuid().ToString("N") + ".zip");
            using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
                for (int index = 0; index < names.Length; index++)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(names[index]);
                    if (attributes != null) entry.ExternalAttributes = attributes[index];
                    using (Stream output = entry.Open()) output.WriteByte(42);
                }
            string target = DirectoryName("unsafe-result");
            Reject(delegate { UpdatePackage.Extract(archive, target, null, CancellationToken.None); }, code, "ZIP " + code);
            Check(Directory.GetFiles(target, "*", SearchOption.AllDirectories).Length == 0, "invalid ZIP rejected before writing files");
        }

        private static UpdateRelease Release(byte[] package, out byte[] checksum)
        {
            string tag = "v" + ReleaseVersion.ToString(3);
            string name = "WechatMentions-" + ReleaseVersion.ToString(3) + "-win-x64.zip";
            checksum = Bytes(Hash(package) + "  " + name + "\r\n");
            return UpdateClient.ParseRelease(Json(tag, false, false, new[] {
                Asset(name, package.LongLength, tag, "sha256:" + Hash(package)),
                Asset(name + ".sha256", checksum.LongLength, tag, "sha256:" + Hash(checksum))
            }));
        }

        private static void DownloadTests()
        {
            byte[] package = Archive(Fixture());
            byte[] checksum;
            UpdateRelease release = Release(package, out checksum);
            Transport transport = new Transport();
            transport.Add(release.Package.Url, package);
            transport.Add(release.Checksum.Url, checksum);
            UpdateClient client = new UpdateClient(transport, new Version(0, 5, 3, 0));
            string stage = DirectoryName("staging");
            ProgressCapture progress = new ProgressCapture();
            PreparedUpdate prepared = client.DownloadAsync(release, stage, progress, CancellationToken.None).GetAwaiter().GetResult();
            Check(prepared.Version == ReleaseVersion && prepared.PackageSha256 == Hash(package), "valid download and complete package validation");
            Check(progress.Phases.Contains("downloading") && progress.Phases.Contains("verifying") && progress.Phases.Contains("extracting"), "all progress phases reported");
            string external = DirectoryName("unowned"); File.WriteAllText(Path.Combine(external, "keep.txt"), "keep");
            client.CleanupPrepared(new PreparedUpdate { SessionDirectory = external });
            Check(File.Exists(Path.Combine(external, "keep.txt")), "cleanup ignores forged session path");
            client.CleanupPrepared(prepared);
            Check(!Directory.Exists(prepared.SessionDirectory), "cleanup removes owned successful session");

            string cdn = "https://release-assets.githubusercontent.com/github-production-release-asset/1?sig=synthetic";
            transport.Responses[release.Package.Url] = delegate { return new UpdateHttpResponse { Status = 302, Location = cdn, Body = new MemoryStream() }; };
            transport.Add(cdn, package);
            prepared = client.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(transport.Requests.Contains(cdn), "validated official CDN redirect succeeds");
            client.CleanupPrepared(prepared);
            transport.Responses[release.Package.Url] = delegate { return new UpdateHttpResponse { Status = 302, Location = "https://example.invalid/steal", Body = new MemoryStream() }; };
            Reject(delegate { client.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "unsafe_redirect", "untrusted redirect download");
            Check(Directory.GetDirectories(stage).Length == 0, "failed download session cleaned");
            transport.Responses[release.Package.Url] = delegate { return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = new MemoryStream(new byte[1]) }; };
            Reject(delegate { client.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "download_size", "truncated body");
            transport.Add(release.Package.Url, package);
            byte[] wrong = (byte[])checksum.Clone(); wrong[0] = wrong[0] == (byte)'0' ? (byte)'1' : (byte)'0';
            release.Checksum.Digest = null; transport.Add(release.Checksum.Url, wrong);
            Reject(delegate { client.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "package_checksum", "package checksum mismatch");
            transport.Add(release.Checksum.Url, checksum); release.Package.Digest = "sha256:" + new string('0', 64);
            Reject(delegate { client.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "asset_digest", "GitHub digest mismatch");
            release.Package.Digest = "sha256:" + Hash(package);
            CancellationTokenSource cancellation = new CancellationTokenSource();
            transport.Responses[release.Package.Url] = delegate { return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = new CancelStream(package, cancellation) }; };
            try { client.DownloadAsync(release, stage, null, cancellation.Token).GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
            catch (OperationCanceledException) { Check(Directory.GetDirectories(stage).Length == 0, "canceled download cleans only own stage"); }
            UpdateClient current = new UpdateClient(transport, ReleaseVersion);
            Reject(delegate { current.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "not_newer", "same-version install rejected");
            release.Version = new Version(0, 5, 3, 0); release.Tag = "v0.5.3";
            Reject(delegate { current.DownloadAsync(release, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "not_newer", "downgrade install rejected");
            UpdateRelease missing = UpdateClient.ParseRelease(Json("v0.6.0", false, false, new object[0]));
            Reject(delegate { client.DownloadAsync(missing, stage, null, CancellationToken.None).GetAwaiter().GetResult(); }, "asset_missing", "missing required download assets");
            Reject(delegate { UpdateClient.ParseChecksum(Bytes(new string('0', 64) + "  wrong.zip"), PackageName); }, "checksum_invalid", "checksum wrong filename");
            Check(File.Exists(Path.Combine(external, "keep.txt")), "failure cases retain unrelated user files");
        }

        private static int Main()
        {
            temporary = Path.Combine(Path.GetTempPath(), "WechatMentions-update-download-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                Check(ReleaseVersion >= new Version(0, 6, 0, 0), "fixture supports the current release format");
                MetadataTests(); PackageTests(); DownloadTests();
                Console.WriteLine("UpdateDownload: " + assertions + " assertions passed (synthetic offline fixtures).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
        }
    }
}
