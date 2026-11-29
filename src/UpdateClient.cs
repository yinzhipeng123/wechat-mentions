using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal sealed class UpdateHttpResponse : IDisposable
    {
        internal int Status;
        internal string Location;
        internal long Length;
        internal Stream Body;
        internal IDisposable Owner;
        internal IDisposable Cancellation;
        public void Dispose()
        {
            if (Body != null) Body.Dispose();
            if (Owner != null) Owner.Dispose();
            if (Cancellation != null) Cancellation.Dispose();
        }
    }

    internal interface IUpdateTransport
    {
        UpdateHttpResponse Send(Uri uri, bool metadata, CancellationToken token);
    }

    internal sealed class UpdateWebTransport : IUpdateTransport
    {
        internal static HttpWebRequest CreateRequest(Uri uri, bool metadata)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "GET";
            request.UserAgent = "WechatMentions-Updater";
            request.Accept = metadata ? "application/vnd.github+json" : "application/octet-stream";
            if (metadata) request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            request.AllowAutoRedirect = false;
            request.UseDefaultCredentials = false;
            request.Credentials = null;
            request.PreAuthenticate = false;
            request.CookieContainer = null;
            request.Timeout = 30000;
            request.ReadWriteTimeout = 30000;
            request.AutomaticDecompression = DecompressionMethods.None;
            return request;
        }

        public UpdateHttpResponse Send(Uri uri, bool metadata, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HttpWebRequest request = CreateRequest(uri, metadata);
            CancellationTokenRegistration registration = token.Register(request.Abort);
            try
            {
                HttpWebResponse response;
                try { response = (HttpWebResponse)request.GetResponse(); }
                catch (WebException error)
                {
                    token.ThrowIfCancellationRequested();
                    response = error.Response as HttpWebResponse;
                    if (response == null) throw;
                }
                return new UpdateHttpResponse { Status = (int)response.StatusCode, Location = response.Headers["Location"],
                    Length = response.ContentLength, Body = response.GetResponseStream(), Owner = response, Cancellation = registration };
            }
            catch { registration.Dispose(); throw; }
        }
    }

    internal sealed class UpdateClient
    {
        internal const string Repository = "yinzhipeng123/wechat-mentions";
        internal const string MetadataUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
        internal const long MaximumPackageBytes = 512L * 1024 * 1024;
        private const int MaximumMetadataBytes = 2 * 1024 * 1024;
        private const int MaximumChecksumBytes = 4096;
        private readonly IUpdateTransport transport;
        private readonly Version currentVersion;
        private readonly object sessionLock = new object();
        private readonly HashSet<string> sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal UpdateClient() : this(new UpdateWebTransport(), typeof(UpdateClient).Assembly.GetName().Version) { }
        internal UpdateClient(IUpdateTransport transport, Version currentVersion)
        {
            if (transport == null || currentVersion == null) throw new ArgumentNullException();
            this.transport = transport;
            this.currentVersion = NormalizeVersion(currentVersion);
        }

        internal static Version NormalizeVersion(Version version)
        { return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)); }

        internal static bool TryParseStableVersion(string tag, out Version version)
        {
            version = null;
            if (String.IsNullOrEmpty(tag) || !Regex.IsMatch(tag, "\\Av(0|[1-9][0-9]{0,4})\\.(0|[1-9][0-9]{0,4})\\.(0|[1-9][0-9]{0,4})\\z", RegexOptions.CultureInvariant))
                return false;
            string[] parts = tag.Substring(1).Split('.');
            int major = Int32.Parse(parts[0], CultureInfo.InvariantCulture);
            int minor = Int32.Parse(parts[1], CultureInfo.InvariantCulture);
            int build = Int32.Parse(parts[2], CultureInfo.InvariantCulture);
            if (major > 65535 || minor > 65535 || build > 65535) return false;
            version = new Version(major, minor, build, 0);
            return true;
        }

        internal Task<UpdateRelease> CheckAsync(CancellationToken cancellationToken)
        {
            return RunBounded<UpdateRelease>(delegate(CancellationToken token) {
                try
                {
                    using (UpdateHttpResponse response = Open(new Uri(MetadataUrl), true, token))
                    {
                        if (response.Status == 404) return null;
                        RequireSuccess(response.Status);
                        byte[] body = ReadBounded(response, MaximumMetadataBytes, token);
                        return ParseRelease(new UTF8Encoding(false, true).GetString(body));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (UpdateException) { throw; }
                catch (WebException error) { token.ThrowIfCancellationRequested(); throw NetworkError(error); }
                catch (Exception error)
                {
                    token.ThrowIfCancellationRequested();
                    if (error is IOException || error is ArgumentException || error is InvalidOperationException || error is DecoderFallbackException)
                        throw new UpdateException("metadata_invalid", "无法读取 GitHub 版本信息，请稍后重试。");
                    throw;
                }
            }, cancellationToken, TimeSpan.FromSeconds(60));
        }

        internal static UpdateRelease ParseRelease(string json)
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = MaximumMetadataBytes, RecursionLimit = 20 };
            Dictionary<string, object> data;
            try { data = serializer.DeserializeObject(json) as Dictionary<string, object>; }
            catch (Exception error)
            {
                if (error is ArgumentException || error is InvalidOperationException)
                    throw new UpdateException("metadata_invalid", "GitHub 返回的版本信息格式不正确。");
                throw;
            }
            if (data == null) throw new UpdateException("metadata_invalid", "GitHub 返回的版本信息格式不正确。");
            object draft, prerelease;
            if (!data.TryGetValue("draft", out draft) || !(draft is bool) || !data.TryGetValue("prerelease", out prerelease) || !(prerelease is bool))
                throw new UpdateException("metadata_invalid", "GitHub 返回的版本状态不完整。");
            if ((bool)draft || (bool)prerelease) return null;
            string tag = StringField(data, "tag_name", true);
            Version version;
            if (!TryParseStableVersion(tag, out version)) return null;
            string notes = StringField(data, "body", false) ?? "";
            if (notes.Length > 65536) notes = notes.Substring(0, 65536) + "\r\n（完整说明请查看发布页面）";
            string versionName = version.ToString(3);
            string packageName = "WechatMentions-" + versionName + "-win-x64.zip";
            UpdateRelease result = new UpdateRelease { Version = version, Tag = tag, Notes = notes,
                PageUrl = "https://github.com/" + Repository + "/releases/tag/" + tag };
            object assetValue;
            object[] assets = data.TryGetValue("assets", out assetValue) ? assetValue as object[] : null;
            if (assets == null || assets.Length > 100) throw new UpdateException("metadata_invalid", "GitHub 发行附件列表不正确。");
            foreach (object value in assets)
            {
                Dictionary<string, object> assetData = value as Dictionary<string, object>;
                if (assetData == null) throw new UpdateException("metadata_invalid", "GitHub 发行附件列表不正确。");
                string name = StringField(assetData, "name", true);
                bool package = String.Equals(name, packageName, StringComparison.Ordinal);
                bool checksum = String.Equals(name, packageName + ".sha256", StringComparison.Ordinal);
                if (!package && !checksum) continue;
                if ((package && result.Package != null) || (checksum && result.Checksum != null))
                    throw new UpdateException("duplicate_asset", "GitHub 版本中存在重复的更新附件。");
                string url = StringField(assetData, "browser_download_url", true);
                ValidateAssetUrl(url, tag, name);
                object sizeValue;
                long size;
                if (!assetData.TryGetValue("size", out sizeValue) || !(sizeValue is int || sizeValue is long) ||
                    !Int64.TryParse(Convert.ToString(sizeValue, CultureInfo.InvariantCulture), out size) || size <= 0 ||
                    size > (package ? MaximumPackageBytes : MaximumChecksumBytes))
                    throw new UpdateException("asset_size", "GitHub 更新附件的大小不符合要求。");
                string state = StringField(assetData, "state", false);
                if (state != null && state != "uploaded") throw new UpdateException("asset_unavailable", "GitHub 更新附件尚未就绪。");
                string digest = StringField(assetData, "digest", false);
                ValidateDigest(digest);
                UpdateAsset asset = new UpdateAsset { Name = name, Url = url, Size = size, Digest = digest };
                if (package) result.Package = asset; else result.Checksum = asset;
            }
            // Old releases need no updater and may predate the complete online-update asset protocol.
            // The controller compares versions first; DownloadAsync enforces the new protocol.
            return result;
        }

        private static string StringField(Dictionary<string, object> value, string name, bool required)
        {
            object item;
            if (!value.TryGetValue(name, out item) || item == null)
            {
                if (required) throw new UpdateException("metadata_invalid", "GitHub 版本信息缺少必要字段。");
                return null;
            }
            string text = item as string;
            if (text == null || (required && text.Length == 0)) throw new UpdateException("metadata_invalid", "GitHub 版本信息字段格式不正确。");
            return text;
        }

        internal Task<PreparedUpdate> DownloadAsync(UpdateRelease release, string stageParent, IProgress<UpdateProgress> progress, CancellationToken cancellationToken)
        {
            return RunBounded<PreparedUpdate>(delegate(CancellationToken token) {
                string session = null;
                try
                {
                    ValidateDownload(release);
                    token.ThrowIfCancellationRequested();
                    string parent = Path.GetFullPath(stageParent);
                    UpdatePackage.RequireNoReparseAncestors(parent);
                    Directory.CreateDirectory(parent);
                    session = Path.Combine(parent, "download-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(session);
                    UpdatePackage.RequireNoReparseAncestors(session);
                    lock (sessionLock) sessions.Add(session);
                    byte[] checksum;
                    using (UpdateHttpResponse response = Open(new Uri(release.Checksum.Url), false, token))
                    {
                        RequireSuccess(response.Status);
                        checksum = ReadBounded(response, MaximumChecksumBytes, token);
                        if (checksum.LongLength != release.Checksum.Size) throw Truncated();
                    }
                    string expected = ParseChecksum(checksum, release.Package.Name);
                    VerifyDigest(checksum, release.Checksum.Digest);
                    string archive = Path.Combine(session, release.Package.Name);
                    string partial = archive + ".partial";
                    using (UpdateHttpResponse response = Open(new Uri(release.Package.Url), false, token))
                    {
                        RequireSuccess(response.Status);
                        if (response.Length >= 0 && response.Length != release.Package.Size) throw Truncated();
                        using (FileStream output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81920];
                            long length = 0;
                            int count;
                            while ((count = response.Body.Read(buffer, 0, buffer.Length)) != 0)
                            {
                                token.ThrowIfCancellationRequested();
                                if (length > release.Package.Size - count) throw Truncated();
                                output.Write(buffer, 0, count);
                                length += count;
                                if (progress != null) progress.Report(new UpdateProgress { Phase = "downloading", Completed = length, Total = release.Package.Size });
                            }
                            if (length != release.Package.Size) throw Truncated();
                            output.Flush(true);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(partial, archive);
                    if (progress != null) progress.Report(new UpdateProgress { Phase = "verifying", Completed = 0, Total = 0 });
                    string actual = UpdatePackage.Sha256(archive, token);
                    if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException("package_checksum", "更新包校验失败，请重新下载。");
                    if (!String.IsNullOrEmpty(release.Package.Digest) && !String.Equals(actual, release.Package.Digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException("asset_digest", "更新包与 GitHub 提供的摘要不一致。");
                    string payload = Path.Combine(session, "payload");
                    UpdatePackage.Extract(archive, payload, progress, token);
                    if (progress != null) progress.Report(new UpdateProgress { Phase = "verifying", Completed = 0, Total = 0 });
                    UpdatePackage.ValidateDirectory(payload, release.Version, token);
                    token.ThrowIfCancellationRequested();
                    return new PreparedUpdate { DirectoryPath = payload, SessionDirectory = session, Version = release.Version, PackageSha256 = actual };
                }
                catch (Exception error)
                {
                    if (session != null) CleanupSession(session);
                    token.ThrowIfCancellationRequested();
                    if (error is OperationCanceledException || error is UpdateException) throw;
                    WebException web = error as WebException;
                    if (web != null) throw NetworkError(web);
                    if (error is InvalidDataException) throw new UpdateException("package_invalid", "更新压缩包已损坏或格式不正确。");
                    if (error is IOException || error is UnauthorizedAccessException)
                        throw new UpdateException("stage_io", "无法保存或校验更新包，请检查磁盘空间和目录写入权限。");
                    throw;
                }
            }, cancellationToken, TimeSpan.FromMinutes(30));
        }

        private static Task<T> RunBounded<T>(Func<CancellationToken, T> work, CancellationToken callerToken, TimeSpan limit)
        {
            return Task.Run(delegate {
                using (CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(callerToken))
                {
                    lifetime.CancelAfter(limit);
                    try { return work(lifetime.Token); }
                    catch (OperationCanceledException)
                    {
                        callerToken.ThrowIfCancellationRequested();
                        throw new UpdateException("network_timeout", "更新操作超时，请稍后重试。");
                    }
                }
            }, callerToken);
        }

        private void ValidateDownload(UpdateRelease release)
        {
            Version tagVersion;
            if (release == null || !TryParseStableVersion(release.Tag, out tagVersion) || tagVersion != release.Version ||
                release.Version <= currentVersion || release.Version < new Version(0, 6, 0, 0))
                throw new UpdateException("not_newer", "所选版本不是可安装的新版本。");
            string name = "WechatMentions-" + release.Version.ToString(3) + "-win-x64.zip";
            if (release.Package == null || release.Checksum == null || release.Package.Name != name || release.Checksum.Name != name + ".sha256")
                throw new UpdateException("asset_missing", "此发行版缺少便携更新包或 SHA-256 校验文件，请查看发布页面。");
            ValidateAssetUrl(release.Package.Url, release.Tag, release.Package.Name);
            ValidateAssetUrl(release.Checksum.Url, release.Tag, release.Checksum.Name);
            if (release.Package.Size <= 0 || release.Package.Size > MaximumPackageBytes || release.Checksum.Size <= 0 || release.Checksum.Size > MaximumChecksumBytes)
                throw new UpdateException("asset_size", "更新附件的大小不符合要求。");
            ValidateDigest(release.Package.Digest);
            ValidateDigest(release.Checksum.Digest);
        }

        internal static void ValidateAssetUrl(string text, string tag, string name)
        {
            Uri uri;
            string expected = "https://github.com/" + Repository + "/releases/download/" + tag + "/" + name;
            if (!Uri.TryCreate(text, UriKind.Absolute, out uri) || !String.Equals(text, expected, StringComparison.Ordinal) || !IsTrustedUri(uri, false))
                throw new UpdateException("unsafe_source", "更新附件地址不属于指定的 GitHub 仓库。");
        }

        internal static bool IsTrustedUri(Uri uri, bool metadata)
        {
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
                !String.IsNullOrEmpty(uri.UserInfo) || !String.IsNullOrEmpty(uri.Fragment)) return false;
            if (metadata) return uri.AbsoluteUri == MetadataUrl;
            if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.Ordinal) && String.IsNullOrEmpty(uri.Query);
            return uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        private UpdateHttpResponse Open(Uri initial, bool metadata, CancellationToken token)
        {
            Uri current = initial;
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsTrustedUri(current, metadata)) throw new UpdateException("unsafe_redirect", "更新请求跳转到了未允许的地址，已停止请求。");
                UpdateHttpResponse response = transport.Send(current, metadata, token);
                if (response.Status != 301 && response.Status != 302 && response.Status != 303 && response.Status != 307 && response.Status != 308)
                    return response;
                string location = response.Location;
                response.Dispose();
                Uri next;
                if (redirects == 5 || String.IsNullOrEmpty(location) || !Uri.TryCreate(current, location, out next) || !IsTrustedUri(next, metadata))
                    throw new UpdateException("unsafe_redirect", "更新请求的重定向地址不符合要求。");
                // Once on the asset CDN, do not allow a return to an unrelated GitHub download path.
                if (next.Host == "github.com" && next.AbsoluteUri != initial.AbsoluteUri)
                    throw new UpdateException("unsafe_redirect", "更新请求跳转到了不同的发行附件。");
                current = next;
            }
            throw new UpdateException("unsafe_redirect");
        }

        private static byte[] ReadBounded(UpdateHttpResponse response, int maximum, CancellationToken token)
        {
            if (response.Length > maximum) throw new UpdateException("response_limit", "GitHub 返回的数据超过允许的大小。");
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int count;
                while ((count = response.Body.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (output.Length > maximum - count) throw new UpdateException("response_limit", "GitHub 返回的数据超过允许的大小。");
                    output.Write(buffer, 0, count);
                }
                if (response.Length >= 0 && output.Length != response.Length) throw Truncated();
                return output.ToArray();
            }
        }

        internal static string ParseChecksum(byte[] body, string name)
        {
            string text = new UTF8Encoding(false, true).GetString(body).TrimEnd('\r', '\n');
            if (text.Length != 66 + name.Length || !UpdatePackage.IsHash(text.Substring(0, Math.Min(64, text.Length))) ||
                text.Substring(64, 2) != "  " || text.Substring(66) != name)
                throw new UpdateException("checksum_invalid", "更新包的 SHA-256 校验文件格式不正确。");
            return text.Substring(0, 64).ToLowerInvariant();
        }

        private static void ValidateDigest(string digest)
        {
            if (String.IsNullOrEmpty(digest)) return;
            if (!digest.StartsWith("sha256:", StringComparison.Ordinal) || !UpdatePackage.IsHash(digest.Substring(7)))
                throw new UpdateException("asset_digest", "GitHub 附件摘要格式不正确。");
        }

        private static void VerifyDigest(byte[] content, string digest)
        {
            if (String.IsNullOrEmpty(digest)) return;
            using (System.Security.Cryptography.SHA256 hash = System.Security.Cryptography.SHA256.Create())
                if (!String.Equals(UpdatePackage.Hex(hash.ComputeHash(content)), digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("asset_digest", "校验文件与 GitHub 提供的摘要不一致。");
        }

        private static UpdateException Truncated()
        { return new UpdateException("download_size", "下载内容不完整或大小不符，请重新下载。"); }

        private static UpdateException NetworkError(WebException error)
        {
            if (error.Status == WebExceptionStatus.Timeout)
                return new UpdateException("network_timeout", "连接 GitHub 超时，请稍后重试。");
            return new UpdateException("network_unavailable", "无法连接 GitHub，请检查网络后重试。");
        }

        private static void RequireSuccess(int status)
        {
            if (status == 200) return;
            if (status == 403 || status == 429) throw new UpdateException("rate_limited", "GitHub 暂时限制了请求，请稍后重试。");
            if (status == 404) throw new UpdateException("asset_missing", "GitHub 上暂时找不到这个更新附件。");
            throw new UpdateException("http_error", "GitHub 暂时无法提供更新，请稍后重试。");
        }

        internal void CleanupPrepared(PreparedUpdate prepared)
        { if (prepared != null && !String.IsNullOrEmpty(prepared.SessionDirectory)) CleanupSession(prepared.SessionDirectory); }

        private void CleanupSession(string session)
        {
            lock (sessionLock)
            {
                if (!sessions.Contains(session)) return;
                try
                {
                    UpdatePackage.RequireNoReparseAncestors(session);
                    if (Directory.Exists(session)) DeleteOwnedTree(session);
                    sessions.Remove(session);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (UpdateException) { }
            }
        }

        private static void DeleteOwnedTree(string directory)
        {
            UpdatePackage.RequireNoReparseAncestors(directory);
            foreach (string path in Directory.GetFiles(directory))
            { UpdatePackage.RequireNoReparseAncestors(path); File.Delete(path); }
            foreach (string child in Directory.GetDirectories(directory)) DeleteOwnedTree(child);
            Directory.Delete(directory, false);
        }
    }
}
