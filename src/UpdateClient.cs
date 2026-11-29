using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private readonly Func<HttpWebRequest, IWebProxy, CancellationToken, UpdateHttpResponse> sendRequest;
        private readonly Func<Uri, IWebProxy> systemProxy;
        private readonly Func<IWebProxy> nativeSystemProxy;

        internal UpdateWebTransport() : this(SendRequest, ResolveSystemProxy, CreateSystemProxy) { }
        internal UpdateWebTransport(Func<HttpWebRequest, IWebProxy, CancellationToken, UpdateHttpResponse> sendRequest,
            Func<Uri, IWebProxy> systemProxy, Func<IWebProxy> nativeSystemProxy = null)
        {
            if (sendRequest == null || systemProxy == null) throw new ArgumentNullException();
            this.sendRequest = sendRequest; this.systemProxy = systemProxy;
            this.nativeSystemProxy = nativeSystemProxy ?? (() => null);
        }

        internal static HttpWebRequest CreateRequest(Uri uri, bool metadata)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "GET";
            request.UserAgent = "WechatMentions-Updater";
            bool github = metadata && uri.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase);
            request.Accept = metadata ? (github ? "application/vnd.github+json" : "application/json") : "application/octet-stream";
            if (github) request.Headers["X-GitHub-Api-Version"] = "2022-11-28";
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
            if (!PreferDirect(uri)) return SendUsingProxy(uri, metadata, nativeSystemProxy(), 30000, token);
            try { return SendUsingProxy(uri, metadata, null, metadata ? 3000 : 5000, token); }
            catch (WebException error)
            {
                token.ThrowIfCancellationRequested();
                if (error.Status != WebExceptionStatus.ConnectFailure && error.Status != WebExceptionStatus.NameResolutionFailure &&
                    error.Status != WebExceptionStatus.Timeout) throw;
                IWebProxy proxy = ResolveProxy(uri, token);
                token.ThrowIfCancellationRequested();
                // A missing/bypassed system proxy is the same route; do not retry it.
                if (proxy == null) throw;
                return SendUsingProxy(uri, metadata, proxy, 30000, token);
            }
        }

        internal static bool PreferDirect(Uri uri)
        {
            return uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
                String.IsNullOrEmpty(uri.UserInfo) && String.IsNullOrEmpty(uri.Fragment) &&
                (uri.Host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase) ||
                 uri.Host.Equals("foruda.gitee.com", StringComparison.OrdinalIgnoreCase));
        }

        private static IWebProxy ResolveSystemProxy(Uri uri)
        { return ResolveSystemProxy(uri, WebRequest.DefaultWebProxy); }

        internal static IWebProxy CreateSystemProxy()
        {
            // Keep the native PAC/failover implementation inside HttpWebRequest,
            // where Abort and its deadline remain effective. This is a fresh instance.
            IWebProxy proxy = WebRequest.GetSystemWebProxy();
            if (proxy != null) proxy.Credentials = null;
            return proxy;
        }

        internal static IWebProxy ResolveSystemProxy(Uri uri, IWebProxy configured)
        {
            if (configured == null || configured.IsBypassed(uri)) return null;
            Uri target = configured.GetProxy(uri);
            if (target == null || target == uri) return null;
            // Snapshot only this route; never change the process/system proxy or forward credentials.
            UriBuilder anonymous = new UriBuilder(target) { UserName = String.Empty, Password = String.Empty };
            return new WebProxy(anonymous.Uri) { Credentials = null };
        }

        private IWebProxy ResolveProxy(Uri uri, CancellationToken token)
        {
            // PAC/WPAD evaluation may block independently of HttpWebRequest.
            // Stop waiting on cancellation/deadline and never send a late request.
            Task<IWebProxy> resolution = Task.Run(() => systemProxy(uri));
            resolution.ContinueWith(failed => { failed.Exception.Handle(error => true); },
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (Task.WaitAny(new Task[] { resolution }, 10000, token) < 0)
                throw new WebException("System proxy resolution timed out.", WebExceptionStatus.Timeout);
            token.ThrowIfCancellationRequested();
            return resolution.GetAwaiter().GetResult();
        }

        private UpdateHttpResponse SendUsingProxy(Uri uri, bool metadata, IWebProxy proxy, int timeout, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            HttpWebRequest request = CreateRequest(uri, metadata);
            request.Timeout = timeout;
            return sendRequest(request, proxy, token);
        }

        private static UpdateHttpResponse SendRequest(HttpWebRequest request, IWebProxy proxy, CancellationToken token)
        {
            CancellationTokenRegistration registration = token.Register(request.Abort);
            // HttpWebRequest.Timeout alone may not bound DNS resolution. Abort only
            // while waiting for headers; the returned body keeps its 30-second read timeout.
            object deadlineLock = new object();
            bool headersReceived = false, deadlineExpired = false;
            Timer deadline = new Timer(delegate {
                lock (deadlineLock)
                {
                    if (headersReceived) return;
                    deadlineExpired = true;
                    request.Abort();
                }
            }, null, request.Timeout, Timeout.Infinite);
            HttpWebResponse response = null;
            try
            {
                try
                {
                    // Assigning Proxy can itself evaluate native PAC. Do it only
                    // after Abort and the connection deadline have been registered.
                    request.Proxy = proxy;
                    token.ThrowIfCancellationRequested();
                    response = (HttpWebResponse)request.GetResponse();
                }
                catch (WebException error)
                {
                    response = error.Response as HttpWebResponse;
                    token.ThrowIfCancellationRequested();
                    // A TLS or HTTP failure must never become a proxy retry, even
                    // if the connection deadline happens to fire concurrently.
                    if (error.Status == WebExceptionStatus.TrustFailure || error.Status == WebExceptionStatus.SecureChannelFailure) throw;
                    bool expired;
                    lock (deadlineLock) { headersReceived = true; expired = deadlineExpired; }
                    if (response == null && expired)
                    {
                        if (error.Response != null) error.Response.Close();
                        throw new WebException("Update connection deadline exceeded.", WebExceptionStatus.Timeout);
                    }
                    if (response == null) throw;
                }
                lock (deadlineLock)
                {
                    headersReceived = true;
                    if (deadlineExpired && response.StatusCode == HttpStatusCode.OK)
                        throw new WebException("Update connection deadline exceeded.", WebExceptionStatus.Timeout);
                }
                return new UpdateHttpResponse { Status = (int)response.StatusCode, Location = response.Headers["Location"],
                    Length = response.ContentLength, Body = response.StatusCode == HttpStatusCode.OK ? response.GetResponseStream() : Stream.Null,
                    Owner = response, Cancellation = registration };
            }
            catch
            {
                try { if (response != null) response.Close(); }
                finally { registration.Dispose(); }
                throw;
            }
            finally { lock (deadlineLock) headersReceived = true; deadline.Dispose(); }
        }
    }

    internal sealed class UpdateClient
    {
        internal const string Repository = "yinzhipeng123/wechat-mentions";
        internal const string MetadataUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
        internal const string GiteeMetadataUrl = "https://gitee.com/api/v5/repos/" + Repository + "/releases?per_page=100&page=1&direction=desc";
        internal const long MaximumPackageBytes = 512L * 1024 * 1024;
        private const int MaximumMetadataBytes = 2 * 1024 * 1024;
        private const int MaximumChecksumBytes = 4096;
        private readonly IUpdateTransport transport;
        private readonly Version currentVersion;
        private readonly Func<long> milliseconds;
        private readonly TimeSpan metadataTimeout;
        private readonly object sessionLock = new object();
        private readonly HashSet<string> sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal UpdateClient() : this(new UpdateWebTransport(), typeof(UpdateClient).Assembly.GetName().Version) { }
        internal UpdateClient(IUpdateTransport transport, Version currentVersion)
            : this(transport, currentVersion, null, TimeSpan.FromSeconds(12)) { }
        internal UpdateClient(IUpdateTransport transport, Version currentVersion, Func<long> elapsedMilliseconds, TimeSpan sourceMetadataTimeout)
        {
            if (transport == null || currentVersion == null) throw new ArgumentNullException();
            if (sourceMetadataTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException("sourceMetadataTimeout");
            this.transport = transport;
            this.currentVersion = NormalizeVersion(currentVersion);
            Stopwatch watch = Stopwatch.StartNew();
            milliseconds = elapsedMilliseconds ?? (() => watch.ElapsedMilliseconds);
            metadataTimeout = sourceMetadataTimeout;
        }

        internal static string ChannelName(UpdateChannel channel)
        { return channel == UpdateChannel.Auto ? "自动（优先国内源）" : SourceName(channel); }

        internal static string SourceName(UpdateChannel source)
        { return source == UpdateChannel.Gitee ? "Gitee" : source == UpdateChannel.GitHub ? "GitHub" : "自动"; }

        internal static string GitHubTagUrl(string tag)
        { RequireStableTag(tag); return "https://api.github.com/repos/" + Repository + "/releases/tags/" + tag; }

        internal static string GiteeTagUrl(string tag)
        { RequireStableTag(tag); return "https://gitee.com/api/v5/repos/" + Repository + "/releases/tags/" + tag; }

        internal static string GiteeAttachmentsUrl(long id)
        {
            if (id <= 0) throw new UpdateException("metadata_invalid", "发行编号格式不正确。");
            return "https://gitee.com/api/v5/repos/" + Repository + "/releases/" + id.ToString(CultureInfo.InvariantCulture) + "/attach_files";
        }

        private static void RequireStableTag(string tag)
        { Version ignored; if (!TryParseStableVersion(tag, out ignored)) throw new UpdateException("metadata_invalid", "发行版本格式不正确。"); }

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
        { return CheckAsync(UpdateChannel.GitHub, cancellationToken); }

        private sealed class SourceResult
        {
            internal UpdateRelease Release;
            internal UpdateException Error;
        }

        internal async Task<UpdateRelease> CheckAsync(UpdateChannel channel, CancellationToken cancellationToken)
        {
            if (channel != UpdateChannel.Auto && channel != UpdateChannel.GitHub && channel != UpdateChannel.Gitee)
                throw new ArgumentOutOfRangeException("channel");
            cancellationToken.ThrowIfCancellationRequested();
            if (channel != UpdateChannel.Auto)
            {
                UpdateRelease fixedRelease = await RunBounded<UpdateRelease>(token => QuerySource(channel, null, token),
                    cancellationToken, metadataTimeout).ConfigureAwait(false);
                if (fixedRelease != null) fixedRelease.Channel = channel;
                return fixedRelease;
            }
            Task<SourceResult> githubTask = CheckSource(UpdateChannel.GitHub, cancellationToken);
            Task<SourceResult> giteeTask = CheckSource(UpdateChannel.Gitee, cancellationToken);
            await Task.WhenAll(githubTask, giteeTask).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            SourceResult github = githubTask.Result, gitee = giteeTask.Result;
            // A security or format failure is not disguised as a network fallback.
            if (github.Error != null && !CanFallback(github.Error)) throw github.Error;
            if (gitee.Error != null && !CanFallback(gitee.Error)) throw gitee.Error;
            if (github.Error != null && gitee.Error != null)
                throw new UpdateException("network_unavailable", "GitHub 与 Gitee 均暂时无法完成版本检查，请稍后重试。");
            UpdateRelease selected = github.Release;
            if (gitee.Release != null && (selected == null || gitee.Release.Version >= selected.Version)) selected = gitee.Release;
            bool incompleteMirror = false;
            if (selected != null && github.Release != null && gitee.Release != null && github.Release.Version == gitee.Release.Version)
            {
                if (github.Release.Package != null && github.Release.Checksum != null &&
                    (gitee.Release.Package == null || gitee.Release.Checksum == null))
                { selected = github.Release; incompleteMirror = true; }
                if (github.Release.Package != null && gitee.Release.Package != null)
                {
                    if (github.Release.Package.Size != gitee.Release.Package.Size || github.Release.Package.Name != gitee.Release.Package.Name)
                        throw SourceMismatch();
                    if (!String.IsNullOrEmpty(github.Release.Package.Digest) && !String.IsNullOrEmpty(gitee.Release.Package.Digest) &&
                        !String.Equals(github.Release.Package.Digest, gitee.Release.Package.Digest, StringComparison.OrdinalIgnoreCase)) throw SourceMismatch();
                    if (!String.IsNullOrEmpty(github.Release.Package.Digest)) selected.ExpectedSha256 = github.Release.Package.Digest.Substring(7);
                }
            }
            string warning = github.Error != null ? "GitHub 未能完成检查；以下结果仅来自 Gitee。"
                : gitee.Error != null ? "Gitee 未能完成检查；以下结果仅来自 GitHub。"
                : incompleteMirror ? "Gitee 的同版本附件尚未齐备，当前使用 GitHub。" : null;
            if (selected == null && warning != null) selected = new UpdateRelease { Source = github.Error == null ? UpdateChannel.GitHub : UpdateChannel.Gitee };
            if (selected != null) { selected.Channel = UpdateChannel.Auto; selected.CheckWarning = warning; }
            return selected;
        }

        private async Task<SourceResult> CheckSource(UpdateChannel source, CancellationToken token)
        {
            try { return new SourceResult { Release = await RunBounded<UpdateRelease>(inner => QuerySource(source, null, inner), token, metadataTimeout).ConfigureAwait(false) }; }
            catch (UpdateException error) { return new SourceResult { Error = error }; }
        }

        private UpdateRelease QuerySource(UpdateChannel source, string exactTag, CancellationToken token)
        {
            try
            {
                if (source == UpdateChannel.GitHub)
                {
                    string json = ReadMetadata(exactTag == null ? MetadataUrl : GitHubTagUrl(exactTag), source, exactTag == null, token);
                    UpdateRelease github = json == null ? null : ParseRelease(json);
                    token.ThrowIfCancellationRequested();
                    return github;
                }
                Dictionary<string, object> selected = null;
                Version selectedVersion = null;
                if (exactTag == null)
                {
                    // Scan a bounded number of pages, since update order is not version order.
                    for (int page = 1; page <= 10; page++)
                    {
                        string url = page == 1 ? GiteeMetadataUrl : GiteeMetadataUrl.Replace("page=1&", "page=" + page.ToString(CultureInfo.InvariantCulture) + "&");
                        object[] entries = ParseJson(ReadMetadata(url, source, false, token)) as object[];
                        if (entries == null || entries.Length > 100) throw MetadataInvalid();
                        foreach (object value in entries)
                        {
                            Dictionary<string, object> entry = value as Dictionary<string, object>;
                            Version version;
                            if (!GiteeStable(entry, out version)) continue;
                            if (selectedVersion == null || version > selectedVersion) { selected = entry; selectedVersion = version; }
                            else if (version == selectedVersion) throw new UpdateException("metadata_invalid", "Gitee 返回了重复的发行版本。");
                        }
                        if (entries.Length < 100) break;
                        if (page == 10) throw new UpdateException("response_limit", "Gitee 发行列表超过允许的检查范围。");
                    }
                }
                else
                {
                    selected = ParseJson(ReadMetadata(GiteeTagUrl(exactTag), source, false, token)) as Dictionary<string, object>;
                    if (selected == null) throw new UpdateException("asset_missing", "Gitee 暂时没有所选版本的发行附件。");
                    if (!GiteeStable(selected, out selectedVersion)) return null;
                }
                if (selected == null) return null;
                long id = PositiveNumber(selected, "id", Int64.MaxValue, "metadata_invalid");
                object[] assets = ParseJson(ReadMetadata(GiteeAttachmentsUrl(id), source, false, token)) as object[];
                UpdateRelease result = MakeRelease(selected, selectedVersion, source);
                ParseAssets(result, assets);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) { throw; }
            catch (UpdateException) { throw; }
            catch (WebException error) { token.ThrowIfCancellationRequested(); throw NetworkError(error); }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                if (error is IOException) throw new UpdateException("network_unavailable", "无法读取更新服务的响应，请稍后重试。");
                if (error is ArgumentException || error is InvalidOperationException || error is DecoderFallbackException) throw MetadataInvalid();
                throw;
            }
        }

        private string ReadMetadata(string url, UpdateChannel source, bool missingIsEmpty, CancellationToken token)
        {
            using (UpdateHttpResponse response = Open(new Uri(url), true, source, token))
            {
                if (response.Status == 404 && missingIsEmpty) return null;
                RequireSuccess(response.Status);
                return new UTF8Encoding(false, true).GetString(ReadBounded(response, MaximumMetadataBytes, token));
            }
        }

        private static object ParseJson(string json)
        {
            try { return new JavaScriptSerializer { MaxJsonLength = MaximumMetadataBytes, RecursionLimit = 20 }.DeserializeObject(json); }
            catch (ArgumentException) { throw MetadataInvalid(); }
            catch (InvalidOperationException) { throw MetadataInvalid(); }
        }

        private static UpdateException MetadataInvalid()
        { return new UpdateException("metadata_invalid", "更新服务返回的版本信息格式不正确。"); }

        private static bool GiteeStable(Dictionary<string, object> data, out Version version)
        {
            version = null;
            object prerelease;
            if (data == null || !data.TryGetValue("prerelease", out prerelease) || !(prerelease is bool)) throw MetadataInvalid();
            if ((bool)prerelease) return false;
            return TryParseStableVersion(StringField(data, "tag_name", true), out version);
        }

        private static UpdateRelease MakeRelease(Dictionary<string, object> data, Version version, UpdateChannel source)
        {
            string notes = StringField(data, "body", false) ?? "";
            if (notes.Length > 65536) notes = notes.Substring(0, 65536) + "\r\n（完整说明请查看发布页面）";
            string tag = StringField(data, "tag_name", true);
            return new UpdateRelease { Version = version, Tag = tag, Notes = notes, Source = source, Channel = source,
                PageUrl = "https://" + (source == UpdateChannel.Gitee ? "gitee.com" : "github.com") + "/" + Repository + "/releases/tag/" + tag };
        }

        private static long PositiveNumber(Dictionary<string, object> data, string name, long maximum, string code)
        {
            object value; long number;
            if (!data.TryGetValue(name, out value) || !(value is int || value is long) ||
                !Int64.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), out number) || number <= 0 || number > maximum)
                throw new UpdateException(code, "更新附件大小或发行编号不符合要求。");
            return number;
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
                if (required) throw new UpdateException("metadata_invalid", "更新版本信息缺少必要字段。");
                return null;
            }
            string text = item as string;
            if (text == null || (required && text.Length == 0)) throw new UpdateException("metadata_invalid", "更新版本信息字段格式不正确。");
            return text;
        }

        private static void ParseAssets(UpdateRelease release, object[] assets)
        {
            if (assets == null || assets.Length > 100) throw MetadataInvalid();
            string packageName = "WechatMentions-" + release.Version.ToString(3) + "-win-x64.zip";
            foreach (object value in assets)
            {
                Dictionary<string, object> data = value as Dictionary<string, object>;
                if (data == null) throw MetadataInvalid();
                string name = StringField(data, "name", true);
                bool package = name == packageName, checksum = name == packageName + ".sha256";
                if (!package && !checksum) continue;
                if (package && release.Package != null || checksum && release.Checksum != null)
                    throw new UpdateException("duplicate_asset", "发行版本中存在重复的更新附件。");
                string url = StringField(data, "browser_download_url", true);
                ValidateAssetUrl(url, release.Tag, name, release.Source);
                long size = PositiveNumber(data, "size", package ? MaximumPackageBytes : MaximumChecksumBytes, "asset_size");
                string digest = StringField(data, "digest", false);
                ValidateDigest(digest);
                UpdateAsset asset = new UpdateAsset { Id = PositiveNumber(data, "id", Int64.MaxValue, "metadata_invalid"),
                    Name = name, Url = url, Size = size, Digest = digest };
                if (package) release.Package = asset; else release.Checksum = asset;
            }
        }

        internal Task<PreparedUpdate> DownloadAsync(UpdateRelease release, string stageParent, IProgress<UpdateProgress> progress, CancellationToken cancellationToken)
        {
            return RunBounded<PreparedUpdate>(delegate(CancellationToken token) {
                ValidateDownload(release);
                string expected = null;
                try
                {
                    expected = ReadChecksum(release, token);
                    if (release.Channel == UpdateChannel.Auto &&
                        (release.ExpectedSha256 != null && !String.Equals(expected, release.ExpectedSha256, StringComparison.OrdinalIgnoreCase) ||
                        !String.IsNullOrEmpty(release.Package.Digest) && !String.Equals(expected, release.Package.Digest.Substring(7), StringComparison.OrdinalIgnoreCase)))
                        throw SourceMismatch();
                    return DownloadFromSource(release, expected, stageParent, progress, token, release.Channel == UpdateChannel.Auto);
                }
                catch (UpdateException error)
                {
                    token.ThrowIfCancellationRequested();
                    if (release.Channel != UpdateChannel.Auto || !CanFallback(error)) throw;
                    if (expected == null) expected = release.ExpectedSha256 ?? (String.IsNullOrEmpty(release.Package.Digest) ? null : release.Package.Digest.Substring(7));
                    if (expected == null)
                        throw new UpdateException("source_unverified", "当前来源尚未提供可验证的 SHA-256，不能安全切换镜像。请重新检查或选择其他来源。");
                    UpdateChannel alternateSource = release.Source == UpdateChannel.Gitee ? UpdateChannel.GitHub : UpdateChannel.Gitee;
                    Report(progress, "switching", alternateSource, 0, 0);
                    UpdateRelease alternate = RunWithDeadline(inner => QuerySource(alternateSource, release.Tag, inner), token, metadataTimeout);
                    RequireSameRelease(release, alternate);
                    ValidateDownload(alternate);
                    string alternateExpected = ReadChecksum(alternate, token);
                    if (!String.Equals(expected, alternateExpected, StringComparison.OrdinalIgnoreCase) ||
                        !String.IsNullOrEmpty(alternate.Package.Digest) && !String.Equals(expected, alternate.Package.Digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                        throw SourceMismatch();
                    return DownloadFromSource(alternate, expected, stageParent, progress, token, false);
                }
            }, cancellationToken, TimeSpan.FromMinutes(30));
        }

        private string ReadChecksum(UpdateRelease release, CancellationToken token)
        {
            return RunWithDeadline(delegate(CancellationToken inner) {
                try
                {
                    using (UpdateHttpResponse response = Open(new Uri(release.Checksum.Url), false, release.Source, inner, release.Checksum))
                    {
                        RequireSuccess(response.Status);
                        byte[] checksum = ReadBounded(response, MaximumChecksumBytes, inner);
                        if (checksum.LongLength != release.Checksum.Size) throw Truncated();
                        string expected = ParseChecksum(checksum, release.Package.Name);
                        VerifyDigest(checksum, release.Checksum.Digest);
                        return expected;
                    }
                }
                catch (WebException error) { inner.ThrowIfCancellationRequested(); throw NetworkError(error); }
                catch (IOException) { inner.ThrowIfCancellationRequested(); throw new UpdateException("network_unavailable", "更新校验文件的连接中断，请稍后重试。"); }
                catch (DecoderFallbackException) { throw new UpdateException("checksum_invalid", "更新校验文件不是有效的 UTF-8 文本。"); }
            }, token, metadataTimeout);
        }

        private static void RequireSameRelease(UpdateRelease original, UpdateRelease alternate)
        {
            if (alternate == null || alternate.Version != original.Version || alternate.Tag != original.Tag ||
                alternate.Package == null || alternate.Checksum == null || alternate.Package.Name != original.Package.Name ||
                alternate.Checksum.Name != original.Checksum.Name || alternate.Package.Size != original.Package.Size ||
                alternate.Checksum.Size != original.Checksum.Size) throw SourceMismatch();
        }

        private static UpdateException SourceMismatch()
        { return new UpdateException("source_mismatch", "两个更新来源的同版本附件或校验值不一致，已停止下载。请稍后重新检查。"); }

        private static bool CanFallback(UpdateException error)
        {
            return error.Code == "network_timeout" || error.Code == "network_unavailable" || error.Code == "network_slow" ||
                error.Code == "rate_limited" || error.Code == "http_error" || error.Code == "asset_missing" || error.Code == "asset_unavailable";
        }

        private PreparedUpdate DownloadFromSource(UpdateRelease release, string expected, string stageParent, IProgress<UpdateProgress> progress,
            CancellationToken token, bool allowSlowFallback)
        {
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
                    string archive = Path.Combine(session, release.Package.Name);
                    string partial = archive + ".partial";
                    Report(progress, "downloading", release.Source, 0, release.Package.Size);
                    using (UpdateHttpResponse response = Open(new Uri(release.Package.Url), false, release.Source, token, release.Package))
                    {
                        RequireSuccess(response.Status);
                        if (response.Length >= 0 && response.Length != release.Package.Size) throw Truncated();
                        using (FileStream output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            byte[] buffer = new byte[81920];
                            long length = 0;
                            long networkMilliseconds = 0, windowBytes = 0;
                            while (true)
                            {
                                long readStarted = milliseconds();
                                int count = ReadNetwork(response.Body, buffer, token);
                                networkMilliseconds += Math.Max(0, milliseconds() - readStarted);
                                if (count == 0) break;
                                token.ThrowIfCancellationRequested();
                                if (length > release.Package.Size - count) throw Truncated();
                                output.Write(buffer, 0, count);
                                length += count;
                                // Measure time waiting on the network, excluding local file writes.
                                // Low speed is an Auto source-selection heuristic, not
                                // a reason to abort the user's fixed or final source.
                                if (allowSlowFallback && networkMilliseconds >= 30000)
                                {
                                    if ((length - windowBytes) * 1000L / networkMilliseconds < 65536)
                                        throw new UpdateException("network_slow", "当前更新来源传输持续过慢，请切换来源或稍后重试。");
                                    networkMilliseconds = 0; windowBytes = length;
                                }
                                Report(progress, "downloading", release.Source, length, release.Package.Size);
                            }
                            if (length != release.Package.Size) throw Truncated();
                            output.Flush(true);
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(partial, archive);
                    Report(progress, "verifying", release.Source, 0, 0);
                    string actual = UpdatePackage.Sha256(archive, token);
                    if (!String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException("package_checksum", "更新包校验失败，请重新下载。");
                    if (!String.IsNullOrEmpty(release.Package.Digest) && !String.Equals(actual, release.Package.Digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                        throw new UpdateException("asset_digest", "更新包与发行源提供的摘要不一致。");
                    string payload = Path.Combine(session, "payload");
                    UpdatePackage.Extract(archive, payload, progress == null ? null : new SourceProgress(progress, release.Source), token);
                    Report(progress, "verifying", release.Source, 0, 0);
                    UpdatePackage.ValidateDirectory(payload, release.Version, token);
                    token.ThrowIfCancellationRequested();
                    return new PreparedUpdate { Source = release.Source, DirectoryPath = payload, SessionDirectory = session, Version = release.Version, PackageSha256 = actual };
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
        }

        private sealed class SourceProgress : IProgress<UpdateProgress>
        {
            private readonly IProgress<UpdateProgress> target;
            private readonly UpdateChannel source;
            internal SourceProgress(IProgress<UpdateProgress> target, UpdateChannel source) { this.target = target; this.source = source; }
            public void Report(UpdateProgress progress) { progress.Source = source; target.Report(progress); }
        }

        private static void Report(IProgress<UpdateProgress> progress, string phase, UpdateChannel source, long completed, long total)
        { if (progress != null) progress.Report(new UpdateProgress { Phase = phase, Source = source, Completed = completed, Total = total }); }

        private static Task<T> RunBounded<T>(Func<CancellationToken, T> work, CancellationToken callerToken, TimeSpan limit)
        {
            return Task.Run(() => RunWithDeadline(work, callerToken, limit), callerToken);
        }

        private static T RunWithDeadline<T>(Func<CancellationToken, T> work, CancellationToken callerToken, TimeSpan limit)
        {
            using (CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(callerToken))
            {
                lifetime.CancelAfter(limit);
                // Work checks its token before returning. Do not throw after a
                // prepared package has transferred ownership to its caller.
                try { return work(lifetime.Token); }
                catch (OperationCanceledException)
                {
                    callerToken.ThrowIfCancellationRequested();
                    throw new UpdateException("network_timeout", "更新来源响应超时，请稍后重试。");
                }
            }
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
            if (release.Source != UpdateChannel.GitHub && release.Source != UpdateChannel.Gitee)
                throw new UpdateException("unsafe_source", "更新来源不符合要求。");
            if (release.Channel != UpdateChannel.Auto && release.Channel != release.Source)
                throw new UpdateException("unsafe_source", "所选更新来源与下载来源不一致。");
            ValidateAssetUrl(release.Package.Url, release.Tag, release.Package.Name, release.Source);
            ValidateAssetUrl(release.Checksum.Url, release.Tag, release.Checksum.Name, release.Source);
            if (release.Package.Size <= 0 || release.Package.Size > MaximumPackageBytes || release.Checksum.Size <= 0 || release.Checksum.Size > MaximumChecksumBytes)
                throw new UpdateException("asset_size", "更新附件的大小不符合要求。");
            ValidateDigest(release.Package.Digest);
            ValidateDigest(release.Checksum.Digest);
            if (release.Source == UpdateChannel.Gitee && (release.Package.Id <= 0 || release.Checksum.Id <= 0))
                throw new UpdateException("metadata_invalid", "Gitee 更新附件缺少有效编号。");
        }

        internal static void ValidateAssetUrl(string text, string tag, string name)
        { ValidateAssetUrl(text, tag, name, UpdateChannel.GitHub); }

        internal static void ValidateAssetUrl(string text, string tag, string name, UpdateChannel source)
        {
            Uri uri;
            string expected = "https://" + (source == UpdateChannel.Gitee ? "gitee.com" : "github.com") + "/" + Repository + "/releases/download/" + tag + "/" + name;
            if (!Uri.TryCreate(text, UriKind.Absolute, out uri) || !String.Equals(text, expected, StringComparison.Ordinal) || !IsTrustedUri(uri, false, source))
                throw new UpdateException("unsafe_source", "更新附件地址不属于指定的发行仓库。");
        }

        internal static bool IsTrustedUri(Uri uri, bool metadata)
        {
            // Preserve the legacy static policy: only the fixed latest endpoint.
            return IsTrustedUri(uri, metadata, UpdateChannel.GitHub) && (!metadata || uri.AbsoluteUri == MetadataUrl);
        }

        internal static bool IsTrustedUri(Uri uri, bool metadata, UpdateChannel source)
        {
            if (uri == null || !uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
                !String.IsNullOrEmpty(uri.UserInfo) || !String.IsNullOrEmpty(uri.Fragment)) return false;
            if (source != UpdateChannel.GitHub && source != UpdateChannel.Gitee) return false;
            if (metadata)
            {
                string prefix = source == UpdateChannel.Gitee ? "https://gitee.com/api/v5/repos/" + Repository + "/releases"
                    : "https://api.github.com/repos/" + Repository + "/releases";
                if (source == UpdateChannel.GitHub && uri.AbsoluteUri == MetadataUrl) return true;
                if (source == UpdateChannel.Gitee)
                {
                    if (uri.AbsoluteUri == GiteeMetadataUrl) return true;
                    for (int page = 2; page <= 10; page++)
                        if (uri.AbsoluteUri == GiteeMetadataUrl.Replace("page=1&", "page=" + page.ToString(CultureInfo.InvariantCulture) + "&")) return true;
                    if (Regex.IsMatch(uri.AbsoluteUri, "\\A" + Regex.Escape(prefix) + "/[1-9][0-9]{0,18}/attach_files\\z", RegexOptions.CultureInvariant)) return true;
                }
                if (!uri.AbsoluteUri.StartsWith(prefix + "/tags/", StringComparison.Ordinal)) return false;
                Version parsed;
                return TryParseStableVersion(uri.AbsoluteUri.Substring((prefix + "/tags/").Length), out parsed);
            }
            if (source == UpdateChannel.Gitee)
            {
                if (uri.Host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase))
                    return uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.Ordinal) && String.IsNullOrEmpty(uri.Query);
                return uri.Host.Equals("foruda.gitee.com", StringComparison.OrdinalIgnoreCase);
            }
            if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return uri.AbsolutePath.StartsWith("/" + Repository + "/releases/download/", StringComparison.Ordinal) && String.IsNullOrEmpty(uri.Query);
            return uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAllowedRequest(Uri uri, Uri initial, bool metadata, UpdateChannel source, UpdateAsset asset)
        {
            if (metadata) return IsTrustedUri(uri, true, source) && uri.AbsoluteUri == initial.AbsoluteUri;
            // Gitee resolves the stable release URL through one asset-specific
            // repository path. Bind this hop to the attachment API's ID and name.
            string attachment = source == UpdateChannel.Gitee && asset != null && asset.Id > 0
                ? "https://gitee.com/" + Repository + "/attach_files/" + asset.Id.ToString(CultureInfo.InvariantCulture) + "/download/" + asset.Name : null;
            if (attachment != null && uri.AbsoluteUri == attachment) return true;
            if (!IsTrustedUri(uri, false, source)) return false;
            return (uri.Host != "github.com" && uri.Host != "gitee.com") || uri.AbsoluteUri == initial.AbsoluteUri;
        }

        private UpdateHttpResponse Open(Uri initial, bool metadata, UpdateChannel source, CancellationToken token, UpdateAsset asset = null)
        {
            Uri current = initial;
            for (int redirects = 0; redirects <= 5; redirects++)
            {
                token.ThrowIfCancellationRequested();
                if (!IsAllowedRequest(current, initial, metadata, source, asset))
                    throw new UpdateException("unsafe_redirect", "更新请求跳转到了未允许的地址，已停止请求。");
                UpdateHttpResponse response = transport.Send(current, metadata, token);
                if (response.Status != 301 && response.Status != 302 && response.Status != 303 && response.Status != 307 && response.Status != 308)
                    return response;
                string location = response.Location;
                response.Dispose();
                Uri next;
                if (redirects == 5 || String.IsNullOrEmpty(location) || !Uri.TryCreate(current, location, out next) ||
                    !IsAllowedRequest(next, initial, metadata, source, asset))
                    throw new UpdateException("unsafe_redirect", "更新请求的重定向地址不符合要求。");
                current = next;
            }
            throw new UpdateException("unsafe_redirect");
        }

        private static byte[] ReadBounded(UpdateHttpResponse response, int maximum, CancellationToken token)
        {
            if (response.Length > maximum) throw new UpdateException("response_limit", "更新来源返回的数据超过允许的大小。");
            using (MemoryStream output = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int count;
                while ((count = ReadNetwork(response.Body, buffer, token)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (output.Length > maximum - count) throw new UpdateException("response_limit", "更新来源返回的数据超过允许的大小。");
                    output.Write(buffer, 0, count);
                }
                if (response.Length >= 0 && output.Length != response.Length) throw Truncated();
                return output.ToArray();
            }
        }

        private static int ReadNetwork(Stream stream, byte[] buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try { return stream.Read(buffer, 0, buffer.Length); }
            catch (IOException) { token.ThrowIfCancellationRequested(); throw new UpdateException("network_unavailable", "更新来源的连接中断，请稍后重试。"); }
            catch (WebException error) { token.ThrowIfCancellationRequested(); throw NetworkError(error); }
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
                throw new UpdateException("asset_digest", "发行附件摘要格式不正确。");
        }

        private static void VerifyDigest(byte[] content, string digest)
        {
            if (String.IsNullOrEmpty(digest)) return;
            using (System.Security.Cryptography.SHA256 hash = System.Security.Cryptography.SHA256.Create())
                if (!String.Equals(UpdatePackage.Hex(hash.ComputeHash(content)), digest.Substring(7), StringComparison.OrdinalIgnoreCase))
                    throw new UpdateException("asset_digest", "校验文件与发行源提供的摘要不一致。");
        }

        private static UpdateException Truncated()
        { return new UpdateException("download_size", "下载内容不完整或大小不符，请重新下载。"); }

        private static UpdateException NetworkError(WebException error)
        {
            if (error.Status == WebExceptionStatus.TrustFailure || error.Status == WebExceptionStatus.SecureChannelFailure)
                return new UpdateException("tls_invalid", "更新来源的安全连接验证失败，已停止操作。");
            if (error.Status == WebExceptionStatus.Timeout)
                return new UpdateException("network_timeout", "连接更新来源超时，请稍后重试。");
            return new UpdateException("network_unavailable", "无法连接更新来源，请检查网络后重试。");
        }

        private static void RequireSuccess(int status)
        {
            if (status == 200) return;
            if (status == 403 || status == 429) throw new UpdateException("rate_limited", "更新来源暂时限制了请求，请稍后重试。");
            if (status == 404) throw new UpdateException("asset_missing", "更新来源暂时找不到这个发行或附件。");
            throw new UpdateException("http_error", "更新来源暂时无法提供更新，请稍后重试。");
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
