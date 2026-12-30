using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal sealed class ReaderException : Exception
    {
        public string Code { get; private set; }
        public ReaderException(string code) : base(code) { Code = code; }
    }

    internal sealed class ReaderSource
    {
        public string Root;
        public string Version;
        public string IdentityStamp;
        public string AccountId;
        public string AccountFolder;
        public List<ReaderProcess> Processes;
    }
    internal sealed class ReaderProcess
    {
        public int pid { get; set; }
        public string dll { get; set; }
        public long Started { get; set; }
    }

    // All records stay in memory. The private helper pipe is never copied to a log.
    internal sealed class HistoryWorker : IDisposable
    {
        public const string SupportedVersion = "4.2.1.57";
        public static readonly string[] VerifiedVersions = { "4.2.0.53", "4.2.1.56", "4.2.1.57" };
        public static readonly string[] SupportedVersions = VerifiedVersions;
        public static readonly string SupportedVersionsText = String.Join(" / ", VerifiedVersions);

        public static bool IsVerifiedVersion(string version)
        {
            return !String.IsNullOrEmpty(version) && VerifiedVersions.Contains(version, StringComparer.Ordinal);
        }

        public static bool IsSupportedVersion(string version)
        {
            return !String.IsNullOrEmpty(version) &&
                System.Text.RegularExpressions.Regex.IsMatch(version, @"^(?:[4-9]|[1-9][0-9]+)\.[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}$");
        }
        private static readonly object bindingsLock = new object();
        private static readonly Dictionary<int, Tuple<long, string>> verifiedProcesses = new Dictionary<int, Tuple<long, string>>();
        private readonly object sync = new object();
        private Process child;
        private bool cancelled;
        private readonly CancellationTokenSource waitingCancellation = new CancellationTokenSource();
        private readonly AccountOption account;
        private readonly Func<ReaderSource> sourceFactory;
        private readonly Func<ProcessStartInfo> startFactory;
        private ReaderSource source;
        public ReaderSource Source { get { return Volatile.Read(ref source); } }

        public HistoryWorker() { }
        public HistoryWorker(AccountOption selectedAccount) { account = selectedAccount; }
        internal HistoryWorker(Func<ReaderSource> sourceProvider, Func<ProcessStartInfo> startProvider)
        { sourceFactory = sourceProvider; startFactory = startProvider; }

        public static ReaderSource Detect(bool requireProcess = true)
        {
            List<Tuple<string, ReaderProcess>> candidates = new List<Tuple<string, ReaderProcess>>();
            bool running = false;
            bool unsupported = false;
            foreach (Process process in Process.GetProcessesByName("Weixin"))
            {
                using (process)
                {
                    running = true;
                    try
                    {
                        string executable = process.MainModule.FileName;
                        if (!String.Equals(Path.GetFileName(executable), "Weixin.exe", StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (ProcessModule module in process.Modules)
                        {
                            if (!String.Equals(module.ModuleName, "Weixin.dll", StringComparison.OrdinalIgnoreCase)) continue;
                            string dll = module.FileName;
                            string fileVersion = (FileVersionInfo.GetVersionInfo(dll).FileVersion ?? "").Trim();
                            string folderName = new DirectoryInfo(Path.GetDirectoryName(dll)).Name;
                            string version = IsSupportedVersion(fileVersion) ? fileVersion : IsSupportedVersion(folderName) ? folderName : null;
                            if (version == null)
                            { unsupported = true; continue; }
                            if (System.Text.RegularExpressions.Regex.IsMatch(folderName, @"^[0-9]+(?:\.[0-9]+){2,3}$") &&
                                !String.Equals(folderName, version, StringComparison.Ordinal))
                            { unsupported = true; continue; }
                            string installation = Path.GetDirectoryName(executable).TrimEnd(Path.DirectorySeparatorChar);
                            if (!dll.StartsWith(installation + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                            candidates.Add(Tuple.Create(version, new ReaderProcess { pid = process.Id, dll = dll, Started = process.StartTime.ToUniversalTime().Ticks }));
                            break;
                        }
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    catch (InvalidOperationException) { }
                    catch (IOException) { }
                }
            }
            if (requireProcess && candidates.Count == 0) throw new ReaderException(!running ? "WECHAT_NOT_RUNNING" : unsupported ? "UNSUPPORTED_VERSION" : "PROCESS_UNAVAILABLE");
            // The optional local file is a data-root preference, not an executable command.
            string preferred = null;
            string preference = Path.Combine(AppSettings.DirectoryPath, "data-root.txt");
            if (File.Exists(preference) && new FileInfo(preference).Length < 4096) preferred = File.ReadAllText(preference).Trim();
            string[] roots = { preferred, @"D:\xwechat_files", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "xwechat_files") };
            string root = roots.FirstOrDefault(path => !String.IsNullOrWhiteSpace(path) && Directory.Exists(path));
            if (root == null) throw new ReaderException("DATA_ROOT_NOT_FOUND");
            root = Path.GetFullPath(root);
            string stamp = IdentityStamp(root);
            string detectedVersion = candidates.Count > 0
                ? candidates.OrderByDescending(item => item.Item2.Started).First().Item1
                : SupportedVersion;
            List<ReaderProcess> matchedProcesses = candidates
                .Where(item => String.Equals(item.Item1, detectedVersion, StringComparison.Ordinal))
                .Select(item => item.Item2)
                .OrderByDescending(p => p.Started).Take(4).ToList();
            return new ReaderSource { Root = root, Version = detectedVersion, IdentityStamp = stamp,
                Processes = matchedProcesses };
        }

        public static string SourceStamp(ReaderSource source)
        {
            if (source == null) return null;
            if (String.IsNullOrEmpty(source.AccountFolder)) return IdentityStamp(source.Root);
            try
            {
                string root = Path.GetFullPath(source.Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                string folder = Path.GetFullPath(source.AccountFolder).TrimEnd(Path.DirectorySeparatorChar);
                DirectoryInfo directory = new DirectoryInfo(folder);
                if (!folder.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !directory.Exists ||
                    !String.Equals(directory.Parent.FullName.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                    (directory.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                string messageDir = Path.Combine(folder, "db_storage", "message");
                string first = Directory.GetFiles(messageDir, "message_*.db")
                    .Where(path => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"^message_[0-9]+\.db$"))
                    .OrderBy(path => path, StringComparer.Ordinal).FirstOrDefault();
                if (first == null) return null;
                byte[] salt = new byte[16];
                using (FileStream file = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    if (file.Read(salt, 0, salt.Length) != salt.Length) return null;
                return directory.CreationTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + Path.GetFileName(first) + ":" + Convert.ToBase64String(salt);
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
        }

        public static Task<AccountCatalog> ListAccountsAsync()
        {
            return ListAccountsAsync(CancellationToken.None);
        }

        public static Task<AccountCatalog> ListAccountsAsync(CancellationToken cancellation)
        { return ListAccountsAsync(cancellation, () => Detect(false), StartInfo); }

        internal static async Task<AccountCatalog> ListAccountsAsync(CancellationToken cancellation,
            Func<ReaderSource> sourceProvider, Func<ProcessStartInfo> startProvider)
        {
            using (await ReaderCoordinator.Shared.EnterAsync(true, cancellation))
            {
                try
                {
                    AccountCatalog catalog = await Task.Run(() => ReadAccounts(cancellation, sourceProvider, startProvider));
                    cancellation.ThrowIfCancellationRequested();
                    return catalog;
                }
                catch (Exception)
                {
                    cancellation.ThrowIfCancellationRequested();
                    throw;
                }
            }
        }

        private static AccountCatalog ReadAccounts(CancellationToken cancellation,
            Func<ReaderSource> sourceProvider, Func<ProcessStartInfo> startProvider)
        {
                cancellation.ThrowIfCancellationRequested();
                ReaderSource source = sourceProvider();
                JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 1024 * 1024 };
                using (Process process = new Process { StartInfo = startProvider() })
                {
                    object guard = new object();
                    bool started = false;
                    CancellationTokenRegistration registration = cancellation.Register(delegate {
                        lock (guard) { if (started) CloseWorkerInput(process); }
                    });
                    AccountCatalog result;
                    try
                    {
                        lock (guard)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            process.Start();
                            started = true;
                            process.ErrorDataReceived += delegate { };
                            process.BeginErrorReadLine();
                            process.StandardInput.WriteLine(json.Serialize(new { action = "accounts", root = source.Root }));
                            process.StandardInput.Flush();
                        }
                        string output = ReadAccountLine(process.StandardOutput);
                        cancellation.ThrowIfCancellationRequested();
                        WorkerEvent response = json.Deserialize<WorkerEvent>(output);
                        if (response == null || response.type != "accounts" || response.accounts == null)
                            throw new ReaderException(response == null ? "ACCOUNT_UNKNOWN" : response.code ?? "ACCOUNT_UNKNOWN");
                        var options = response.accounts.Select(item => new AccountOption { Id = item.id, Label = item.label, Folder = item.folder }).ToList();
                        if (options.Count == 0) throw new ReaderException("NO_LOCAL_ACCOUNTS");
                        if (options.Any(item => String.IsNullOrEmpty(item.Id) || String.IsNullOrEmpty(item.Folder)) || options.Select(item => item.Id).Distinct().Count() != options.Count)
                            throw new ReaderException("ACCOUNT_SOURCE_AMBIGUOUS");
                        result = new AccountCatalog { Accounts = options, DefaultAccountId = response.defaultAccountId };
                    }
                    finally
                    {
                        registration.Dispose();
                        lock (guard) { if (started) CloseWorkerInput(process); }
                        // Discovery is short metadata work. Even if cancellation
                        // arrives after it starts, wait for its actual process exit.
                        if (started) WaitForWorkerCleanup(process);
                    }
                    cancellation.ThrowIfCancellationRequested();
                    if (process.ExitCode != 0) throw new ReaderException("ACCOUNT_UNKNOWN");
                    return result;
                }
        }

        private static string ReadAccountLine(StreamReader output)
        {
            StringBuilder line = new StringBuilder();
            int character;
            while ((character = output.Read()) >= 0 && character != '\n')
            {
                if (line.Length >= 1024 * 1024) throw new ReaderException("ACCOUNT_UNKNOWN");
                if (character != '\r') line.Append((char)character);
            }
            return line.ToString();
        }

        internal static ProcessStartInfo StartInfo()
        {
            string executable = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reader", "WechatMentions.Reader.exe");
            if (!File.Exists(executable)) throw new ReaderException("HELPER_MISSING");
            return new ProcessStartInfo(executable) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(executable)
            };
        }

        public static string IdentityStamp(string root)
        {
            try
            {
                string config = Path.Combine(root, "all_users", "config", "global_config");
                StringBuilder stamp = new StringBuilder();
                foreach (string path in new[] { config, config + ".crc" })
                {
                    FileInfo file = new FileInfo(path);
                    if (!file.Exists) return null;
                    stamp.Append(file.Length).Append(':').Append(file.LastWriteTimeUtc.Ticks).Append(';');
                }
                return stamp.ToString();
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        public static bool IsSameProcess(ReaderProcess source)
        {
            try
            {
                using (Process process = Process.GetProcessById(source.pid))
                    return process.ProcessName == "Weixin" && process.StartTime.ToUniversalTime().Ticks == source.Started;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        public async Task<HistoryResult> ReadAsync(Action<SourceStatus> progress)
        {
            try
            {
                using (await ReaderCoordinator.Shared.EnterAsync(true, waitingCancellation.Token))
                    return await Task.Run(() => Read(progress));
            }
            catch (OperationCanceledException) { throw new ReaderException("CANCELLED"); }
        }

        internal static ReaderSource PrepareSource(AccountOption account)
        {
            ReaderSource detected = Detect();
            if (account != null)
            {
                detected.AccountId = account.Id;
                detected.AccountFolder = account.Folder;
                detected.IdentityStamp = SourceStamp(detected);
                lock (bindingsLock)
                {
                    // A previous page authentication is a scheduling hint only; every read authenticates again.
                    detected.Processes = detected.Processes.OrderBy(p => {
                        Tuple<long, string> bound;
                        if (!verifiedProcesses.TryGetValue(p.pid, out bound) || bound.Item1 != p.Started) return 1;
                        return bound.Item2 == account.Id ? 0 : 2;
                    }).ThenByDescending(p => p.Started).ToList();
                }
            }
            if (detected.IdentityStamp == null) throw new ReaderException("ACCOUNT_UNKNOWN");
            return detected;
        }

        internal static void RememberSource(ReaderSource detected, int pid, string accountId)
        {
            ReaderProcess matched = detected.Processes.FirstOrDefault(p => p.pid == pid);
            if (matched == null || !IsSameProcess(matched)) throw new ReaderException("ACCOUNT_CHANGED");
            lock (bindingsLock) verifiedProcesses[matched.pid] = Tuple.Create(matched.Started, accountId);
        }

        private HistoryResult Read(Action<SourceStatus> progress)
        {
            ReaderSource detected = sourceFactory == null ? PrepareSource(account) : sourceFactory();
            // The UI timer must only observe a fully bound source, never mixed global/account stamps.
            Volatile.Write(ref source, detected);
            JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024, RecursionLimit = 64 };
            ProcessStartInfo start = startFactory == null ? StartInfo() : startFactory();
            HistoryResult result = null;
            string error = null;
            using (Process process = new Process { StartInfo = start })
            {
                bool started = false;
                try
                {
                    lock (sync)
                    {
                        if (cancelled) throw new ReaderException("CANCELLED");
                        child = process;
                        process.Start();
                        started = true;
                        // Drain stderr so a native dependency cannot block; never retain it.
                        process.ErrorDataReceived += delegate { };
                        process.BeginErrorReadLine();
                        var request = new Dictionary<string, object> { { "root", Source.Root }, { "version", Source.Version }, { "processes", Source.Processes } };
                        if (account != null) request["accountId"] = account.Id;
                        process.StandardInput.WriteLine(json.Serialize(request));
                        process.StandardInput.Flush();
                    }
                    string line;
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        WorkerEvent message = json.Deserialize<WorkerEvent>(line);
                        if (message == null) continue;
                        if (message.type == "progress") progress(ProgressStatus(message, Source.Version));
                        else if (message.type == "error") error = message.code ?? "READ_FAILED";
                        else if (message.type == "cancelled") error = message.code ?? "CANCELLED";
                        else if (message.type == "result" && message.data != null) result = ConvertResult(message.data);
                    }
                    process.WaitForExit();
                    if (cancelled) throw new ReaderException("CANCELLED");
                    if (SourceStamp(Source) != Source.IdentityStamp) throw new ReaderException("ACCOUNT_CHANGED");
                    if (error != null) throw new ReaderException(error);
                    if (process.ExitCode != 0 || result == null) throw new ReaderException("READ_FAILED");
                    if (account != null && result.AccountId != account.Id) throw new ReaderException("ACCOUNT_CHANGED");
                    RememberSource(Source, result.SourcePid, result.AccountId);
                    return result;
                }
                finally
                {
                    lock (sync)
                    {
                        child = null;
                        if (started) CloseWorkerInput(process);
                    }
                    // Keep the coordinator lease until even an invalid/partial
                    // protocol stream has cooperatively cleaned up and exited.
                    if (started) WaitForWorkerCleanup(process);
                }
            }
        }

        internal static void CloseWorkerInput(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.StandardInput.WriteLine("cancel");
                    process.StandardInput.Flush();
                }
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            // EOF is an independent cancellation path if the command write failed.
            try { process.StandardInput.Close(); }
            catch (IOException) { }
            catch (InvalidOperationException) { }
        }

        internal static void WaitForWorkerCleanup(Process process)
        {
            try
            {
                // A helper may already be writing when parsing fails. Drain into a
                // fixed buffer, retaining no records, so its pipe cannot block exit.
                char[] discard = new char[4096];
                while (process.StandardOutput.Read(discard, 0, discard.Length) > 0) { }
                Array.Clear(discard, 0, discard.Length);
            }
            catch (IOException) { }
            catch (InvalidOperationException) { }
            finally { process.WaitForExit(); }
        }

        public void Cancel()
        {
            waitingCancellation.Cancel();
            lock (sync)
            {
                cancelled = true;
                if (child == null) return;
                try { child.StandardInput.WriteLine("cancel"); child.StandardInput.Flush(); }
                catch (IOException) { }
                catch (InvalidOperationException) { }
            }
        }
        public void Dispose() { Cancel(); }

        private static SourceStatus ProgressStatus(WorkerEvent message, string version)
        {
            string detail;
            if (message.stage == "snapshot") detail = "正在读取消息分库 " + message.current + " / " + message.total + "。原始消息只读，完成后会清理临时副本。";
            else if (message.stage == "reading" || message.stage == "scan") detail = "正在核对群消息中的提及标识，汇总历史记录。";
            else detail = "正在验证当前账号与本机消息来源，首次读取可能需要几分钟。可以取消读取。";
            return new SourceStatus { State = "reading", Headline = "正在读取历史 @我", Detail = detail,
                ClientVersion = version, IsRefreshing = true };
        }

        private static HistoryResult ConvertResult(WorkerData data)
        {
            if (String.IsNullOrEmpty(data.accountId) || data.counts == null || data.records == null) throw new ReaderException("INVALID_RESULT");
            if (data.filesTotal <= 0 || data.filesRead <= 0 || data.filesRead > data.filesTotal)
                throw new ReaderException("SOURCE_SCOPE_UNKNOWN");
            List<WorkerFailure> failures = data.failures ?? new List<WorkerFailure>();
            if (failures.Any(item => item != null && item.code == "CANCELLED")) throw new ReaderException("CANCELLED");
            List<HistoryRecord> records = data.records.Select(record => new HistoryRecord {
                Id = record.id, GroupId = record.groupId, GroupName = record.groupName, SenderId = record.senderId,
                SenderName = record.senderName, Timestamp = record.timestamp, Body = record.body, MentionType = record.mentionType,
                IdentityType = record.identityType, IdentityScope = record.identityScope, IdentityFingerprint = record.identityFingerprint,
                ReplyTime = record.replyTime, ReplyEvidence = record.replyEvidence
            }).ToList();
            string span = "消息时间范围未知";
            if (data.spanMin.HasValue && data.spanMax.HasValue)
                span = DateTimeOffset.FromUnixTimeSeconds(data.spanMin.Value).LocalDateTime.ToString("yyyy-MM-dd") + " 至 " +
                    DateTimeOffset.FromUnixTimeSeconds(data.spanMax.Value).LocalDateTime.ToString("yyyy-MM-dd");
            bool limit = failures.Any(item => item != null && IsReadLimit(item.code));
            bool auxiliary = failures.Any(IsAuxiliaryFailure);
            bool messageFailure = failures.Any(item => !IsAuxiliaryFailure(item) && (item == null || !IsReadLimit(item.code)));
            int failedShards = failures.Where(item => item != null && !IsAuxiliaryFailure(item) && !IsReadLimit(item.code)
                && !String.IsNullOrEmpty(item.shard) && System.Text.RegularExpressions.Regex.IsMatch(item.shard, @"^message_[0-9]+\.db$"))
                .Select(item => item.shard).Distinct(StringComparer.Ordinal).Count();
            if (messageFailure && failedShards >= data.filesTotal && data.counts.scanned == 0 && records.Count == 0)
                throw new ReaderException("READ_FAILED");
            bool scopeComplete = data.filesRead == data.filesTotal;
            bool complete = data.complete && scopeComplete && failures.Count == 0;
            string state = limit ? "limit" : messageFailure || !scopeComplete || (!data.complete && !auxiliary) ? "partial" :
                auxiliary ? "auxiliary" : "ready";
            string explanation = state == "limit" ? "已达到本次读取上限，当前仅展示已读取部分的结果。" :
                state == "partial" ? "部分消息未能完成读取，仅展示成功读取范围中的结果。" :
                state == "auxiliary" ? "消息读取完成，联系人名称等部分辅助信息获取失败。" : "";
            HistoryResult result = new HistoryResult {
                Records = records, AccountId = data.accountId, AccountName = data.accountName, Complete = complete, SourcePid = data.sourcePid,
                ReadState = state, FilesRead = data.filesRead, FilesTotal = data.filesTotal,
                DirectCount = data.counts.direct, AllCount = data.counts.all, UnknownCount = data.counts.unknown,
                ScannedCount = data.counts.scanned, LastSuccess = data.readAt,
                ReplyCoverage = data.replyCoverage == null ? "回复证据覆盖未确认。" :
                    (data.replyCoverage.complete ? "已核对可读分库中的本人发言。" : "部分发言来源未确认，未见群内回复不等于没有回复。") +
                    " 来源 " + data.replyCoverage.shardsRead + "/" + data.replyCoverage.shardsTotal + " 个分库。" +
                    (data.replyCoverage.unverifiedSelf > 0 ? " 有 " + data.replyCoverage.unverifiedSelf + " 条本人消息的发送状态或类型未确认。" : ""),
                Coverage = "本机 " + data.filesRead + "/" + data.filesTotal + " 个分库 · 扫描 " + data.counts.groupsScanned + " 个群\n" + span + "（不保证连续）",
                Summary = "已确认直接 @我 " + data.counts.direct.ToString("N0") + " 条，@所有人 " + data.counts.all.ToString("N0") +
                    " 条；扫描 " + data.counts.scanned.ToString("N0") + " 条群消息。\r\n" + explanation +
                    "仅显示已确认的 @消息；" +
                    (data.counts.unknown > 0 ? "部分消息缺少可识别的 @标识，无法判断是否提及你。" : "无法确认的记录不进入列表。") +
                    "\r\n仅覆盖当前电脑保存且可读取的历史。"
            };
            StringBuilder details = new StringBuilder();
            details.AppendLine("结果账号：" + data.accountId);
            details.AppendLine("结果时间（本机）：" + (String.IsNullOrEmpty(data.readAt) ? "未知" : data.readAt));
            details.AppendLine("已取得可读取副本：" + data.filesRead + " / " + data.filesTotal + " 个消息分库（单库扫描异常见下方）");
            details.AppendLine("扫描群消息：" + data.counts.scanned.ToString("N0") + " 条");
            details.AppendLine("已确认直接 @我：" + data.counts.direct.ToString("N0") + " 条；@所有人：" + data.counts.all.ToString("N0") + " 条");
            details.AppendLine("直接 @我与@所有人可能在同一条消息中重叠，不将两项相加作为互异消息总数。");
            details.AppendLine("无法判断提及对象：" + data.counts.unknown.ToString("N0") + " 条");
            if (data.counts.unknown > 0)
                details.AppendLine("这部分可能包含普通群消息，不代表遗漏了同等数量的 @消息；仅凭此数量无法判断实际漏掉多少条。");
            details.AppendLine("消息时间范围：" + span + "（不保证连续）");
            if (!String.IsNullOrEmpty(explanation)) details.AppendLine(explanation);
            foreach (WorkerFailure failure in failures) details.AppendLine("读取异常：" + FailureText(failure));
            if (!scopeComplete) details.AppendLine("本次有目标消息分库未取得可读取副本。");
            if (!data.complete && failures.Count == 0) details.AppendLine("读取组件未确认本次目标范围全部完成，具体缺口未知。");
            if (failures.Count == 0 && scopeComplete && data.complete) details.AppendLine("本次目标消息库读取完成，未报告读取异常。");
            if (!String.IsNullOrEmpty(data.sourceVersion) && !IsVerifiedVersion(data.sourceVersion))
                details.AppendLine("微信版本提示：当前微信 " + data.sourceVersion + " 尚未专门验证，本次已按 4.x 兼容模式尝试读取并通过底层认证与结构校验。");
            details.AppendLine(result.ReplyCoverage);
            details.Append("仅覆盖当前电脑保存且可读取的历史，不代表手机、其他电脑或已删除的历史。");
            result.ReadDetails = details.ToString();
            return result;
        }

        private static bool IsReadLimit(string code)
        {
            return code == "RESULT_LIMIT_REACHED" || code == "BODY_LIMIT_REACHED" || code == "SCAN_LIMIT_REACHED"
                || code == "MEMORY_LIMIT_REACHED" || code == "MESSAGE_LIMIT_REACHED";
        }

        private static bool IsAuxiliaryFailure(WorkerFailure failure)
        {
            return failure != null && (failure.code == "CONTACT_READ_FAILED" || failure.shard == "contact" || failure.shard == "contact.db")
                && !IsReadLimit(failure.code) && failure.code != "CANCELLED";
        }

        private static string FailureText(WorkerFailure failure)
        {
            if (failure == null) return "读取组件报告了无法识别的异常。";
            string scope = IsAuxiliaryFailure(failure) ? "联系人辅助信息" : "消息来源";
            if (!String.IsNullOrEmpty(failure.shard) && System.Text.RegularExpressions.Regex.IsMatch(failure.shard, @"^message_[0-9]+\.db$"))
                scope += " " + failure.shard;
            switch (failure.code)
            {
                case "RESULT_LIMIT_REACHED": return scope + "：已达到本次结果数量上限。";
                case "BODY_LIMIT_REACHED": return scope + "：已达到本次正文内存上限。";
                case "SCAN_LIMIT_REACHED": case "MESSAGE_LIMIT_REACHED": return scope + "：已达到本次扫描上限。";
                case "MEMORY_LIMIT_REACHED": return scope + "：已达到本次内存上限。";
                case "CONTACT_READ_FAILED": return "联系人名称读取失败，部分名称可能暂时不可用。";
                default: return scope + "读取未完成（" + SafeCode(failure.code) + "）。";
            }
        }

        public static string ErrorText(string code)
        {
            switch (code)
            {
                case "WECHAT_NOT_RUNNING": return "请先启动并登录电脑微信，再点击读取历史。";
                case "UNSUPPORTED_VERSION": return "当前仅支持 Windows 个人微信 4.x 及以上版本（已验证 " + SupportedVersionsText + "）；检测到不兼容的版本，已停止读取。";
                case "PROCESS_UNAVAILABLE": return "无法只读访问当前微信进程。请确认微信已正常登录，再重新读取。";
                case "DATA_ROOT_NOT_FOUND": return "未找到本机微信数据目录。可在本工具设置目录的 data-root.txt 中填写 xwechat_files 文件夹的完整路径。";
                case "HELPER_MISSING": return "缺少 reader 文件夹。请完整解压新版程序包，不要只复制主 EXE。";
                case "ACCOUNT_CHANGED": return "账号状态发生变化，已清空旧账号结果。请登录完成后重新读取。";
                case "ACCOUNT_UNKNOWN": return "无法确认当前账号，已停止显示历史结果。请登录完成后重新读取。";
                case "NO_LOCAL_ACCOUNTS": return "未找到本机账号的消息目录。请先登录微信，或检查 data-root.txt 中的数据目录。";
                case "ACCOUNT_SOURCE_AMBIGUOUS": return "所选账号对应的数据目录不唯一，已停止读取以避免混入其他账号。";
                case "CANCELLED": return "本次读取已取消。再次读取会重新扫描并按消息标识去重。";
                case "SOURCE_SCOPE_UNKNOWN": return "无法确认本次目标消息库范围，或没有取得可读取的消息库，未发布本次结果。";
                case "KEY_NOT_AVAILABLE": return "此次未能验证本机消息来源。请确认微信已登录，稍后重试；不会修改或重启微信。";
                default: return "本次历史读取未成功。请确认微信仍在运行，稍后重新读取。（" + SafeCode(code) + "）";
            }
        }
        private static string SafeCode(string code)
        {
            return !String.IsNullOrEmpty(code) && code.Length <= 50 && code.All(c => c == '_' || (c >= 'A' && c <= 'Z')) ? code : "READ_FAILED";
        }

        private sealed class WorkerEvent
        {
            public string type { get; set; }
            public string code { get; set; }
            public string stage { get; set; }
            public int current { get; set; }
            public int total { get; set; }
            public WorkerData data { get; set; }
            public List<WorkerAccount> accounts { get; set; }
            public string defaultAccountId { get; set; }
        }
        private sealed class WorkerAccount
        {
            public string id { get; set; }
            public string label { get; set; }
            public string folder { get; set; }
        }
        private sealed class WorkerData
        {
            public string accountId { get; set; }
            public string accountName { get; set; }
            public List<WorkerRecord> records { get; set; }
            public List<object> groups { get; set; }
            public List<WorkerFailure> failures { get; set; }
            public WorkerCounts counts { get; set; }
            public WorkerReplyCoverage replyCoverage { get; set; }
            public long? spanMin { get; set; }
            public long? spanMax { get; set; }
            public bool complete { get; set; }
            public int sourcePid { get; set; }
            public int filesRead { get; set; }
            public int filesTotal { get; set; }
            public string readAt { get; set; }
            public string sourceVersion { get; set; }
        }
        private sealed class WorkerCounts
        {
            public int direct { get; set; }
            public int all { get; set; }
            public int scanned { get; set; }
            public int unknown { get; set; }
            public int groupsScanned { get; set; }
        }
        private sealed class WorkerFailure
        {
            public string code { get; set; }
            public string shard { get; set; }
        }
        private sealed class WorkerReplyCoverage
        {
            public int shardsRead { get; set; }
            public int shardsTotal { get; set; }
            public int unknownSender { get; set; }
            public int unverifiedSelf { get; set; }
            public int conflicts { get; set; }
            public bool limitReached { get; set; }
            public bool complete { get; set; }
        }
        private sealed class WorkerRecord
        {
            public string id { get; set; }
            public string groupId { get; set; }
            public string groupName { get; set; }
            public string senderId { get; set; }
            public string senderName { get; set; }
            public string body { get; set; }
            public string mentionType { get; set; }
            public long timestamp { get; set; }
            public string identityType { get; set; }
            public string identityScope { get; set; }
            public string identityFingerprint { get; set; }
            public long? replyTime { get; set; }
            public string replyEvidence { get; set; }
        }
    }
}
