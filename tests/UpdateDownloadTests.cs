using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        { Interlocked.Increment(ref assertions); if (!value) throw new Exception("FAILED: " + message); }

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
            internal Action<Uri, bool, CancellationToken> BeforeSend;
            internal void Add(string url, byte[] data)
            { Responses[url] = delegate { return Response(200, data); }; }
            public UpdateHttpResponse Send(Uri uri, bool metadata, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Check(metadata == (uri.Host == "api.github.com" || (uri.Host == "gitee.com" && uri.AbsolutePath.StartsWith("/api/v5/", StringComparison.Ordinal))),
                    "metadata headers only on metadata origin");
                lock (Requests) Requests.Add(uri.AbsoluteUri);
                if (BeforeSend != null) BeforeSend(uri, metadata, token);
                Func<UpdateHttpResponse> result;
                if (!Responses.TryGetValue(uri.AbsoluteUri, out result)) throw new Exception("Unexpected synthetic URL: " + uri.Host);
                return result();
            }
        }

        private sealed class ProgressCapture : IProgress<UpdateProgress>
        {
            internal readonly HashSet<string> Phases = new HashSet<string>();
            internal readonly List<UpdateChannel> SwitchingSources = new List<UpdateChannel>();
            public void Report(UpdateProgress progress)
            {
                Check(progress.Completed >= 0 && progress.Total >= progress.Completed, "progress bounded");
                Phases.Add(progress.Phase);
                if (progress.Phase == "switching") SwitchingSources.Add(progress.Source);
            }
        }

        private sealed class SyntheticProxy : IWebProxy
        {
            internal Uri Target;
            internal bool Bypass;
            internal int ResolveCalls;
            public ICredentials Credentials { get; set; }
            public Uri GetProxy(Uri destination) { ResolveCalls++; return Target ?? destination; }
            public bool IsBypassed(Uri host) { ResolveCalls++; return Bypass; }
        }

        private static void NetworkRouteTests()
        {
            Uri metadataUri = new Uri(UpdateClient.GiteeMetadataUrl);
            Uri cdnUri = new Uri("https://foruda.gitee.com/attach_file/synthetic/package.zip?signature=synthetic");
            foreach (Uri uri in new[] { metadataUri, cdnUri })
            {
                int proxyQueries = 0, requests = 0;
                UpdateWebTransport direct = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    requests++;
                    Check(request.RequestUri == uri && route == null, "Gitee official requests use the same URI directly first");
                    Check(request.Timeout == (uri == metadataUri ? 3000 : 5000) && request.ReadWriteTimeout == 30000,
                        "direct header deadline is short while body reads retain their timeout");
                    Check(!request.AllowAutoRedirect && request.Credentials == null && !request.UseDefaultCredentials &&
                        !request.PreAuthenticate && request.CookieContainer == null && request.Headers["Authorization"] == null,
                        "direct route remains anonymous and redirects remain validated by client");
                    return Response(200, new byte[0]);
                }, delegate(Uri uriToResolve) { proxyQueries++; throw new Exception("Successful direct request must not inspect system proxy."); });
                using (direct.Send(uri, uri == metadataUri, CancellationToken.None)) { }
                Check(requests == 1 && proxyQueries == 0, "successful Gitee direct route avoids proxy/PAC resolution");
            }
            foreach (string unsafeUrl in new[] { "http://gitee.com/a", "https://gitee.com:444/a", "https://gitee.com.evil.test/a",
                "https://user@gitee.com/a", "https://gitee.com/a#fragment", "https://api.github.com/a", "https://foruda.gitee.com.evil.test/a" })
                Check(!UpdateWebTransport.PreferDirect(new Uri(unsafeUrl)), "direct routing is limited to exact anonymous Gitee HTTPS hosts");

            SyntheticProxy configured = new SyntheticProxy { Target = new Uri("http://synthetic-user:synthetic-password@127.0.0.1:8888"),
                Credentials = new NetworkCredential("synthetic-user", "synthetic-password") };
            IWebProxy anonymous = UpdateWebTransport.ResolveSystemProxy(metadataUri, configured);
            Check(anonymous != null && anonymous.Credentials == null && String.IsNullOrEmpty(anonymous.GetProxy(metadataUri).UserInfo),
                "proxy snapshot contains neither credentials nor URI user information");
            Check(configured.Credentials != null && !String.IsNullOrEmpty(configured.Target.UserInfo), "system proxy is never mutated");
            Check(UpdateWebTransport.ResolveSystemProxy(metadataUri, null) == null, "absent system proxy is recognized as direct");
            Check(UpdateWebTransport.ResolveSystemProxy(metadataUri, new SyntheticProxy { Bypass = true }) == null,
                "bypass policy is recognized as direct");
            Check(UpdateWebTransport.ResolveSystemProxy(metadataUri, new SyntheticProxy { Target = metadataUri }) == null,
                "proxy resolver returning destination is recognized as direct");

            int githubRequests = 0;
            SyntheticProxy nativeProxy = new SyntheticProxy { Target = new Uri("http://127.0.0.1:8888") };
            UpdateWebTransport github = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                githubRequests++;
                Check(route == nativeProxy, "GitHub preserves native system proxy instance");
                Check(nativeProxy.ResolveCalls == 0, "GitHub does not eagerly resolve PAC (observed calls " + nativeProxy.ResolveCalls + ")");
                Check(request.Timeout == 30000, "GitHub preserves original request timeout");
                return Response(200, new byte[0]);
            }, delegate(Uri uri) { throw new Exception("GitHub must not flatten system PAC into a proxy snapshot."); }, () => nativeProxy);
            using (github.Send(new Uri(UpdateClient.MetadataUrl), true, CancellationToken.None)) { }
            Check(githubRequests == 1, "GitHub has no new direct/proxy retry cycle");
            IWebProxy freshProxy = UpdateWebTransport.CreateSystemProxy(), secondProxy = UpdateWebTransport.CreateSystemProxy();
            Check(freshProxy != null && secondProxy != null && !Object.ReferenceEquals(freshProxy, secondProxy) &&
                freshProxy.Credentials == null && secondProxy.Credentials == null,
                "native system proxies are independent anonymous instances without changing global proxy credentials");

            foreach (WebExceptionStatus status in new[] { WebExceptionStatus.ConnectFailure, WebExceptionStatus.NameResolutionFailure, WebExceptionStatus.Timeout })
            {
                int requests = 0, resolutions = 0;
                HttpWebRequest initial = null;
                UpdateWebTransport fallback = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    requests++;
                    if (requests == 1) { initial = request; throw new WebException("Synthetic availability failure.", status); }
                    Check(request != initial && request.RequestUri == initial.RequestUri && route == anonymous && request.Timeout == 30000,
                        "availability retry creates a fresh same-URI request through anonymous system proxy");
                    Check(request.Credentials == null && request.CookieContainer == null && request.Headers["Authorization"] == null,
                        "proxy retry carries no request credentials or cookies");
                    return Response(200, new byte[0]);
                }, delegate(Uri uri) { resolutions++; return anonymous; });
                using (fallback.Send(metadataUri, true, CancellationToken.None)) { }
                Check(requests == 2 && resolutions == 1, "only one proxy retry after direct availability failure");
            }
            foreach (WebExceptionStatus status in new[] { WebExceptionStatus.TrustFailure, WebExceptionStatus.SecureChannelFailure,
                WebExceptionStatus.RequestCanceled, WebExceptionStatus.ProtocolError, WebExceptionStatus.ReceiveFailure })
            {
                int requests = 0, resolutions = 0;
                UpdateWebTransport rejected = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    requests++; throw new WebException("Synthetic non-retriable failure.", status);
                }, delegate(Uri uri) { resolutions++; return anonymous; });
                try { rejected.Send(metadataUri, true, CancellationToken.None); throw new Exception("Expected request failure."); }
                catch (WebException error) { Check(error.Status == status, "security and non-connect errors retain original classification"); }
                Check(requests == 1 && resolutions == 0, "TLS/cancellation/HTTP/body errors never choose another proxy route");
            }
            foreach (int status in new[] { 301, 403, 404, 429, 500 })
            {
                int resolutions = 0;
                UpdateWebTransport answered = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    return Response(status, new byte[0]);
                }, delegate(Uri uri) { resolutions++; return anonymous; });
                using (UpdateHttpResponse response = answered.Send(metadataUri, true, CancellationToken.None))
                    Check(response.Status == status && resolutions == 0, "HTTP response goes unchanged to normal redirect/security/status validation");
            }
            int noProxyRequests = 0;
            UpdateWebTransport noProxy = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                noProxyRequests++; throw new WebException("Synthetic direct timeout.", WebExceptionStatus.Timeout);
            }, delegate(Uri uri) { return null; });
            try { noProxy.Send(metadataUri, true, CancellationToken.None); throw new Exception("Expected timeout."); }
            catch (WebException error) { Check(error.Status == WebExceptionStatus.Timeout && noProxyRequests == 1, "direct system route is never retried as a proxy"); }

            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                int resolutions = 0;
                UpdateWebTransport canceled = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    cancellation.Cancel(); throw new WebException("Synthetic canceled timeout.", WebExceptionStatus.Timeout);
                }, delegate(Uri uri) { resolutions++; return anonymous; });
                try { canceled.Send(metadataUri, true, cancellation.Token); throw new Exception("Expected cancellation."); }
                catch (OperationCanceledException) { Check(resolutions == 0, "user cancellation wins over a concurrent timeout and prevents proxy retry"); }
            }
            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            using (ManualResetEvent resolverStarted = new ManualResetEvent(false))
            using (ManualResetEvent releaseResolver = new ManualResetEvent(false))
            {
                int requests = 0;
                UpdateWebTransport blocked = new UpdateWebTransport(delegate(HttpWebRequest request, IWebProxy route, CancellationToken token) {
                    Interlocked.Increment(ref requests); throw new WebException("Synthetic direct outage.", WebExceptionStatus.ConnectFailure);
                }, delegate(Uri uri) { resolverStarted.Set(); releaseResolver.WaitOne(); return anonymous; });
                Task waiting = Task.Run(() => blocked.Send(metadataUri, true, cancellation.Token));
                Check(resolverStarted.WaitOne(3000), "synthetic blocked PAC resolver entered");
                cancellation.Cancel();
                try { waiting.GetAwaiter().GetResult(); throw new Exception("Expected cancellation."); }
                catch (OperationCanceledException) { Check(requests == 1, "proxy resolution honors cancellation before sending a retry"); }
                finally { releaseResolver.Set(); }
            }
        }

        private sealed class SyntheticClock
        {
            internal long Value;
            internal long Read() { return Interlocked.Read(ref Value); }
        }

        private sealed class SlowStream : MemoryStream
        {
            private readonly SyntheticClock clock;
            internal SlowStream(byte[] data, SyntheticClock clock) : base(data) { this.clock = clock; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int result = base.Read(buffer, offset, Math.Min(count, 128));
                Interlocked.Add(ref clock.Value, 31000);
                return result;
            }
        }

        private sealed class RateStream : MemoryStream
        {
            private readonly SyntheticClock clock;
            private readonly int bytesPerSecond;
            internal int PositiveReads;
            internal RateStream(byte[] data, SyntheticClock clock, int bytesPerSecond) : base(data)
            { this.clock = clock; this.bytesPerSecond = bytesPerSecond; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int result = base.Read(buffer, offset, Math.Min(count, bytesPerSecond));
                if (result > 0) { PositiveReads++; Interlocked.Add(ref clock.Value, 1000); }
                return result;
            }
        }

        private sealed class InterruptedStream : MemoryStream
        {
            private bool read;
            internal InterruptedStream(byte[] data) : base(data) { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (read) throw new IOException("Synthetic disconnected network stream.");
                read = true;
                return base.Read(buffer, offset, Math.Min(count, 128));
            }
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

        private static string Serialize(object value)
        { return new JavaScriptSerializer().Serialize(value); }

        private static string GiteeAssetUrl(string tag, string name)
        { return "https://gitee.com/" + UpdateClient.Repository + "/releases/download/" + tag + "/" + name; }

        private static Dictionary<string, object> GiteeAsset(string tag, string name, long size, bool includeSize)
        {
            var value = new Dictionary<string, object> { { "id", name.EndsWith(".sha256", StringComparison.Ordinal) ? 12 : 11 },
                { "name", name }, { "browser_download_url", GiteeAssetUrl(tag, name) } };
            if (includeSize) value.Add("size", size);
            return value;
        }

        private static Dictionary<string, object> GiteeRecord(string tag, long id, bool prerelease, object[] assets)
        {
            return new Dictionary<string, object> { { "id", id }, { "tag_name", tag }, { "prerelease", prerelease },
                { "body", "合成 Gitee 说明，不含个人数据。" }, { "assets", assets } };
        }

        private static void AddGiteeRelease(Transport transport, string tag, long id, byte[] package, byte[] checksum)
        {
            string name = "WechatMentions-" + tag.Substring(1) + "-win-x64.zip";
            object[] assets = package == null ? new object[0] : new object[] {
                GiteeAsset(tag, name, package.LongLength, false), GiteeAsset(tag, name + ".sha256", checksum.LongLength, false) };
            object[] attachments = package == null ? new object[0] : new object[] {
                GiteeAsset(tag, name, package.LongLength, true), GiteeAsset(tag, name + ".sha256", checksum.LongLength, true) };
            object release = GiteeRecord(tag, id, false, assets);
            transport.Add(UpdateClient.GiteeMetadataUrl, Bytes(Serialize(new[] { release })));
            transport.Add(UpdateClient.GiteeTagUrl(tag), Bytes(Serialize(release)));
            transport.Add(UpdateClient.GiteeAttachmentsUrl(id), Bytes(Serialize(attachments)));
            if (package != null)
            {
                transport.Add(GiteeAssetUrl(tag, name), package);
                transport.Add(GiteeAssetUrl(tag, name + ".sha256"), checksum);
            }
        }

        private static void AddGitHubRelease(Transport transport, string tag, byte[] package, byte[] checksum)
        {
            string name = "WechatMentions-" + tag.Substring(1) + "-win-x64.zip";
            object[] assets = package == null ? new object[0] : new object[] {
                Asset(name, package.LongLength, tag, "sha256:" + Hash(package)),
                Asset(name + ".sha256", checksum.LongLength, tag, "sha256:" + Hash(checksum)) };
            byte[] body = Bytes(Json(tag, false, false, assets));
            transport.Add(UpdateClient.MetadataUrl, body);
            transport.Add(UpdateClient.GitHubTagUrl(tag), body);
            if (package != null)
            {
                transport.Add("https://github.com/" + UpdateClient.Repository + "/releases/download/" + tag + "/" + name, package);
                transport.Add("https://github.com/" + UpdateClient.Repository + "/releases/download/" + tag + "/" + name + ".sha256", checksum);
            }
        }

        private static void ChannelMetadataTests()
        {
            Transport transport = new Transport();
            AddGiteeRelease(transport, "v0.9.0", 90, null, null);
            AddGitHubRelease(transport, "v0.9.0", null, null);
            UpdateClient client = new UpdateClient(transport, ReleaseVersion);
            UpdateRelease release = client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.Gitee && release.Channel == UpdateChannel.Gitee && release.Version == new Version(0, 9, 0, 0),
                "Gitee release accepts its documented schema without a draft field");
            Check(!transport.Requests.Contains(UpdateClient.MetadataUrl), "fixed Gitee check never queries GitHub");
            transport.Requests.Clear();
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.Gitee && release.Channel == UpdateChannel.Auto && String.IsNullOrEmpty(release.CheckWarning),
                "automatic same-version check prefers Gitee and preserves policy");
            Check(transport.Requests.Contains(UpdateClient.MetadataUrl) && transport.Requests.Contains(UpdateClient.GiteeMetadataUrl),
                "automatic check queries both sources");
            byte[] metadataPackage = Bytes("Synthetic metadata-only package.");
            string metadataName = "WechatMentions-0.9.0-win-x64.zip";
            byte[] metadataChecksum = Bytes(Hash(metadataPackage) + "  " + metadataName + "\r\n");
            AddGitHubRelease(transport, "v0.9.0", metadataPackage, metadataChecksum);
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.GitHub && release.Package != null && release.Checksum != null
                && !String.IsNullOrEmpty(release.CheckWarning),
                "same-version complete GitHub package is chosen when Gitee attachments are incomplete and warning is preserved");
            AddGiteeRelease(transport, "v0.9.0", 90, metadataPackage, metadataChecksum);
            foreach (object invalidId in new object[] { null, 0, -1, "11" })
            {
                Dictionary<string, object> invalidAttachment = GiteeAsset("v0.9.0", metadataName, metadataPackage.LongLength, true);
                if (invalidId == null) invalidAttachment.Remove("id"); else invalidAttachment["id"] = invalidId;
                transport.Add(UpdateClient.GiteeAttachmentsUrl(90), Bytes(Serialize(new object[] { invalidAttachment,
                    GiteeAsset("v0.9.0", metadataName + ".sha256", metadataChecksum.LongLength, true) })));
                Reject(delegate { client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); },
                    "metadata_invalid", "Gitee attachment ID must identify a positive numeric attachment before any asset request");
            }
            AddGiteeRelease(transport, "v0.9.0", 90, metadataPackage, metadataChecksum);
            Dictionary<string, object> conflictingDigest = GiteeAsset("v0.9.0", metadataName, metadataPackage.LongLength, true);
            conflictingDigest["digest"] = "sha256:" + new string('a', 64);
            transport.Add(UpdateClient.GiteeAttachmentsUrl(90), Bytes(Serialize(new object[] { conflictingDigest,
                GiteeAsset("v0.9.0", metadataName + ".sha256", metadataChecksum.LongLength, true) })));
            Reject(delegate { client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult(); },
                "source_mismatch", "known same-version SHA conflict across metadata sources is rejected before downloading");
            AddGiteeRelease(transport, "v0.9.0", 90, null, null);
            AddGitHubRelease(transport, "v0.10.0", null, null);
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.GitHub && release.Version == new Version(0, 10, 0, 0), "newer GitHub release wins over stale mirror");
            AddGiteeRelease(transport, "v0.11.0", 110, null, null);
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.Gitee && release.Version == new Version(0, 11, 0, 0), "newer Gitee stable release wins numerically");

            transport.Add(UpdateClient.GiteeMetadataUrl, Bytes(Serialize(new object[] {
                GiteeRecord("v0.9.0", 90, false, new object[0]), GiteeRecord("v0.11.0", 110, false, new object[0]),
                GiteeRecord("v0.10.0", 100, false, new object[0]), GiteeRecord("v9.0.0", 900, true, new object[0]),
                GiteeRecord("v99.0.0-rc1", 990, false, new object[0]) })));
            release = client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Version == new Version(0, 11, 0, 0), "Gitee list selects highest stable version rather than first or last updated item");
            transport.Responses[UpdateClient.MetadataUrl] = delegate { throw new WebException("Synthetic GitHub outage", WebExceptionStatus.ConnectFailure); };
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.Gitee && !String.IsNullOrEmpty(release.CheckWarning) && release.CheckWarning.Contains("GitHub"),
                "partial availability reports the unchecked source instead of claiming globally latest");
            transport.Add(UpdateClient.GiteeMetadataUrl, Bytes("[]"));
            release = client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release != null && release.Version == null && !String.IsNullOrEmpty(release.CheckWarning),
                "no release plus one failed source retains incomplete-check warning");

            transport.Add(UpdateClient.GiteeMetadataUrl, Bytes("[{}]"));
            Reject(delegate { client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); }, "metadata_invalid", "invalid Gitee release shape");
            AddGitHubRelease(transport, "v0.10.0", null, null);
            Reject(delegate { client.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult(); }, "metadata_invalid", "automatic check does not hide invalid metadata behind healthy source");
            transport.Responses[UpdateClient.GiteeMetadataUrl] = delegate { return new UpdateHttpResponse { Status = 302, Location = UpdateClient.MetadataUrl, Body = new MemoryStream() }; };
            Reject(delegate { client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); }, "unsafe_redirect", "Gitee metadata cannot redirect across sources");

            AddGiteeRelease(transport, "v0.9.0", 90, null, null);
            transport.BeforeSend = delegate(Uri uri, bool metadata, CancellationToken token) {
                if (uri.AbsoluteUri != UpdateClient.MetadataUrl) return;
                token.WaitHandle.WaitOne(5000);
                token.ThrowIfCancellationRequested();
                throw new Exception("Synthetic timeout token was not signaled.");
            };
            Stopwatch elapsed = Stopwatch.StartNew();
            UpdateClient bounded = new UpdateClient(transport, ReleaseVersion, null, TimeSpan.FromMilliseconds(100));
            release = bounded.CheckAsync(UpdateChannel.Auto, CancellationToken.None).GetAwaiter().GetResult();
            Check(release.Source == UpdateChannel.Gitee && !String.IsNullOrEmpty(release.CheckWarning) && elapsed.ElapsedMilliseconds < 3000,
                "one slow metadata source is independently bounded while healthy source survives");
            transport.BeforeSend = null;

            HttpWebRequest request = UpdateWebTransport.CreateRequest(new Uri(UpdateClient.GiteeMetadataUrl), true);
            Check(!request.AllowAutoRedirect && !request.UseDefaultCredentials && !request.PreAuthenticate && request.Credentials == null && request.CookieContainer == null,
                "Gitee requests have no credentials or cookies and validate redirects manually");
            Check(request.Headers["Authorization"] == null && request.Headers["X-GitHub-Api-Version"] == null,
                "GitHub-specific headers and authentication are not sent to Gitee");
            Check(request.Accept == "application/json", "Gitee metadata uses ordinary JSON accept type");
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

        private sealed class ChannelDownloadHarness
        {
            internal readonly Transport Transport = new Transport();
            internal readonly ProgressCapture Progress = new ProgressCapture();
            internal readonly UpdateClient Client;
            internal readonly UpdateRelease Release;
            internal readonly byte[] Package;
            internal readonly byte[] Checksum;
            internal readonly string Tag;
            internal readonly string Name;
            internal readonly string Stage;
            internal readonly string GitHubPackageUrl;
            internal readonly string GiteePackageUrl;

            internal ChannelDownloadHarness(byte[] package, SyntheticClock clock = null)
            {
                Package = package;
                Tag = "v" + ReleaseVersion.ToString(3);
                Name = "WechatMentions-" + ReleaseVersion.ToString(3) + "-win-x64.zip";
                Checksum = Bytes(Hash(package) + "  " + Name + "\r\n");
                AddGiteeRelease(Transport, Tag, 800, Package, Checksum);
                AddGitHubRelease(Transport, Tag, Package, Checksum);
                Client = new UpdateClient(Transport, new Version(0, 5, 3, 0), clock == null ? (Func<long>)null : clock.Read, TimeSpan.FromSeconds(12));
                Release = Client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult();
                Release.Channel = UpdateChannel.Auto;
                Stage = DirectoryName("channel-staging");
                GitHubPackageUrl = "https://github.com/" + UpdateClient.Repository + "/releases/download/" + Tag + "/" + Name;
                GiteePackageUrl = GiteeAssetUrl(Tag, Name);
                Transport.Requests.Clear();
            }

            internal PreparedUpdate Download()
            { return Client.DownloadAsync(Release, Stage, Progress, CancellationToken.None).GetAwaiter().GetResult(); }

            internal void NetworkFailure()
            { Transport.Responses[GiteePackageUrl] = delegate { throw new WebException("Synthetic unreachable source", WebExceptionStatus.ConnectFailure); }; }

            internal void CheckClean(string message)
            { Check(Directory.GetDirectories(Stage).Length == 0, message); }
        }

        private static void GiteeAttachmentRedirectTests(byte[] package)
        {
            ChannelDownloadHarness mirror = new ChannelDownloadHarness(package);
            string packageHop = "https://gitee.com/" + UpdateClient.Repository + "/attach_files/11/download/" + mirror.Name;
            string checksumHop = "https://gitee.com/" + UpdateClient.Repository + "/attach_files/12/download/" + mirror.Name + ".sha256";
            string packageCdn = "https://foruda.gitee.com/attach_file/123/synthetic-package.zip?token=synthetic";
            string checksumCdn = "https://foruda.gitee.com/attach_file/124/synthetic-package.zip.sha256?token=synthetic";
            Check(mirror.Release.Package.Id == 11 && mirror.Release.Checksum.Id == 12,
                "Gitee attachment metadata preserves the distinct package and sidecar IDs");
            Check(!UpdateClient.IsTrustedUri(new Uri(packageHop), false, UpdateChannel.Gitee)
                && !UpdateClient.IsTrustedUri(new Uri(checksumHop), false, UpdateChannel.Gitee),
                "attachment intermediate paths are not globally trusted without an asset context");
            mirror.Transport.Responses[mirror.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 302, Location = packageHop, Body = new MemoryStream() };
            };
            mirror.Transport.Responses[packageHop] = delegate {
                return new UpdateHttpResponse { Status = 302, Location = packageCdn, Body = new MemoryStream() };
            };
            mirror.Transport.Responses[mirror.GiteePackageUrl + ".sha256"] = delegate {
                return new UpdateHttpResponse { Status = 302, Location = checksumHop, Body = new MemoryStream() };
            };
            mirror.Transport.Responses[checksumHop] = delegate {
                return new UpdateHttpResponse { Status = 302, Location = checksumCdn, Body = new MemoryStream() };
            };
            mirror.Transport.Add(packageCdn, package);
            mirror.Transport.Add(checksumCdn, mirror.Checksum);
            PreparedUpdate prepared = mirror.Download();
            Check(prepared.Source == UpdateChannel.Gitee && prepared.PackageSha256 == Hash(package),
                "observed Gitee release-to-attachment-to-CDN chains produce a verified complete package");
            Check(String.Join("|", mirror.Transport.Requests) == String.Join("|", new[] {
                mirror.GiteePackageUrl + ".sha256", checksumHop, checksumCdn,
                mirror.GiteePackageUrl, packageHop, packageCdn }),
                "both Gitee asset requests follow only their exact metadata-bound intermediate URLs");
            mirror.Client.CleanupPrepared(prepared);
            mirror.CheckClean("successful attachment redirect chain cleans its owned stage");

            foreach (string rejected in new[] {
                packageHop.Replace("/11/", "/12/"),
                packageHop.Replace(mirror.Name, "different.zip"),
                packageHop.Replace("/" + UpdateClient.Repository + "/", "/unrelated/project/"),
                packageHop + "?download=1", checksumHop, mirror.GitHubPackageUrl,
                "https://release-assets.githubusercontent.com/other.zip"
            })
            {
                string location = rejected;
                mirror.Transport.Requests.Clear();
                mirror.Transport.Responses[mirror.GiteePackageUrl] = delegate {
                    return new UpdateHttpResponse { Status = 302, Location = location, Body = new MemoryStream() };
                };
                Reject(delegate { mirror.Download(); }, "unsafe_redirect", "Gitee intermediate redirect cannot substitute ID, name, repository, query or source");
                Check(mirror.Transport.Requests[mirror.Transport.Requests.Count - 1] == mirror.GiteePackageUrl
                    && !mirror.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(mirror.Tag)),
                    "invalid attachment redirect is rejected before sending it and cannot trigger fallback");
                mirror.CheckClean("rejected attachment redirect removes its owned partial stage");
            }

            mirror.Transport.Requests.Clear();
            mirror.Transport.Responses[mirror.GiteePackageUrl + ".sha256"] = delegate {
                return new UpdateHttpResponse { Status = 302, Location = packageHop, Body = new MemoryStream() };
            };
            Reject(delegate { mirror.Download(); }, "unsafe_redirect", "checksum request cannot borrow the package attachment context");
            Check(!mirror.Transport.Requests.Contains(packageHop) && !mirror.Transport.Requests.Contains(mirror.GiteePackageUrl),
                "wrong checksum attachment is rejected before any ZIP request");
            mirror.CheckClean("rejected checksum redirect leaves no stage");
        }

        private static void SlowThroughputBoundaryTests()
        {
            string fixture = Fixture();
            byte[] randomData = new byte[3 * 1024 * 1024];
            new Random(61987).NextBytes(randomData);
            File.WriteAllBytes(Path.Combine(fixture, "docs", "throughput-fixture.dat"), randomData);
            Manifest(fixture);
            byte[] package = Archive(fixture);
            Check(package.Length > 2 * 1024 * 1024, "incompressible valid fixture spans a full 30-second 64 KiB/s window");

            SyntheticClock slowClock = new SyntheticClock();
            ChannelDownloadHarness slow = new ChannelDownloadHarness(package, slowClock);
            RateStream slowBody = new RateStream(package, slowClock, 48 * 1024);
            slow.Transport.Responses[slow.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = slowBody };
            };
            PreparedUpdate prepared = slow.Download();
            Check(slowBody.PositiveReads == 30 && slowClock.Value == 30000,
                "48 KiB/s source is evaluated after the complete cumulative 30-second network window");
            Check(prepared.Source == UpdateChannel.GitHub && prepared.PackageSha256 == Hash(package)
                && slow.Progress.SwitchingSources.Count == 1,
                "48 KiB/s source switches once to the same verified package");
            slow.Client.CleanupPrepared(prepared);
            slow.CheckClean("48 KiB/s fallback removes the slow partial session and successful session after cleanup");

            SyntheticClock boundaryClock = new SyntheticClock();
            ChannelDownloadHarness boundary = new ChannelDownloadHarness(package, boundaryClock);
            RateStream boundaryBody = new RateStream(package, boundaryClock, 64 * 1024);
            boundary.Transport.Responses[boundary.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = boundaryBody };
            };
            prepared = boundary.Download();
            Check(boundaryBody.PositiveReads > 30 && boundaryClock.Value > 30000,
                "64 KiB/s boundary test crosses a real throughput evaluation window");
            Check(prepared.Source == UpdateChannel.Gitee && prepared.PackageSha256 == Hash(package)
                && boundary.Progress.SwitchingSources.Count == 0
                && !boundary.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(boundary.Tag)),
                "exact 64 KiB/s boundary keeps the verified original source without fallback");
            boundary.Client.CleanupPrepared(prepared);
            boundary.CheckClean("64 KiB/s boundary download cleans its owned stage");

            foreach (UpdateChannel channel in new[] { UpdateChannel.Gitee, UpdateChannel.GitHub })
            {
                SyntheticClock fixedClock = new SyntheticClock();
                ChannelDownloadHarness fixedSlow = new ChannelDownloadHarness(package, fixedClock);
                byte[] ignoredChecksum;
                UpdateRelease fixedRelease = channel == UpdateChannel.Gitee ? fixedSlow.Release : Release(package, out ignoredChecksum);
                fixedRelease.Channel = channel;
                RateStream fixedBody = new RateStream(package, fixedClock, 48 * 1024);
                string fixedUrl = channel == UpdateChannel.Gitee ? fixedSlow.GiteePackageUrl : fixedSlow.GitHubPackageUrl;
                fixedSlow.Transport.Responses[fixedUrl] = delegate {
                    return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = fixedBody };
                };
                prepared = fixedSlow.Client.DownloadAsync(fixedRelease, fixedSlow.Stage, fixedSlow.Progress, CancellationToken.None).GetAwaiter().GetResult();
                Check(fixedBody.PositiveReads > 60 && fixedClock.Value > 60000,
                    "fixed slow source spans multiple low-speed windows without a real-time wait: " + channel);
                Check(prepared.Source == channel && prepared.PackageSha256 == Hash(package) && fixedSlow.Progress.SwitchingSources.Count == 0,
                    "fixed source at 48 KiB/s finishes with full validation instead of being aborted: " + channel);
                Check(!fixedSlow.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(fixedSlow.Tag))
                    && !fixedSlow.Transport.Requests.Contains(UpdateClient.GiteeTagUrl(fixedSlow.Tag)),
                    "fixed slow source does not contact counterpart metadata: " + channel);
                fixedSlow.Client.CleanupPrepared(prepared);
                fixedSlow.CheckClean("fixed slow source cleans the complete owned session: " + channel);
            }

            SyntheticClock bothClock = new SyntheticClock();
            ChannelDownloadHarness bothSlow = new ChannelDownloadHarness(package, bothClock);
            RateStream initialBody = new RateStream(package, bothClock, 48 * 1024);
            RateStream finalBody = new RateStream(package, bothClock, 48 * 1024);
            bothSlow.Transport.Responses[bothSlow.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = initialBody };
            };
            bothSlow.Transport.Responses[bothSlow.GitHubPackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = finalBody };
            };
            prepared = bothSlow.Download();
            Check(initialBody.PositiveReads == 30 && finalBody.PositiveReads > 60 && bothClock.Value > 90000,
                "Auto first source is measured once while final source crosses several low-speed windows");
            Check(prepared.Source == UpdateChannel.GitHub && prepared.PackageSha256 == Hash(package)
                && bothSlow.Progress.SwitchingSources.Count == 1,
                "two slow verified sources still produce a complete prepared package using the final source");
            bothSlow.Client.CleanupPrepared(prepared);
            bothSlow.CheckClean("two slow source attempts leave no abandoned partials after cleanup");
        }

        private static void ChannelDownloadTests()
        {
            byte[] package = Archive(Fixture());
            GiteeAttachmentRedirectTests(package);
            SlowThroughputBoundaryTests();
            ChannelDownloadHarness mirror = new ChannelDownloadHarness(package);
            PreparedUpdate prepared = mirror.Download();
            Check(prepared.PackageSha256 == Hash(package) && !mirror.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(mirror.Tag)),
                "healthy Gitee package validates its sidecar and does not fetch alternate metadata");
            mirror.Client.CleanupPrepared(prepared);
            mirror.CheckClean("successful Gitee package cleanup removes its owned stage");

            string cdn = "https://foruda.gitee.com/attach_file/123/synthetic-package.zip?token=synthetic";
            mirror.Transport.Responses[mirror.GiteePackageUrl] = delegate { return new UpdateHttpResponse { Status = 302, Location = cdn, Body = new MemoryStream() }; };
            mirror.Transport.Add(cdn, package);
            prepared = mirror.Download();
            Check(mirror.Transport.Requests.Contains(cdn), "exact official Gitee CDN redirect is accepted");
            mirror.Client.CleanupPrepared(prepared);
            foreach (string rejected in new[] { "https://foruda.gitee.com.evil.invalid/a", "http://foruda.gitee.com/a", "https://user@foruda.gitee.com/a",
                "https://foruda.gitee.com:444/a", "https://foruda.gitee.com/a#fragment", "https://release-assets.githubusercontent.com/a", mirror.GiteePackageUrl + "?other=1" })
            {
                string location = rejected;
                mirror.Transport.Requests.Clear();
                mirror.Transport.Responses[mirror.GiteePackageUrl] = delegate { return new UpdateHttpResponse { Status = 302, Location = location, Body = new MemoryStream() }; };
                Reject(delegate { mirror.Download(); }, "unsafe_redirect", "Gitee redirect rejects untrusted source or URL decoration");
                Check(!mirror.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(mirror.Tag)), "unsafe redirect never triggers source fallback");
                mirror.CheckClean("unsafe Gitee redirect cleans its own stage");
            }

            ChannelDownloadHarness fallback = new ChannelDownloadHarness(package);
            fallback.NetworkFailure();
            fallback.Transport.Add(UpdateClient.MetadataUrl, Bytes(Json("v99.0.0", false, false, new object[0])));
            prepared = fallback.Download();
            Check(prepared.Version == ReleaseVersion && prepared.PackageSha256 == Hash(package) && prepared.Source == UpdateChannel.GitHub,
                "network failure falls back to identical selected version and records actual GitHub source");
            Check(fallback.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(fallback.Tag)) && !fallback.Transport.Requests.Contains(UpdateClient.MetadataUrl),
                "fallback resolves the exact selected tag and never alternate latest");
            Check(fallback.Progress.SwitchingSources.Count == 1 && fallback.Progress.SwitchingSources[0] == UpdateChannel.GitHub,
                "fallback announces the new source once");
            Check(Directory.GetDirectories(fallback.Stage).Length == 1, "failed first session is removed before successful source session remains");
            fallback.Client.CleanupPrepared(prepared);
            fallback.CheckClean("successful fallback cleanup leaves no partial source session");

            ChannelDownloadHarness reverse = new ChannelDownloadHarness(package);
            byte[] originalChecksum;
            UpdateRelease githubSelected = Release(package, out originalChecksum);
            githubSelected.Channel = UpdateChannel.Auto;
            reverse.Transport.Responses[reverse.GitHubPackageUrl + ".sha256"] = delegate {
                throw new WebException("Synthetic GitHub sidecar outage", WebExceptionStatus.Timeout);
            };
            prepared = reverse.Client.DownloadAsync(githubSelected, reverse.Stage, reverse.Progress, CancellationToken.None).GetAwaiter().GetResult();
            Check(prepared.PackageSha256 == Hash(package) && prepared.Source == UpdateChannel.Gitee
                && reverse.Transport.Requests.Contains(UpdateClient.GiteeTagUrl(reverse.Tag))
                && !reverse.Transport.Requests.Contains(UpdateClient.GiteeMetadataUrl),
                "GitHub asset digest safely pins reverse fallback when its sidecar is unavailable");
            Check(reverse.Progress.SwitchingSources.Count == 1 && reverse.Progress.SwitchingSources[0] == UpdateChannel.Gitee,
                "reverse fallback reports Gitee as actual download source");
            reverse.Client.CleanupPrepared(prepared);
            reverse.CheckClean("reverse fallback cleans its owned stage");

            ChannelDownloadHarness nullTag = new ChannelDownloadHarness(package);
            UpdateRelease githubForNullTag = Release(package, out originalChecksum);
            githubForNullTag.Channel = UpdateChannel.Auto;
            nullTag.Transport.Responses[nullTag.GitHubPackageUrl] = delegate {
                throw new WebException("Synthetic GitHub package outage", WebExceptionStatus.ConnectFailure);
            };
            nullTag.Transport.Add(UpdateClient.GiteeTagUrl(nullTag.Tag), Bytes("null"));
            Reject(delegate { nullTag.Client.DownloadAsync(githubForNullTag, nullTag.Stage, nullTag.Progress, CancellationToken.None).GetAwaiter().GetResult(); },
                "asset_missing", "literal null exact-tag Gitee response reports missing release without dereferencing it");
            Check(!nullTag.Transport.Requests.Contains(nullTag.GiteePackageUrl), "null alternate release cannot initiate an alternate package request");
            nullTag.CheckClean("null exact-tag response leaves no partial package session");

            ChannelDownloadHarness interrupted = new ChannelDownloadHarness(package);
            interrupted.Transport.Responses[interrupted.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = new InterruptedStream(package) };
            };
            prepared = interrupted.Download();
            Check(interrupted.Progress.Phases.Contains("switching") && prepared.PackageSha256 == Hash(package),
                "network body failure after partial bytes falls back with verified identical content");
            interrupted.Client.CleanupPrepared(prepared);
            interrupted.CheckClean("interrupted first-source partial archive is removed");

            SyntheticClock clock = new SyntheticClock();
            ChannelDownloadHarness slow = new ChannelDownloadHarness(package, clock);
            slow.Transport.Responses[slow.GiteePackageUrl] = delegate {
                return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = new SlowStream(package, clock) };
            };
            prepared = slow.Download();
            Check(slow.Progress.Phases.Contains("switching") && prepared.PackageSha256 == Hash(package),
                "continuously trickling source triggers measured throughput fallback without real-time waiting");
            slow.Client.CleanupPrepared(prepared);
            slow.CheckClean("slow-source partial archive is cleaned before return");

            ChannelDownloadHarness fixedSource = new ChannelDownloadHarness(package);
            fixedSource.Release.Channel = UpdateChannel.Gitee;
            fixedSource.NetworkFailure();
            Reject(delegate { fixedSource.Download(); }, "network_unavailable", "fixed Gitee source fails without silently changing policy");
            Check(!fixedSource.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(fixedSource.Tag)), "fixed source never resolves alternate metadata");
            fixedSource.CheckClean("fixed source network failure cleans stage");

            ChannelDownloadHarness tlsFailure = new ChannelDownloadHarness(package);
            foreach (WebExceptionStatus status in new[] { WebExceptionStatus.TrustFailure, WebExceptionStatus.SecureChannelFailure })
            {
                WebExceptionStatus failureStatus = status;
                tlsFailure.Transport.Requests.Clear();
                tlsFailure.Transport.Responses[tlsFailure.GiteePackageUrl] = delegate {
                    throw new WebException("Synthetic TLS validation failure", failureStatus);
                };
                Reject(delegate { tlsFailure.Download(); }, "tls_invalid", "TLS trust or secure-channel failure is fatal");
                Check(!tlsFailure.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(tlsFailure.Tag)),
                    "TLS validation failure never triggers fallback to hide the security error");
                tlsFailure.CheckClean("TLS validation failure cleans only owned partial session");
            }

            ChannelDownloadHarness mismatch = new ChannelDownloadHarness(package);
            mismatch.NetworkFailure();
            mismatch.Transport.Add(UpdateClient.GitHubTagUrl(mismatch.Tag), Bytes(Json(mismatch.Tag, false, false, new object[] {
                Asset(mismatch.Name, package.LongLength + 1, mismatch.Tag, "sha256:" + Hash(package)),
                Asset(mismatch.Name + ".sha256", mismatch.Checksum.LongLength, mismatch.Tag, "sha256:" + Hash(mismatch.Checksum)) })));
            Reject(delegate { mismatch.Download(); }, "source_mismatch", "same tag with different package size cannot be used for fallback");
            Check(!mismatch.Transport.Requests.Contains(mismatch.GitHubPackageUrl), "different-size alternate rejected before ZIP request");
            mismatch.CheckClean("mismatched source leaves no stage");

            ChannelDownloadHarness wrongTag = new ChannelDownloadHarness(package);
            wrongTag.NetworkFailure();
            wrongTag.Transport.Add(UpdateClient.GitHubTagUrl(wrongTag.Tag), Bytes(Json("v99.0.0", false, false, new object[0])));
            Reject(delegate { wrongTag.Download(); }, "source_mismatch", "exact-tag endpoint cannot substitute another version");
            Check(!wrongTag.Transport.Requests.Contains(wrongTag.GitHubPackageUrl), "different-version alternate is never downloaded");

            ChannelDownloadHarness wrongHash = new ChannelDownloadHarness(package);
            wrongHash.NetworkFailure();
            byte[] alternateChecksum = Bytes(new string('a', 64) + "  " + wrongHash.Name + "\r\n");
            wrongHash.Transport.Add(UpdateClient.GitHubTagUrl(wrongHash.Tag), Bytes(Json(wrongHash.Tag, false, false, new object[] {
                Asset(wrongHash.Name, package.LongLength, wrongHash.Tag, "sha256:" + new string('a', 64)),
                Asset(wrongHash.Name + ".sha256", alternateChecksum.LongLength, wrongHash.Tag, "sha256:" + Hash(alternateChecksum)) })));
            wrongHash.Transport.Add(wrongHash.GitHubPackageUrl + ".sha256", alternateChecksum);
            Reject(delegate { wrongHash.Download(); }, "source_mismatch", "same tag and size with different SHA cannot be substituted");
            Check(!wrongHash.Transport.Requests.Contains(wrongHash.GitHubPackageUrl), "different-hash alternate rejected before ZIP request");

            ChannelDownloadHarness primaryConflict = new ChannelDownloadHarness(package);
            UpdateRelease conflictingPrimary = Release(package, out originalChecksum);
            conflictingPrimary.Channel = UpdateChannel.Auto;
            conflictingPrimary.Checksum.Digest = null;
            byte[] conflictingChecksum = Bytes(new string('a', 64) + "  " + primaryConflict.Name + "\r\n");
            primaryConflict.Transport.Add(primaryConflict.GitHubPackageUrl + ".sha256", conflictingChecksum);
            primaryConflict.Transport.Add(primaryConflict.GiteePackageUrl + ".sha256", conflictingChecksum);
            primaryConflict.Transport.Responses[primaryConflict.GitHubPackageUrl] = delegate {
                throw new WebException("Synthetic package unavailable after contradictory sidecar", WebExceptionStatus.ConnectFailure);
            };
            Reject(delegate { primaryConflict.Client.DownloadAsync(conflictingPrimary, primaryConflict.Stage, primaryConflict.Progress, CancellationToken.None).GetAwaiter().GetResult(); },
                "source_mismatch", "original package digest cannot be replaced by a contradictory sidecar even if alternate would agree");
            Check(!primaryConflict.Transport.Requests.Contains(primaryConflict.GitHubPackageUrl)
                && !primaryConflict.Transport.Requests.Contains(UpdateClient.GiteeTagUrl(primaryConflict.Tag))
                && !primaryConflict.Transport.Requests.Contains(primaryConflict.GiteePackageUrl),
                "original SHA conflict stops before any package or alternate-source request");
            primaryConflict.CheckClean("original SHA conflict creates no partial package session");

            ChannelDownloadHarness unverified = new ChannelDownloadHarness(package);
            unverified.Transport.Responses[unverified.GiteePackageUrl + ".sha256"] = delegate { throw new WebException("Synthetic checksum outage", WebExceptionStatus.Timeout); };
            Reject(delegate { unverified.Download(); }, "source_unverified", "missing original sidecar and digest forbids silent source substitution");
            Check(!unverified.Transport.Requests.Contains(unverified.GitHubPackageUrl), "unverified source never downloads alternate ZIP");

            ChannelDownloadHarness checksumFailure = new ChannelDownloadHarness(package);
            byte[] corrupted = (byte[])package.Clone(); corrupted[corrupted.Length / 2] ^= 1;
            checksumFailure.Transport.Add(checksumFailure.GiteePackageUrl, corrupted);
            Reject(delegate { checksumFailure.Download(); }, "package_checksum", "corrupt primary archive is fatal rather than hidden by fallback");
            Check(!checksumFailure.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(checksumFailure.Tag)), "hash failure never fetches another source");
            checksumFailure.CheckClean("hash failure cleans stage");

            ChannelDownloadHarness canceled = new ChannelDownloadHarness(package);
            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                canceled.Transport.Responses[canceled.GiteePackageUrl] = delegate {
                    return new UpdateHttpResponse { Status = 200, Length = package.Length, Body = new CancelStream(package, cancellation) };
                };
                try { canceled.Client.DownloadAsync(canceled.Release, canceled.Stage, canceled.Progress, cancellation.Token).GetAwaiter().GetResult(); throw new Exception("cancel ignored"); }
                catch (OperationCanceledException) { Check(true, "explicit user cancellation propagates across source policy"); }
            }
            Check(!canceled.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(canceled.Tag)), "user cancellation never starts fallback");
            canceled.CheckClean("canceled dual-source download removes owned partials");

            ChannelDownloadHarness diskFailure = new ChannelDownloadHarness(package);
            string blocked = Path.Combine(diskFailure.Stage, "synthetic-file-not-directory"); File.WriteAllText(blocked, "keep");
            Reject(delegate { diskFailure.Client.DownloadAsync(diskFailure.Release, blocked, diskFailure.Progress, CancellationToken.None).GetAwaiter().GetResult(); },
                "stage_io", "local stage write failure is not treated as a source problem");
            Check(!diskFailure.Transport.Requests.Contains(UpdateClient.GitHubTagUrl(diskFailure.Tag)) && File.ReadAllText(blocked) == "keep",
                "disk error does not switch sources or remove existing data");

            ChannelDownloadHarness attachments = new ChannelDownloadHarness(package);
            object duplicate = GiteeAsset(attachments.Tag, attachments.Name, package.LongLength, true);
            attachments.Transport.Add(UpdateClient.GiteeAttachmentsUrl(800), Bytes(Serialize(new object[] { duplicate, duplicate })));
            Reject(delegate { attachments.Client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); }, "duplicate_asset", "Gitee duplicate attachments are rejected");
            attachments.Transport.Add(UpdateClient.GiteeAttachmentsUrl(800), Bytes(Serialize(new object[] { GiteeAsset(attachments.Tag, attachments.Name, -1, true) })));
            Reject(delegate { attachments.Client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); }, "asset_size", "Gitee attachment size must be valid");
            Dictionary<string, object> unsafeAttachment = GiteeAsset(attachments.Tag, attachments.Name, package.LongLength, true);
            unsafeAttachment["browser_download_url"] = "https://gitee.com/other/project/releases/download/" + attachments.Tag + "/" + attachments.Name;
            attachments.Transport.Add(UpdateClient.GiteeAttachmentsUrl(800), Bytes(Serialize(new object[] { unsafeAttachment })));
            Reject(delegate { attachments.Client.CheckAsync(UpdateChannel.Gitee, CancellationToken.None).GetAwaiter().GetResult(); }, "unsafe_source", "Gitee attachment must use the exact selected repository");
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
                MetadataTests(); ChannelMetadataTests(); NetworkRouteTests(); PackageTests(); DownloadTests(); ChannelDownloadTests();
                Console.WriteLine("UpdateDownload: " + assertions + " assertions passed (synthetic offline fixtures).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
        }
    }
}
