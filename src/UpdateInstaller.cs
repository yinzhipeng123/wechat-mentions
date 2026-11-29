using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class UpdateInstallPlan
    {
        public int Schema { get; set; }
        public string SessionDirectory { get; set; }
        public string TargetDirectory { get; set; }
        public string PayloadDirectory { get; set; }
        public string CurrentVersion { get; set; }
        public string TargetVersion { get; set; }
        public string PackageSha256 { get; set; }
        public int ParentPid { get; set; }
        public long ParentStartUtcTicks { get; set; }
        public string ParentExecutable { get; set; }
        public string HelperSha256 { get; set; }
        public string HelperConfigSha256 { get; set; }
        public List<string> ProtectedPaths { get; set; }
    }

    internal sealed class UpdatePendingReference
    {
        public int Schema { get; set; }
        public string SessionDirectory { get; set; }
        public string TargetDirectory { get; set; }
    }

    internal sealed class UpdateRecoveryRequest
    {
        public int ParentPid { get; set; }
        public long ParentStartUtcTicks { get; set; }
        public string ParentExecutable { get; set; }
    }

    internal sealed class UpdateInstallStatus
    {
        public string Code { get; set; }
        public string Message { get; set; }
    }

    // Injectable only in-process. No command-line or serialized switch can relax
    // the production paths, locks, or restart behavior.
    internal sealed class UpdateInstallEnvironment
    {
        internal string UpdatesDirectory;
        internal string DataDirectory;
        internal string UpdaterMutex;
        internal string EntryMutex;
        internal Action<string> Restart;
        internal Action<string> Notify;
    }

    // The helper runs a copy of the CURRENT, verified updater outside the install
    // directory. No downloaded executable runs until all installation checks pass.
    internal static class UpdateInstaller
    {
        internal const string HelperName = "WechatMentions.Updater.exe";
        internal const string MainName = "WechatMentions.exe";
        internal static string UpdatesRoot { get { return Path.Combine(AppSettings.DirectoryPath, "updates"); } }
        private static string Scope { get { return WindowsIdentity.GetCurrent().User.Value; } }
        private static string UpdaterMutexName { get { return @"Local\WechatMentions.Updater." + Scope; } }
        private static string EntryMutexName { get { return @"Local\WechatMentions.Entry." + Scope; } }
        private static UpdateInstallEnvironment ProductionEnvironment()
        {
            return new UpdateInstallEnvironment { UpdatesDirectory = UpdatesRoot, DataDirectory = AppSettings.DirectoryPath,
                UpdaterMutex = UpdaterMutexName, EntryMutex = EntryMutexName, Restart = Restart,
                Notify = message => MessageBox.Show(message, "微信消息助手更新", MessageBoxButtons.OK, MessageBoxIcon.Warning) };
        }

        internal static async Task StartAsync(PreparedUpdate update, string targetDirectory,
            IEnumerable<string> protectedPaths, CancellationToken token)
        {
            if (update == null || update.Version == null) throw Failure("install-input", "更新包信息不完整，请重新下载。");
            string target = CanonicalDirectory(targetDirectory);
            string ownExecutable = Process.GetCurrentProcess().MainModule.FileName;
            if (!SamePath(ownExecutable, Path.Combine(target, MainName)))
                throw Failure("install-target", "只能更新当前正在运行的便携程序目录。");
            string payload = CanonicalDirectory(update.DirectoryPath);
            if (!Within(payload, CanonicalDirectory(update.SessionDirectory)) ||
                Within(payload, target) || Within(target, payload))
                throw Failure("install-payload", "更新暂存目录与程序目录不能重叠。");
            string root = CanonicalDirectory(UpdatesRoot);
            if (Within(target, AppSettings.DirectoryPath) || Within(root, target))
                throw Failure("install-data-root", "程序目录与本机设置目录重叠，无法安全更新。");
            UpdatePackage.RequireNoReparseAncestors(root);
            Directory.CreateDirectory(root);
            if (File.Exists(PendingPath(target))) throw Failure("install-pending", "存在尚未完成的更新，请退出并重新启动程序以恢复。");
            token.ThrowIfCancellationRequested();

            // Hashing and full preflight do not occupy the UI thread.
            Dictionary<string, string> oldFiles = null;
            await Task.Run(() => {
                token.ThrowIfCancellationRequested();
                oldFiles = ReadInstalledFiles(target, token);
                Dictionary<string, string> newFiles = UpdatePackage.ValidateDirectory(payload, update.Version, token);
                Version oldVersion = InstalledVersion(target);
                RequireNewer(oldVersion, update.Version);
                List<string> roots = NormalizeProtected(protectedPaths);
                UpdateFileTransaction.ValidateTargets(target, payload, oldFiles, newFiles, roots, token);
                token.ThrowIfCancellationRequested();
            }, token);
            string helperHash, helperConfigHash;
            if (!oldFiles.TryGetValue(HelperName, out helperHash) || !oldFiles.TryGetValue(HelperName + ".config", out helperConfigHash))
                throw Failure("install-helper", "当前便携包缺少可校验的更新组件，请手动安装完整便携包。");
            string session = Path.Combine(root, "install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(session);
            UpdateInstallPlan plan;
            using (Process current = Process.GetCurrentProcess())
            {
                plan = new UpdateInstallPlan {
                    Schema = 1, SessionDirectory = session, TargetDirectory = target, PayloadDirectory = payload,
                    CurrentVersion = InstalledVersion(target).ToString(), TargetVersion = update.Version.ToString(),
                    PackageSha256 = update.PackageSha256, ParentPid = current.Id,
                    ParentStartUtcTicks = current.StartTime.ToUniversalTime().Ticks, ParentExecutable = ownExecutable,
                    HelperSha256 = helperHash, HelperConfigSha256 = helperConfigHash,
                    ProtectedPaths = NormalizeProtected(protectedPaths)
                };
            }
            CopyVerified(Path.Combine(target, HelperName), Path.Combine(session, HelperName), helperHash);
            CopyVerified(Path.Combine(target, HelperName + ".config"), Path.Combine(session, HelperName + ".config"), helperConfigHash);
            WriteJson(Path.Combine(session, "plan.json"), plan);
            token.ThrowIfCancellationRequested();
            using (Process helper = Launch(Path.Combine(session, HelperName), "--install " + Quote(Path.Combine(session, "plan.json"))))
                await AwaitReadyAsync(helper, session, token, 180000);
        }

        // Cancellation wins until the commit is durably written. After commit,
        // the caller must complete its orderly shutdown and ignore later cancel.
        internal static async Task AwaitReadyAsync(Process helper, string session, CancellationToken token, int timeoutMilliseconds)
        {
            object gate = new object();
            bool cancelled = false, committed = false;
            using (token.Register(() => { lock (gate) { if (!committed) cancelled = true; } }))
            {
                Stopwatch deadline = Stopwatch.StartNew();
                Exception failure = null;
                try
                {
                    while (true)
                    {
                        lock (gate) { if (cancelled || token.IsCancellationRequested) throw new OperationCanceledException(token); }
                        string errorPath = Path.Combine(session, "error.json");
                        if (File.Exists(errorPath))
                        {
                            UpdateInstallStatus error = ReadJson<UpdateInstallStatus>(errorPath, 16384);
                            throw Failure(error.Code ?? "install-helper", error.Message ?? "更新组件未能准备完成。");
                        }
                        if (helper == null || helper.HasExited) throw Failure("install-helper-exit", "更新组件提前退出，当前程序没有被替换。");
                        if (File.Exists(Path.Combine(session, "ready")))
                        {
                            lock (gate)
                            {
                                if (cancelled || token.IsCancellationRequested) throw new OperationCanceledException(token);
                                WriteText(Path.Combine(session, "commit"), "commit");
                                committed = true;
                            }
                            return;
                        }
                        if (deadline.ElapsedMilliseconds > timeoutMilliseconds)
                            throw Failure("install-ready-timeout", "更新组件准备超时，当前程序没有被替换。");
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                }
                catch (Exception error)
                {
                    failure = error;
                }
                // No commit exists on this branch. The helper also requires
                // the exact parent process to exit, so a cancelled attempt
                // cannot unexpectedly install later. C# 5 requires the awaits
                // outside the catch block.
                if (!committed)
                {
                    TryWriteCancel(session);
                    // Reap the helper before cleanup permits a new attempt.
                    if (helper != null) while (!helper.HasExited) await Task.Delay(100).ConfigureAwait(false);
                }
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        internal static bool TryRecoverPendingInstall(string targetDirectory)
        { return TryRecoverPendingInstall(targetDirectory, ProductionEnvironment()); }

        internal static bool TryRecoverPendingInstall(string targetDirectory, UpdateInstallEnvironment environment)
        {
            string marker = null;
            try
            {
                string target = CanonicalDirectory(targetDirectory);
                marker = PendingPath(target, environment);
                if (!File.Exists(marker)) return false;
                UpdatePackage.RequireNoReparseAncestors(marker);
                UpdatePendingReference pending = ReadJson<UpdatePendingReference>(marker, 32768);
                if (pending == null || pending.Schema != 1 || !SamePath(pending.TargetDirectory, target))
                    throw Failure("recovery-reference", "更新恢复记录不完整。");
                UpdateInstallPlan plan = LoadPlan(Path.Combine(pending.SessionDirectory, "plan.json"), environment);
                if (!SamePath(plan.TargetDirectory, target)) throw Failure("recovery-target", "更新恢复目录不一致。");
                UpdateFileTransaction transaction = UpdateFileTransaction.Load(plan.SessionDirectory, target, plan.ProtectedPaths);
                if (transaction.IsFinished) { File.Delete(marker); return false; }
                using (Mutex updater = new Mutex(false, environment.UpdaterMutex))
                {
                    if (!Acquire(updater, 0))
                    {
                        environment.Notify("程序正在更新或恢复，请稍候再打开。");
                        return true;
                    }
                    updater.ReleaseMutex();
                }
                VerifyHelper(plan);
                string requestPath = Path.Combine(plan.SessionDirectory, "recovery-" + Guid.NewGuid().ToString("N") + ".json");
                using (Process current = Process.GetCurrentProcess())
                    WriteJson(requestPath, new UpdateRecoveryRequest { ParentPid = current.Id,
                        ParentStartUtcTicks = current.StartTime.ToUniversalTime().Ticks, ParentExecutable = current.MainModule.FileName });
                using (Process recovery = Launch(Path.Combine(plan.SessionDirectory, HelperName), "--recover " + Quote(Path.Combine(plan.SessionDirectory, "plan.json")) + " " + Quote(requestPath)))
                {
                    Stopwatch wait = Stopwatch.StartNew();
                    while (!File.Exists(requestPath + ".ready"))
                    {
                        if (recovery.HasExited || wait.ElapsedMilliseconds > 30000)
                            throw Failure("recovery-start", "恢复组件未能准备完成，原程序未继续启动。");
                        Thread.Sleep(50);
                    }
                }
                return true;
            }
            catch (Exception error)
            {
                if (IsFatal(error)) throw;
                environment.Notify("上次更新尚未安全恢复，程序已停止启动。请保留更新恢复材料后重试，或手动重新解压完整便携包。\r\n" +
                    "恢复记录：" + (marker ?? environment.UpdatesDirectory) + "\r\n" + SafeMessage(error));
                return true;
            }
        }

        internal static int RunHelper(string[] args)
        { return RunHelper(args, ProductionEnvironment()); }

        internal static int RunHelper(string[] args, UpdateInstallEnvironment environment)
        {
            UpdateInstallPlan plan = null;
            bool ownsUpdate = false, ownsEntry = false, parentExited = false;
            bool mutationStarted = false, safeToRestart = true;
            UpdateFileTransaction transaction = null;
            using (Mutex updater = new Mutex(false, environment.UpdaterMutex))
            using (Mutex entry = new Mutex(false, environment.EntryMutex))
            {
                try
                {
                    bool recovering = args.Length == 3 && args[0] == "--recover";
                    if (!(args.Length == 2 && args[0] == "--install") && !recovering)
                        throw Failure("helper-arguments", "请从应用内的检查更新入口启动更新组件。");
                    plan = LoadPlan(args[1], environment);
                    if (!SamePath(Assembly.GetExecutingAssembly().Location, Path.Combine(plan.SessionDirectory, HelperName)))
                        throw Failure("helper-location", "更新组件必须在独立的暂存目录中运行。");
                    VerifyHelper(plan);
                    if (!Acquire(updater, 0)) throw Failure("install-busy", "另一个更新或恢复任务正在运行。");
                    ownsUpdate = true;
                    UpdateRecoveryRequest parent = new UpdateRecoveryRequest { ParentPid = plan.ParentPid,
                        ParentStartUtcTicks = plan.ParentStartUtcTicks, ParentExecutable = plan.ParentExecutable };
                    if (recovering)
                    {
                        string request = Path.GetFullPath(args[2]);
                        if (!SamePath(Path.GetDirectoryName(request), plan.SessionDirectory) || !Path.GetFileName(request).StartsWith("recovery-", StringComparison.Ordinal))
                            throw Failure("recovery-request", "更新恢复请求无效。");
                        parent = ReadJson<UpdateRecoveryRequest>(request, 16384);
                    }
                    if (parent == null || !SamePath(parent.ParentExecutable, Path.Combine(plan.TargetDirectory, MainName)))
                        throw Failure("install-parent", "启动更新的程序路径不匹配。");
                    using (Process original = BindParent(parent.ParentPid, parent.ParentStartUtcTicks, parent.ParentExecutable))
                    {
                        if (recovering) WriteText(Path.GetFullPath(args[2]) + ".ready", "ready");
                        if (!recovering)
                        {
                            if (File.Exists(PendingPath(plan.TargetDirectory, environment))) throw Failure("install-pending", "存在尚未完成的更新，请先恢复。");
                            using (CancellationTokenSource validation = new CancellationTokenSource())
                            using (System.Threading.Timer cancellationWatcher = new System.Threading.Timer(state => {
                                try { if (Cancelled(plan)) validation.Cancel(); } catch (ObjectDisposedException) { }
                            }, null, 0, 100))
                                ValidateInstall(plan, validation.Token);
                            if (Cancelled(plan)) return 2;
                            WriteText(Path.Combine(plan.SessionDirectory, "ready"), "ready");
                            WaitForCommit(plan, original, 180000);
                        }
                        // Committing starts orderly shutdown, whose cooperative
                        // child cleanup can legitimately take several minutes.
                        // Keep this exact process handle until exit, never kill.
                        WaitForParent(original, plan, !recovering, -1);
                        parentExited = true;
                    }
                    if (!Acquire(entry, 30000)) throw Failure("install-app-busy", "本工具尚未完全退出，未替换程序文件。");
                    ownsEntry = true;
                    if (recovering)
                    {
                        transaction = UpdateFileTransaction.Load(plan.SessionDirectory, plan.TargetDirectory, plan.ProtectedPaths);
                        mutationStarted = true;
                        transaction.Rollback();
                        DeletePending(plan, environment);
                    }
                    else
                    {
                        if (Cancelled(plan)) throw new OperationCanceledException();
                        Dictionary<string, string> oldFiles = ReadInstalledFiles(plan.TargetDirectory);
                        Dictionary<string, string> newFiles = UpdatePackage.ValidateDirectory(plan.PayloadDirectory, Version.Parse(plan.TargetVersion));
                        RequireNewer(InstalledVersion(plan.TargetDirectory), Version.Parse(plan.TargetVersion));
                        if (InstalledVersion(plan.TargetDirectory) != Version.Parse(plan.CurrentVersion))
                            throw Failure("install-version-changed", "当前程序版本已变化，请重新检查更新。");
                        transaction = UpdateFileTransaction.Prepare(plan.TargetDirectory, plan.PayloadDirectory,
                            plan.SessionDirectory, oldFiles, newFiles, plan.ProtectedPaths);
                        WriteJson(PendingPath(plan.TargetDirectory, environment), new UpdatePendingReference { Schema = 1,
                            SessionDirectory = plan.SessionDirectory, TargetDirectory = plan.TargetDirectory });
                        if (Cancelled(plan)) throw new OperationCanceledException();
                        mutationStarted = true;
                        transaction.Apply(null);
                        DeletePending(plan, environment);
                    }
                    entry.ReleaseMutex(); ownsEntry = false;
                    try { environment.Restart(plan.TargetDirectory); }
                    catch (Exception startError)
                    {
                        if (IsFatal(startError)) throw;
                        if (recovering) throw Failure("restart-failed", "旧版程序文件已恢复，但自动启动失败，请手动打开程序。");
                        if (!Acquire(entry, 3000)) { safeToRestart = false; throw Failure("restart-busy", "更新文件已安装，但无法重新启动；请手动打开程序。"); }
                        ownsEntry = true;
                        WriteJson(PendingPath(plan.TargetDirectory, environment), new UpdatePendingReference { Schema = 1,
                            SessionDirectory = plan.SessionDirectory, TargetDirectory = plan.TargetDirectory });
                        transaction.Rollback();
                        DeletePending(plan, environment);
                        entry.ReleaseMutex(); ownsEntry = false;
                        environment.Restart(plan.TargetDirectory);
                        environment.Notify("新版程序未能启动，已恢复并打开原版程序。");
                        return 1;
                    }
                    return 0;
                }
                catch (Exception error)
                {
                    if (IsFatal(error)) throw;
                    if (transaction != null && ownsEntry)
                    {
                        try { transaction.Rollback(); DeletePending(plan, environment); }
                        catch (Exception recoveryError)
                        {
                            if (IsFatal(recoveryError)) throw;
                            safeToRestart = false;
                            error = Failure("recovery-required", "程序文件未能全部恢复。请保留恢复材料并重试；不要删除更新目录。\r\n" +
                                plan.SessionDirectory + "\r\n" + SafeMessage(recoveryError));
                        }
                    }
                    else if (mutationStarted && transaction != null && !transaction.IsFinished) safeToRestart = false;
                    if (ownsEntry) { entry.ReleaseMutex(); ownsEntry = false; }
                    if (plan != null)
                    {
                        try { WriteJson(Path.Combine(plan.SessionDirectory, "error.json"), new UpdateInstallStatus {
                            Code = (error as UpdateException) == null ? "install-failed" : ((UpdateException)error).Code,
                            Message = SafeMessage(error) }); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    if (parentExited && plan != null)
                    {
                        if (safeToRestart) { try { environment.Restart(plan.TargetDirectory); } catch (Exception restartError) { if (IsFatal(restartError)) throw; } }
                        environment.Notify(SafeMessage(error) + (safeToRestart ? "\r\n原程序文件保留或已恢复。" : ""));
                    }
                    else if (plan == null) environment.Notify(SafeMessage(error));
                    return error is OperationCanceledException ? 2 : 1;
                }
                finally
                {
                    if (ownsEntry) entry.ReleaseMutex();
                    if (ownsUpdate) updater.ReleaseMutex();
                }
            }
        }

        private static void ValidateInstall(UpdateInstallPlan plan, CancellationToken token)
        {
            Dictionary<string, string> oldFiles = ReadInstalledFiles(plan.TargetDirectory, token);
            Dictionary<string, string> newFiles = UpdatePackage.ValidateDirectory(plan.PayloadDirectory, Version.Parse(plan.TargetVersion), token);
            Version current = InstalledVersion(plan.TargetDirectory);
            if (current != Version.Parse(plan.CurrentVersion)) throw Failure("install-version-changed", "当前程序版本已变化，请重新检查更新。");
            RequireNewer(current, Version.Parse(plan.TargetVersion));
            UpdateFileTransaction.ValidateTargets(plan.TargetDirectory, plan.PayloadDirectory, oldFiles, newFiles, plan.ProtectedPaths, token);
        }

        internal static Process BindParent(int pid, long startTicks, string executable)
        {
            Process process = null;
            try
            {
                if (pid <= 0 || pid == Process.GetCurrentProcess().Id) throw new InvalidOperationException();
                process = Process.GetProcessById(pid);
                // Open and retain the process handle before checking identity. A
                // reused PID cannot make the later wait refer to a new process.
                IntPtr handle = process.Handle;
                if (handle == IntPtr.Zero || process.HasExited || process.StartTime.ToUniversalTime().Ticks != startTicks ||
                    !SamePath(process.MainModule.FileName, executable)) throw new InvalidOperationException();
                return process;
            }
            catch (Exception error)
            {
                if (process != null) process.Dispose();
                if (IsFatal(error)) throw;
                throw Failure("install-parent", "启动更新的程序已退出或身份不匹配，已停止更新。");
            }
        }

        private static void WaitForCommit(UpdateInstallPlan plan, Process parent, int timeout)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(plan.SessionDirectory, "commit")))
            {
                if (Cancelled(plan)) throw new OperationCanceledException();
                if (parent.HasExited && !File.Exists(Path.Combine(plan.SessionDirectory, "commit")))
                    throw Failure("install-uncommitted", "主程序未提交安装请求，已停止更新。");
                if (elapsed.ElapsedMilliseconds > timeout) throw Failure("install-commit-timeout", "等待安装确认超时。");
                Thread.Sleep(100);
            }
            if (Cancelled(plan)) throw new OperationCanceledException();
        }

        internal static void WaitForParent(Process parent, UpdateInstallPlan plan, bool observeCancellation, int timeout)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (!parent.WaitForExit(100))
            {
                if (observeCancellation && Cancelled(plan)) throw new OperationCanceledException();
                if (timeout >= 0 && elapsed.ElapsedMilliseconds > timeout) throw Failure("install-exit-timeout", "等待本工具完成退出超时，未替换程序文件。请稍后重试。");
            }
            if (observeCancellation && Cancelled(plan)) throw new OperationCanceledException();
        }

        private static bool Cancelled(UpdateInstallPlan plan) { return File.Exists(Path.Combine(plan.SessionDirectory, "cancel")); }
        private static void TryWriteCancel(string session) { try { WriteText(Path.Combine(session, "cancel"), "cancel"); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        private static void DeletePending(UpdateInstallPlan plan, UpdateInstallEnvironment environment) { File.Delete(PendingPath(plan.TargetDirectory, environment)); }
        private static void Restart(string target) { using (Process process = Launch(Path.Combine(target, MainName), "")) { } }
        private static Process Launch(string executable, string arguments)
        {
            Process process = Process.Start(new ProcessStartInfo { FileName = executable, Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(executable), UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden });
            if (process == null) throw Failure("install-launch", "无法启动更新组件或程序，请检查文件权限。");
            return process;
        }

        private static UpdateInstallPlan LoadPlan(string path, UpdateInstallEnvironment environment)
        {
            string full = Path.GetFullPath(path);
            UpdatePackage.RequireNoReparseAncestors(full);
            UpdateInstallPlan plan = ReadJson<UpdateInstallPlan>(full, 65536);
            if (plan == null || plan.Schema != 1 || plan.ProtectedPaths == null || plan.ProtectedPaths.Count > 16)
                throw Failure("install-plan", "更新计划不完整。");
            string session = CanonicalDirectory(plan.SessionDirectory);
            string name = Path.GetFileName(session);
            Guid sessionId;
            if (!SamePath(Path.GetDirectoryName(session), environment.UpdatesDirectory) || !name.StartsWith("install-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(name.Substring(8), "N", out sessionId) || !SamePath(full, Path.Combine(session, "plan.json")))
                throw Failure("install-session", "更新暂存目录无效。");
            plan.TargetDirectory = CanonicalDirectory(plan.TargetDirectory);
            plan.PayloadDirectory = CanonicalDirectory(plan.PayloadDirectory);
            if (Within(session, plan.TargetDirectory) || Within(plan.TargetDirectory, session) ||
                Within(plan.TargetDirectory, environment.DataDirectory) || Within(environment.DataDirectory, plan.TargetDirectory) ||
                Within(plan.PayloadDirectory, plan.TargetDirectory) || Within(plan.TargetDirectory, plan.PayloadDirectory))
                throw Failure("install-directory-overlap", "更新目录、程序目录或数据目录重叠。");
            Version current, target;
            if (!Version.TryParse(plan.CurrentVersion, out current) || !Version.TryParse(plan.TargetVersion, out target) ||
                !ValidHash(plan.HelperSha256) || !ValidHash(plan.HelperConfigSha256) || !ValidHash(plan.PackageSha256))
                throw Failure("install-plan", "更新版本或校验信息不完整。");
            RequireNewer(current, target);
            plan.ProtectedPaths = NormalizeProtected(plan.ProtectedPaths, environment.DataDirectory);
            return plan;
        }

        private static void VerifyHelper(UpdateInstallPlan plan)
        {
            foreach (string name in new[] { HelperName, HelperName + ".config" })
            {
                string path = Path.Combine(plan.SessionDirectory, name);
                UpdatePackage.RequireNoReparseAncestors(path);
                string expected = name == HelperName ? plan.HelperSha256 : plan.HelperConfigSha256;
                if (!File.Exists(path) || !HashEqual(UpdatePackage.Sha256(path), expected))
                    throw Failure("install-helper-changed", "暂存更新组件的校验失败，请重新下载更新。");
            }
        }

        internal static Dictionary<string, string> ReadInstalledFiles(string target)
        { return ReadInstalledFiles(target, CancellationToken.None); }
        internal static Dictionary<string, string> ReadInstalledFiles(string target, CancellationToken token)
        {
            Dictionary<string, string> files = UpdatePackage.ReadManifest(target);
            if (!files.ContainsKey(MainName) || !files.ContainsKey(HelperName) || !files.ContainsKey(HelperName + ".config"))
                throw Failure("install-manifest", "当前便携包的文件清单不完整，请手动安装完整版本。");
            foreach (KeyValuePair<string, string> file in files)
            {
                token.ThrowIfCancellationRequested();
                string path = ManagedPath(target, file.Key);
                UpdatePackage.RequireNoReparseAncestors(path);
                if (!File.Exists(path) || !HashEqual(UpdatePackage.Sha256(path, token), file.Value))
                    throw Failure("install-modified-file", "当前程序文件缺失或已被修改，未覆盖任何文件。请重新解压完整便携包。");
            }
            files.Add("SHA256.txt", UpdatePackage.Sha256(Path.Combine(target, "SHA256.txt"), token));
            return files;
        }

        private static Version InstalledVersion(string target) { return AssemblyName.GetAssemblyName(Path.Combine(target, MainName)).Version; }
        private static void RequireNewer(Version current, Version next)
        {
            Version normalizedCurrent = new Version(current.Major, current.Minor, Math.Max(0, current.Build), Math.Max(0, current.Revision));
            Version normalizedNext = new Version(next.Major, next.Minor, Math.Max(0, next.Build), Math.Max(0, next.Revision));
            if (normalizedNext <= normalizedCurrent) throw Failure("install-version", "目标版本必须高于当前版本。");
        }
        private static List<string> NormalizeProtected(IEnumerable<string> paths)
        { return NormalizeProtected(paths, AppSettings.DirectoryPath); }
        private static List<string> NormalizeProtected(IEnumerable<string> paths, string dataRoot)
        {
            List<string> roots = (paths ?? Enumerable.Empty<string>()).Where(p => !String.IsNullOrWhiteSpace(p)).Select(CanonicalDirectory).ToList();
            roots.Add(CanonicalDirectory(dataRoot));
            return roots.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        internal static string CanonicalDirectory(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length < 4 || !Char.IsLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
                throw Failure("install-path", "更新仅支持本机的普通文件夹。");
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (full.Length <= 3 || full.IndexOf('"') >= 0 || full.IndexOf('\r') >= 0 || full.IndexOf('\n') >= 0)
                throw Failure("install-path", "更新目录无效。");
            UpdatePackage.RequireNoReparseAncestors(full);
            return full;
        }
        internal static string ManagedPath(string root, string relative)
        {
            string path = Path.GetFullPath(Path.Combine(root, UpdatePackage.SafeRelativePath(relative).Replace('/', Path.DirectorySeparatorChar)));
            if (!UpdatePackage.IsWithin(path, root) || SamePath(path, root)) throw Failure("install-path-escape", "程序文件路径越界。");
            return path;
        }
        internal static bool SamePath(string left, string right)
        {
            return !String.IsNullOrWhiteSpace(left) && !String.IsNullOrWhiteSpace(right) &&
                String.Equals(Path.GetFullPath(left).TrimEnd('\\', '/'), Path.GetFullPath(right).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        internal static bool Within(string path, string root) { return SamePath(path, root) || UpdatePackage.IsWithin(path, root); }
        internal static bool ValidHash(string hash) { return hash != null && hash.Length == 64 && hash.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')); }
        internal static bool HashEqual(string left, string right) { return String.Equals(left, right, StringComparison.OrdinalIgnoreCase); }
        internal static bool Acquire(Mutex mutex, int milliseconds) { try { return mutex.WaitOne(milliseconds); } catch (AbandonedMutexException) { return true; } }
        private static string PendingPath(string target)
        { return PendingPath(target, ProductionEnvironment()); }
        internal static string PendingPath(string target, UpdateInstallEnvironment environment)
        {
            byte[] text = Encoding.UTF8.GetBytes(Path.GetFullPath(target).TrimEnd('\\', '/').ToUpperInvariant());
            using (SHA256 hash = SHA256.Create())
                return Path.Combine(environment.UpdatesDirectory, "pending-" + BitConverter.ToString(hash.ComputeHash(text)).Replace("-", "").ToLowerInvariant() + ".json");
        }
        internal static string Quote(string text)
        {
            // Windows argv quoting, including trailing backslashes.
            StringBuilder result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in text)
            {
                if (ch == '\\') { slashes++; continue; }
                if (ch == '"') result.Append('\\', slashes * 2 + 1); else result.Append('\\', slashes);
                result.Append(ch); slashes = 0;
            }
            result.Append('\\', slashes * 2); return result.Append('"').ToString();
        }
        internal static T ReadJson<T>(string path, int limit)
        {
            UpdatePackage.RequireNoReparseAncestors(path);
            FileInfo file = new FileInfo(path);
            if (!file.Exists || file.Length > limit) throw Failure("install-json", "更新恢复文件缺失或超过限制。");
            return new JavaScriptSerializer { MaxJsonLength = limit, RecursionLimit = 32 }.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8));
        }
        internal static void WriteJson(string path, object value) { WriteText(path, new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.Serialize(value)); }
        internal static void WriteText(string path, string value)
        {
            UpdatePackage.RequireNoReparseAncestors(path);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(value);
                using (FileStream stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        internal static void CopyVerified(string source, string destination, string expected)
        {
            UpdatePackage.RequireNoReparseAncestors(source);
            UpdatePackage.RequireNoReparseAncestors(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            using (FileStream input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (FileStream output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            { input.CopyTo(output); output.Flush(true); }
            if (!HashEqual(UpdatePackage.Sha256(destination), expected)) throw Failure("install-copy-hash", "复制程序文件后的校验不一致。");
        }
        internal static UpdateException Failure(string code, string message) { return new UpdateException(code, message); }
        private static bool IsFatal(Exception error) { return error is OutOfMemoryException || error is StackOverflowException || error is ThreadAbortException; }
        private static string SafeMessage(Exception error)
        {
            if (error is UpdateException) return error.Message;
            if (error is OperationCanceledException) return "本次更新已取消，未继续替换文件。";
            if (error is UnauthorizedAccessException) return "更新目录没有写入权限。请把完整便携包放在可写入的普通文件夹。";
            if (error is IOException) return "更新文件被占用、磁盘空间不足或无法写入，请关闭本工具的重复实例后重试。";
            return "更新未能完成，请保留恢复材料后重试。";
        }
    }

    internal sealed class UpdateTransactionEntry
    {
        public string Path { get; set; }
        public string OldHash { get; set; }
        public string NewHash { get; set; }
        public bool Intent { get; set; }
        public bool Restored { get; set; }
    }
    internal sealed class UpdateTransactionJournal
    {
        public int Schema { get; set; }
        public string TargetDirectory { get; set; }
        public string State { get; set; }
        public List<UpdateTransactionEntry> Entries { get; set; }
    }

    // This engine takes only explicit synthetic-capable paths and manifests. It
    // never reads settings, scans accounts, starts the app, or deletes a tree.
    internal sealed class UpdateFileTransaction
    {
        private readonly string target, payload, session;
        private readonly List<string> protectedPaths;
        private readonly UpdateTransactionJournal journal;
        private string JournalPath { get { return Path.Combine(session, "journal.json"); } }
        internal bool IsFinished { get { return journal.State == "installed" || journal.State == "rolled-back"; } }

        private UpdateFileTransaction(string target, string payload, string session, IEnumerable<string> protectedPaths, UpdateTransactionJournal journal)
        {
            this.target = UpdateInstaller.CanonicalDirectory(target);
            this.payload = payload;
            this.session = UpdateInstaller.CanonicalDirectory(session);
            this.protectedPaths = (protectedPaths ?? Enumerable.Empty<string>()).Select(UpdateInstaller.CanonicalDirectory).ToList();
            this.journal = journal;
            if (UpdateInstaller.Within(this.target, this.session) || UpdateInstaller.Within(this.session, this.target))
                throw UpdateInstaller.Failure("install-transaction-overlap", "更新事务目录必须位于程序目录之外。");
        }

        internal static UpdateFileTransaction Prepare(string target, string payload, string session,
            Dictionary<string, string> oldFiles, Dictionary<string, string> newFiles, IEnumerable<string> protectedPaths)
        {
            ValidateTargets(target, payload, oldFiles, newFiles, protectedPaths);
            UpdateTransactionJournal journal = new UpdateTransactionJournal { Schema = 1, TargetDirectory = UpdateInstaller.CanonicalDirectory(target),
                State = "prepared", Entries = new List<UpdateTransactionEntry>() };
            foreach (string name in oldFiles.Keys.Union(newFiles.Keys, StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => String.Equals(name, "SHA256.txt", StringComparison.OrdinalIgnoreCase) ? 1 : 0).ThenBy(name => name, StringComparer.OrdinalIgnoreCase))
            {
                string oldHash, newHash; oldFiles.TryGetValue(name, out oldHash); newFiles.TryGetValue(name, out newHash);
                journal.Entries.Add(new UpdateTransactionEntry { Path = name, OldHash = oldHash, NewHash = newHash });
            }
            UpdateFileTransaction transaction = new UpdateFileTransaction(target, payload, session, protectedPaths, journal);
            if (File.Exists(transaction.JournalPath)) throw UpdateInstaller.Failure("install-journal-exists", "此更新会话已有恢复记录。");
            Directory.CreateDirectory(session);
            // A complete, verified previous program exists BEFORE the journal is
            // registered as pending and before the first program-file mutation.
            foreach (UpdateTransactionEntry item in journal.Entries.Where(item => item.OldHash != null))
                UpdateInstaller.CopyVerified(UpdateInstaller.ManagedPath(target, item.Path), transaction.BackupPath(item), item.OldHash);
            transaction.Save();
            return transaction;
        }

        internal static void ValidateTargets(string target, string payload, Dictionary<string, string> oldFiles,
            Dictionary<string, string> newFiles, IEnumerable<string> protectedPaths)
        { ValidateTargets(target, payload, oldFiles, newFiles, protectedPaths, CancellationToken.None); }
        internal static void ValidateTargets(string target, string payload, Dictionary<string, string> oldFiles,
            Dictionary<string, string> newFiles, IEnumerable<string> protectedPaths, CancellationToken token)
        {
            target = UpdateInstaller.CanonicalDirectory(target);
            payload = UpdateInstaller.CanonicalDirectory(payload);
            if (UpdateInstaller.Within(target, payload) || UpdateInstaller.Within(payload, target))
                throw UpdateInstaller.Failure("install-payload-overlap", "程序目录和更新内容目录不能重叠。");
            List<string> roots = (protectedPaths ?? Enumerable.Empty<string>()).Select(UpdateInstaller.CanonicalDirectory).ToList();
            ValidateMap(oldFiles); ValidateMap(newFiles);
            HashSet<string> probed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in oldFiles.Keys.Union(newFiles.Keys, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                string path = UpdateInstaller.ManagedPath(target, name);
                RequireWritableTarget(path, roots);
                string expected;
                if (oldFiles.TryGetValue(name, out expected))
                {
                    if (!File.Exists(path) || !UpdateInstaller.HashEqual(UpdatePackage.Sha256(path, token), expected))
                        throw UpdateInstaller.Failure("install-modified-file", "当前程序文件缺失或已被修改，已停止更新。");
                }
                else if (File.Exists(path) || Directory.Exists(path))
                    throw UpdateInstaller.Failure("install-unmanaged-collision", "新版本文件与程序目录内的其他文件冲突，已停止更新。");
                if (newFiles.TryGetValue(name, out expected))
                {
                    string source = UpdateInstaller.ManagedPath(payload, name);
                    UpdatePackage.RequireNoReparseAncestors(source);
                    if (!File.Exists(source) || !UpdateInstaller.HashEqual(UpdatePackage.Sha256(source, token), expected))
                        throw UpdateInstaller.Failure("install-payload-changed", "暂存更新文件已变化，请重新下载。");
                }
                // The live main executable is image-mapped during preflight.
                // Probe its directory, never request a write handle to the EXE.
                string existing = Path.GetDirectoryName(path);
                while (!Directory.Exists(existing)) existing = Path.GetDirectoryName(existing);
                if (probed.Add(existing))
                {
                    string probe = Path.Combine(existing, ".wechat-update-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                    try { using (FileStream stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Flush(true); }
                    finally { if (File.Exists(probe)) File.Delete(probe); }
                }
            }
        }

        private static void ValidateMap(Dictionary<string, string> files)
        {
            if (files == null || files.Count == 0 || files.Count > 20000) throw UpdateInstaller.Failure("install-file-count", "程序文件清单不完整或超过限制。");
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> file in files)
            {
                string safe = UpdatePackage.SafeRelativePath(file.Key);
                if (!UpdateInstaller.ValidHash(file.Value) || !paths.Add(safe)) throw UpdateInstaller.Failure("install-map", "程序文件清单有重复路径或无效校验。");
            }
            foreach (string path in paths)
            {
                string parent = path;
                while (parent.IndexOf('/') >= 0)
                {
                    parent = parent.Substring(0, parent.LastIndexOf('/'));
                    if (paths.Contains(parent)) throw UpdateInstaller.Failure("install-file-directory-collision", "程序清单的文件与目录发生冲突。");
                }
            }
        }

        private static void RequireWritableTarget(string path, IEnumerable<string> roots)
        {
            UpdatePackage.RequireNoReparseAncestors(path);
            if (roots.Any(root => UpdatePackage.IsWithin(path, root) || UpdateInstaller.SamePath(path, root)))
                throw UpdateInstaller.Failure("install-protected-path", "更新文件与设置或备份目录重叠，已停止更新。");
            if (Directory.Exists(path)) throw UpdateInstaller.Failure("install-directory-collision", "程序文件的位置已被目录占用，已停止更新。");
            string parent = Path.GetDirectoryName(path);
            while (!String.IsNullOrEmpty(parent))
            {
                if (File.Exists(parent)) throw UpdateInstaller.Failure("install-parent-file", "程序文件的上层路径被其他文件占用。");
                parent = Path.GetDirectoryName(parent);
            }
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
                throw UpdateInstaller.Failure("install-read-only", "程序文件为只读，未替换任何文件。");
        }

        internal void Apply(Action<int> afterMutation)
        {
            int changed = 0;
            journal.State = "applying"; Save();
            foreach (UpdateTransactionEntry item in journal.Entries)
            {
                if (UpdateInstaller.HashEqual(item.OldHash, item.NewHash)) continue;
                string destination = UpdateInstaller.ManagedPath(target, item.Path);
                RequireWritableTarget(destination, protectedPaths);
                RequireExpectedCurrent(destination, item.OldHash);
                item.Intent = true; Save(); // Durable intent precedes mutation.
                if (item.NewHash == null) File.Delete(destination);
                else ReplaceVerified(UpdateInstaller.ManagedPath(payload, item.Path), destination, item.NewHash);
                changed++;
                if (afterMutation != null) afterMutation(changed);
            }
            foreach (UpdateTransactionEntry item in journal.Entries)
                RequireExpectedCurrent(UpdateInstaller.ManagedPath(target, item.Path), item.NewHash);
            journal.State = "installed"; Save();
        }

        internal void Rollback()
        {
            if (journal.State == "rolled-back") return;
            journal.State = "recovering"; Save();
            foreach (UpdateTransactionEntry item in journal.Entries.Where(item => item.Intent && !item.Restored).Reverse())
            {
                string destination = UpdateInstaller.ManagedPath(target, item.Path);
                RequireWritableTarget(destination, protectedPaths);
                string actual = File.Exists(destination) ? UpdatePackage.Sha256(destination) : null;
                if (!UpdateInstaller.HashEqual(actual, item.OldHash))
                {
                    // A crash can occur after delete/move and before a journal
                    // update. Only known old/new bytes or absence are acceptable;
                    // unrelated edits are never overwritten during recovery.
                    if (actual != null && !UpdateInstaller.HashEqual(actual, item.NewHash))
                        throw UpdateInstaller.Failure("recovery-external-edit", "恢复路径出现未知修改，已保留该文件和原程序副本，请手动核查。");
                    if (item.OldHash == null) { if (actual != null) File.Delete(destination); }
                    else ReplaceVerified(BackupPath(item), destination, item.OldHash);
                }
                item.Restored = true; Save();
            }
            // Also refuse to claim recovery if an untouched old program file was
            // changed externally during the interrupted update.
            foreach (UpdateTransactionEntry item in journal.Entries)
                RequireExpectedCurrent(UpdateInstaller.ManagedPath(target, item.Path), item.OldHash);
            journal.State = "rolled-back"; Save();
        }

        internal static UpdateFileTransaction Load(string session, string target, IEnumerable<string> protectedPaths)
        {
            UpdateTransactionJournal journal = UpdateInstaller.ReadJson<UpdateTransactionJournal>(Path.Combine(session, "journal.json"), 16 * 1024 * 1024);
            if (journal == null || journal.Schema != 1 || !UpdateInstaller.SamePath(journal.TargetDirectory, target) ||
                journal.Entries == null || journal.Entries.Count == 0 || journal.Entries.Count > 40000 ||
                !new[] { "prepared", "applying", "installed", "recovering", "rolled-back" }.Contains(journal.State))
                throw UpdateInstaller.Failure("recovery-journal", "更新恢复日志无效。");
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (UpdateTransactionEntry item in journal.Entries)
            {
                if (item == null || !paths.Add(UpdatePackage.SafeRelativePath(item.Path)) ||
                    (item.OldHash == null && item.NewHash == null) || (item.OldHash != null && !UpdateInstaller.ValidHash(item.OldHash)) ||
                    (item.NewHash != null && !UpdateInstaller.ValidHash(item.NewHash)))
                    throw UpdateInstaller.Failure("recovery-entry", "更新恢复条目无效。");
            }
            UpdateFileTransaction result = new UpdateFileTransaction(target, null, session, protectedPaths, journal);
            foreach (UpdateTransactionEntry item in journal.Entries)
            {
                RequireWritableTarget(UpdateInstaller.ManagedPath(target, item.Path), result.protectedPaths);
                if (item.OldHash != null)
                {
                    string backup = result.BackupPath(item);
                    UpdatePackage.RequireNoReparseAncestors(backup);
                    if (!File.Exists(backup) || !UpdateInstaller.HashEqual(UpdatePackage.Sha256(backup), item.OldHash))
                        throw UpdateInstaller.Failure("recovery-backup", "原程序恢复副本缺失或校验失败，请保留现有材料并手动重新安装。");
                }
            }
            return result;
        }

        private string BackupPath(UpdateTransactionEntry item) { return UpdateInstaller.ManagedPath(Path.Combine(session, "previous"), item.Path); }
        private void Save() { UpdateInstaller.WriteJson(JournalPath, journal); }
        private static void RequireExpectedCurrent(string path, string expected)
        {
            UpdatePackage.RequireNoReparseAncestors(path);
            if (Directory.Exists(path) || (expected == null ? File.Exists(path) : (!File.Exists(path) || !UpdateInstaller.HashEqual(UpdatePackage.Sha256(path), expected))))
                throw UpdateInstaller.Failure("install-file-changed", "程序文件在更新期间发生变化，已停止操作并保留恢复材料。");
        }
        private static void ReplaceVerified(string source, string destination, string hash)
        {
            UpdatePackage.RequireNoReparseAncestors(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string temp = Path.Combine(Path.GetDirectoryName(destination), ".wechat-update-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                UpdateInstaller.CopyVerified(source, temp, hash);
                UpdatePackage.RequireNoReparseAncestors(destination);
                if (File.Exists(destination)) File.Replace(temp, destination, null); else File.Move(temp, destination);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
