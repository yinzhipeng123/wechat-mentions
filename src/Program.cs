using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using System.Reflection;
using System.Runtime.Versioning;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

[assembly: AssemblyTitle("微信 @我 · 历史消息")]
[assembly: AssemblyDescription("本机微信历史提及只读汇总")]
[assembly: AssemblyVersion("0.10.2.0")]
[assembly: AssemblyFileVersion("0.10.2.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace WechatMentions
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (UpdateInstaller.TryRecoverPendingInstall(AppDomain.CurrentDomain.BaseDirectory)) return;
            bool startupLaunch = IsStartupLaunch(args);
            string scope = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            using (Mutex mutex = new Mutex(false, @"Local\WechatMentions.Entry." + scope))
            {
                // An updater may retain an open handle after releasing ownership
                // for restart. Object existence does not mean an app is running.
                if (!TryAcquireInstanceMutex(mutex))
                {
                    if (!NotifyExistingInstance(startupLaunch, scope))
                        MessageBox.Show("程序已经在运行，请从系统托盘打开 @我 面板。", "@我", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                try
                {
                    using (EventWaitHandle signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WechatMentions.Open." + scope))
                    using (MentionsContext context = new MentionsContext(signal, startupLaunch)) Application.Run(context);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        internal static bool IsStartupLaunch(string[] args)
        {
            return args != null && args.Any(argument =>
                String.Equals(argument, StartupManager.StartupArgument, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool NotifyExistingInstance(bool startupLaunch, string scope)
        {
            // A login-start invocation must not interrupt an already running
            // session. Normal launches wait briefly for its wake event to exist.
            if (startupLaunch) return true;
            for (int retry = 0; retry < 20; retry++)
            {
                try {
                    using (EventWaitHandle signal = EventWaitHandle.OpenExisting(@"Local\WechatMentions.Open." + scope)) signal.Set();
                    return true;
                }
                catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(50); }
            }
            return false;
        }

        internal static void PrepareInitialPanel(Form panel, bool startupLaunch, Action openPanel)
        {
            if (panel == null) throw new ArgumentNullException("panel");
            if (openPanel == null) throw new ArgumentNullException("openPanel");
            // Establish an HWND on the UI thread even when starting hidden, so
            // reader progress can use BeginInvoke before the first tray click.
            if (panel.Handle == IntPtr.Zero) throw new InvalidOperationException("无法创建主面板窗口。");
            if (!startupLaunch) openPanel();
        }

        internal static bool TryAcquireInstanceMutex(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }
    }

    internal sealed class MentionsContext : ApplicationContext
    {
        private readonly HistoryForm history;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly System.Windows.Forms.Timer timer;
        private readonly EventWaitHandle wake;
        private readonly Icon appIcon;
        private bool exiting;
        private bool refreshing;
        private HistoryWorker reader;
        private HistoryResult lastResult;
        private ReaderSource resultSource;
        private bool identityInvalidated;
        private DateTime lastIdentityCheck = DateTime.MinValue;
        private List<AccountOption> accounts = new List<AccountOption>();
        private bool accountsLoading;
        private bool pendingRead;
        private int selectionGeneration;
        private bool userCancelled;
        private readonly ReplyStateStore replyStates;
        private readonly BackupForm backup;
        private readonly CommunicationForm communication;
        private readonly BackupScheduler backupScheduler;
        private BackupSettings backupSettings;
        private readonly string backupSettingsPath;
        private Task<HistoryResult> activeReadTask;
        private Task<AccountCatalog> activeAccountTask;
        private CancellationTokenSource accountCancellation;
        private readonly UpdateController updates;
        private readonly UpdateForm updateForm;

        public MentionsContext(EventWaitHandle signal) : this(signal, false)
        { }

        public MentionsContext(EventWaitHandle signal, bool startupLaunch)
        {
            wake = signal;
            appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            history = new HistoryForm();
            replyStates = new ReplyStateStore(ReplyStateStore.DefaultPath);
            backupSettingsPath = Path.Combine(AppSettings.DirectoryPath, "backup-settings.json");
            backupSettings = BackupSettings.Load(backupSettingsPath);
            backup = new BackupForm(backupSettings);
            communication = new CommunicationForm();
            string updateSettingsPath = Path.Combine(AppSettings.DirectoryPath, "update-settings.json");
            UpdateSettings updateSettings = UpdateSettings.Load(updateSettingsPath);
            UpdateClient updateClient = new UpdateClient();
            updates = new UpdateController(updateSettings, Assembly.GetExecutingAssembly().GetName().Version,
                delegate { string error; updateSettings.Save(updateSettingsPath, out error); return error; },
                token => updateClient.CheckAsync(updateSettings.Channel, token),
                (release, progress, token) => updateClient.DownloadAsync(release,
                    Path.Combine(AppSettings.DirectoryPath, "updates"), progress, token),
                (prepared, token) => UpdateInstaller.StartAsync(prepared, AppDomain.CurrentDomain.BaseDirectory,
                    new[] { AppSettings.DirectoryPath, backupSettings.Root }, token),
                updateClient.CleanupPrepared);
            updateForm = new UpdateForm(updates);
            updateForm.Icon = appIcon;
            updates.ShowRequested += delegate { if (!exiting) updateForm.Open(); };
            updates.InstallReady += delegate { ExitThread(); };
            backupScheduler = new BackupScheduler(backupSettings);
            backupScheduler.Changed += delegate { backup.ShowSchedule(backupScheduler.Statuses, backupScheduler.IsRunning, backupScheduler.NextCheck); };
            backup.SettingsRequested += SaveBackupSettings;
            backup.CheckRequested += delegate(string accountId) { backupScheduler.CheckNow(accountId); backupScheduler.Tick(refreshing || pendingRead || accountsLoading || communication.IsReading); };
            backup.CancelBackupRequested += delegate { backupScheduler.CancelCurrentCycle(); };
            communication.ReadRequested += delegate { backupScheduler.YieldToForeground(); };
            history.Icon = appIcon;
            backup.Icon = appIcon;
            communication.Icon = appIcon;
            menu = new ContextMenuStrip();
            menu.Items.Add("打开 @我 面板", null, delegate { OpenPanel(); });
            menu.Items.Add("文件与照片备份", null, delegate { OpenBackups(); });
            menu.Items.Add("沟通助手", null, delegate { OpenCommunications(); });
            menu.Items.Add("检查更新", null, delegate { CheckForUpdates(); });
            menu.Items.Add("重新检测本机账号", null, delegate { LoadAccounts(); });
            StartupMenuController startupMenu = new StartupMenuController(new StartupManager(Application.ExecutablePath),
                error => MessageBox.Show(history, error, "开机自启动设置", MessageBoxButtons.OK, MessageBoxIcon.Warning));
            menu.Items.Add(startupMenu.Item);
            menu.Opening += delegate { startupMenu.Refresh(); };
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitThread(); });
            history.RefreshRequested += delegate { RefreshStatus(); };
            history.CancelRequested += delegate { CancelRead(); };
            history.AccountSelectionChanged += delegate { SelectAccount(); };
            history.ReplyMarkRequested += HandleReplyMark;
            history.BackupRequested += delegate { OpenBackups(); };
            history.CommunicationRequested += delegate { OpenCommunications(); };
            history.UpdateRequested += delegate { CheckForUpdates(); };
            tray = new NotifyIcon { Icon = appIcon, Text = "@我 · 历史提及汇总", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenPanel(); };
            timer = new System.Windows.Forms.Timer { Interval = 300 };
            timer.Tick += delegate {
                if (exiting) return;
                if (wake.WaitOne(0)) OpenPanel();
                CheckIdentity();
                backupScheduler.Tick(refreshing || pendingRead || accountsLoading || communication.IsReading);
                updates.Tick();
            };
            timer.Start();
            Program.PrepareInitialPanel(history, startupLaunch, OpenPanel);
            LoadAccounts();
            if (replyStates.Error != null) tray.ShowBalloonTip(5000, "手动标记读取失败", replyStates.Error, ToolTipIcon.Warning);
            if (!String.IsNullOrEmpty(backupSettings.LoadError)) tray.ShowBalloonTip(5000, "备份配置读取失败，已暂停", backupSettings.LoadError, ToolTipIcon.Warning);
            if (!String.IsNullOrEmpty(updateSettings.LoadError)) tray.ShowBalloonTip(5000, "自动更新检查已暂停", updateSettings.LoadError, ToolTipIcon.Warning);
        }

        private void OpenPanel()
        {
            if (exiting) return;
            if (!history.Visible) history.Show();
            if (history.WindowState == FormWindowState.Minimized) history.WindowState = FormWindowState.Normal;
            history.Location = NativeMethods.ClampToWorkingArea(history.Location, history.Size);
            history.Activate();
            NativeMethods.SetForegroundWindow(history.Handle);
        }

        private void OpenBackups()
        {
            if (exiting) return;
            backup.OpenFor(history.SelectedAccountId);
            backup.ShowSchedule(backupScheduler.Statuses, backupScheduler.IsRunning, backupScheduler.NextCheck);
        }

        private void OpenCommunications()
        {
            if (exiting) return;
            communication.OpenFor(history.SelectedAccountId);
        }

        private async void CheckForUpdates()
        {
            if (exiting) return;
            await updates.CheckAsync(true);
        }

        private void SaveBackupSettings(BackupSettings proposed)
        {
            if (exiting) return;
            // The install plan protects the exact configured root captured when
            // installation starts. Do not let it change during helper preparation.
            if (updates.Stage == UpdateStage.PreparingInstall || updates.InstallationCommitted)
            {
                MessageBox.Show(backup, "正在准备安装更新，暂时不能修改备份设置。可以先取消更新操作，再修改设置。",
                    "备份设置尚未更改", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string error;
            if (!proposed.Save(backupSettingsPath, out error))
            {
                MessageBox.Show(backup, error, "备份设置未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            backupSettings = proposed;
            backup.SetSettings(backupSettings);
            backupScheduler.Configure(backupSettings);
        }

        private void SyncBackupAccounts()
        {
            if (!backupSettings.AccountsConfigured) backupSettings.AccountIds = accounts.Select(account => account.Id).ToList();
            backup.SetSettings(backupSettings);
            backup.SetLocalAccounts(accounts);
            communication.SetLocalAccounts(accounts);
            backupScheduler.SetAccounts(accounts);
            if (!backupSettings.AccountsConfigured) backupScheduler.Configure(backupSettings);
        }

        private string CurrentClientVersion()
        {
            if (resultSource != null && !String.IsNullOrEmpty(resultSource.Version)) return resultSource.Version;
            if (reader != null && reader.Source != null && !String.IsNullOrEmpty(reader.Source.Version)) return reader.Source.Version;
            string detected = ClientProbe.Detect().ClientVersion;
            return String.IsNullOrEmpty(detected) ? HistoryWorker.SupportedVersion : detected;
        }

        private async void LoadAccounts()
        {
            if (exiting || accountsLoading) return;
            accountsLoading = true;
            userCancelled = false;
            pendingRead = false;
            selectionGeneration++;
            history.SelectionGeneration = selectionGeneration;
            if (reader != null) reader.Cancel();
            lastResult = null;
            resultSource = null;
            history.ClearHistory("正在检测本机账号，请稍候。");
            history.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true, Headline = "正在检测本机账号",
                Detail = "每个账号单独读取和显示历史消息。", ClientVersion = CurrentClientVersion() });
            CancellationTokenSource cancellation = new CancellationTokenSource();
            accountCancellation = cancellation;
            backupScheduler.YieldToForeground();
            try
            {
                Task<AccountCatalog> discovering = HistoryWorker.ListAccountsAsync(cancellation.Token);
                activeAccountTask = discovering;
                AccountCatalog catalog = await discovering;
                if (exiting || history.IsDisposed) return;
                string preferred = accounts.Any(a => a.Id == history.SelectedAccountId) ? history.SelectedAccountId : catalog.DefaultAccountId;
                accounts = catalog.Accounts;
                SyncBackupAccounts();
                history.SetAccounts(accounts, preferred);
                pendingRead = !userCancelled && !String.IsNullOrEmpty(history.SelectedAccountId);
                if (userCancelled) ShowCancelledStatus();
            }
            catch (OperationCanceledException)
            {
                if (!exiting && !history.IsDisposed) ShowCancelledStatus();
            }
            catch (Exception error)
            {
                if (exiting || history.IsDisposed) return;
                accounts.Clear();
                SyncBackupAccounts();
                history.SetAccounts(accounts, null);
                ReaderException known = error as ReaderException;
                history.SetStatus(new SourceStatus { State = "unavailable", Headline = "未能取得账号列表",
                    Detail = HistoryWorker.ErrorText(known == null ? "ACCOUNT_UNKNOWN" : known.Code), ClientVersion = CurrentClientVersion(),
                    Coverage = "未验证", LastSuccess = "尚无" });
            }
            finally
            {
                if (accountCancellation == cancellation) accountCancellation = null;
                activeAccountTask = null;
                cancellation.Dispose();
                accountsLoading = false;
                if (userCancelled && !pendingRead && !exiting && !history.IsDisposed) ShowCancelledStatus();
                StartPendingRead();
            }
        }

        private void SelectAccount()
        {
            if (exiting) return;
            selectionGeneration++;
            history.SelectionGeneration = selectionGeneration;
            identityInvalidated = false;
            userCancelled = false;
            lastResult = null;
            resultSource = null;
            if (reader != null) reader.Cancel();
            pendingRead = !String.IsNullOrEmpty(history.SelectedAccountId);
            history.ClearHistory("已切换账号，正在读取所选账号的历史。");
            history.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true, Headline = "正在切换账号",
                Detail = refreshing ? "正在结束上一个账号的读取，随后读取新账号。" : "即将读取所选账号的历史提及。",
                ClientVersion = CurrentClientVersion(), Coverage = "未验证", LastSuccess = "尚无" });
            tray.Text = "@我 · 正在切换账号";
            StartPendingRead();
        }

        private void CancelRead()
        {
            pendingRead = false;
            userCancelled = true;
            selectionGeneration++;
            history.SelectionGeneration = selectionGeneration;
            if (reader != null) reader.Cancel();
            if (accountCancellation != null) accountCancellation.Cancel();
            ShowCancelledStatus();
        }

        private void ShowCancelledStatus()
        {
            bool cleaning = refreshing || accountsLoading;
            history.SetStatus(WithPreviousResult(new SourceStatus { State = "cancelled", Headline = cleaning ? "正在取消读取" : "读取已取消",
                Detail = cleaning ? "已请求取消，正在等待本次读取结束并清理临时副本。" : "已取消本次读取。可选择账号或点击读取历史重试。",
                ClientVersion = CurrentClientVersion(), IsRefreshing = cleaning, IsCancelling = cleaning }));
        }

        private SourceStatus WithPreviousResult(SourceStatus status)
        {
            bool retained = lastResult != null && lastResult.AccountId == history.SelectedAccountId;
            status.RetainsPreviousResult = retained;
            status.Coverage = retained ? lastResult.Coverage : "未验证";
            status.LastSuccess = retained ? lastResult.LastSuccess : "尚无";
            status.ReadDetails = "本次请求：" + status.Headline + "\r\n" + status.Detail + "\r\n";
            if (retained)
            {
                status.Detail += " 列表保留上次结果；结果时间与计数未更新。";
                status.ReadDetails += "\r\n列表保留上次结果 · " + lastResult.LastSuccess + "\r\n" + lastResult.ReadDetails;
            }
            else
            {
                status.ReadDetails += "暂无可展示结果。仅覆盖当前电脑保存且可读取的历史。";
            }
            return status;
        }

        private void StartPendingRead()
        {
            if (exiting || refreshing || accountsLoading || !pendingRead) return;
            pendingRead = false;
            RefreshStatus();
        }

        private bool IsCurrentSelection(int generation, string accountId)
        {
            return !exiting && !history.IsDisposed && generation == selectionGeneration && history.SelectedAccountId == accountId;
        }

        private void HandleReplyMark(object sender, ReplyMarkEventArgs request)
        {
            if (request == null || request.Record == null || !IsCurrentSelection(request.Generation, request.AccountId)
                || identityInvalidated || lastResult == null || lastResult.AccountId != request.AccountId) return;
            HistoryRecord target = lastResult.Records.FirstOrDefault(record => record.Id == request.Record.Id
                && record.IdentityType == request.Record.IdentityType && record.IdentityScope == request.Record.IdentityScope
                && record.IdentityFingerprint == request.Record.IdentityFingerprint);
            if (target == null) return;
            string error;
            if (!replyStates.TrySet(request.AccountId, target, request.Marked, out error))
            {
                MessageBox.Show(history, error, "手动标记未保存", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            replyStates.Apply(lastResult);
            history.RefreshReplyStates();
        }

        private async void RefreshStatus()
        {
            if (exiting) return;
            if (accountsLoading)
            {
                if (userCancelled) { userCancelled = false; pendingRead = true; }
                return;
            }
            if (refreshing)
            {
                if (userCancelled)
                {
                    pendingRead = true;
                    history.SetStatus(WithPreviousResult(new SourceStatus { State = "reading", IsRefreshing = true,
                        Headline = "准备重新读取", Detail = "正在结束上一次读取，随后开始新的请求。",
                        ClientVersion = CurrentClientVersion() }));
                }
                return;
            }
            AccountOption selected = accounts.FirstOrDefault(a => a.Id == history.SelectedAccountId);
            if (selected == null) { LoadAccounts(); return; }
            CheckIdentity(true);
            refreshing = true;
            identityInvalidated = false;
            userCancelled = false;
            int generation = selectionGeneration;
            backupScheduler.YieldToForeground();
            backup.CancelOperations();
            HistoryWorker active = new HistoryWorker(selected);
            reader = active;
            history.SetStatus(WithPreviousResult(new SourceStatus { State = "reading", IsRefreshing = true,
                Headline = "正在读取所选账号", Detail = "正在核对这个账号的数据来源；首次读取可能需要几分钟。",
                ClientVersion = CurrentClientVersion() }));
            try
            {
                Task<HistoryResult> reading = active.ReadAsync(delegate(SourceStatus status) {
                    if (exiting || history.IsDisposed || !history.IsHandleCreated) return;
                    try { history.BeginInvoke(new Action(delegate {
                        if (IsCurrentSelection(generation, selected.Id) && reader == active && !identityInvalidated && !userCancelled) history.SetStatus(WithPreviousResult(status));
                    })); } catch (InvalidOperationException) { }
                });
                activeReadTask = reading;
                HistoryResult result = await reading;
                if (!IsCurrentSelection(generation, selected.Id)) return;
                if (identityInvalidated) throw new ReaderException("ACCOUNT_CHANGED");
                if (result.AccountId != selected.Id) throw new ReaderException("ACCOUNT_CHANGED");
                replyStates.Apply(result);
                lastResult = result;
                resultSource = active.Source;
                history.SetSelectedAccountLabel(result.AccountId, result.AccountName);
                history.SetHistory(result);
                history.SetStatus(SourceStatus.FromResult(result, resultSource.Version));
                tray.Text = "@我 · 已确认 " + result.DirectCount + " 条直接提及";
            }
            catch (Exception error)
            {
                if (!IsCurrentSelection(generation, selected.Id)) return;
                ReaderException known = error as ReaderException;
                string code = identityInvalidated ? "ACCOUNT_CHANGED" : known == null ? "READ_FAILED" : known.Code;
                if (code == "ACCOUNT_CHANGED" || code == "ACCOUNT_UNKNOWN" || code == "UNSUPPORTED_VERSION" || code == "WECHAT_NOT_RUNNING")
                {
                    lastResult = null;
                    resultSource = null;
                    history.ClearHistory(HistoryWorker.ErrorText(code));
                }
                history.SetStatus(WithPreviousResult(new SourceStatus {
                    State = code == "CANCELLED" ? "cancelled" : "unavailable", Headline = code == "CANCELLED" ? "读取已取消" : "本次未能读取",
                    Detail = HistoryWorker.ErrorText(code), ClientVersion = CurrentClientVersion()
                }));
            }
            finally
            {
                active.Dispose();
                if (reader == active) reader = null;
                refreshing = false;
                activeReadTask = null;
                if (userCancelled && !pendingRead && !exiting && !history.IsDisposed) ShowCancelledStatus();
                StartPendingRead();
            }
        }

        private void CheckIdentity(bool force = false)
        {
            if (exiting || (!force && DateTime.UtcNow - lastIdentityCheck < TimeSpan.FromSeconds(1))) return;
            lastIdentityCheck = DateTime.UtcNow;
            ReaderSource source = resultSource;
            bool changed = false;
            // Existing results retain their own identity binding while a new read initializes.
            if (resultSource != null && lastResult != null)
            {
                ReaderProcess process = resultSource.Processes.Find(p => p.pid == lastResult.SourcePid);
                changed = HistoryWorker.SourceStamp(resultSource) != resultSource.IdentityStamp ||
                    process == null || !HistoryWorker.IsSameProcess(process);
            }
            if (!changed && reader != null && reader.Source != null &&
                (String.IsNullOrEmpty(reader.Source.AccountId) || reader.Source.AccountId == history.SelectedAccountId))
            {
                source = reader.Source;
                changed = HistoryWorker.SourceStamp(source) != source.IdentityStamp;
            }
            if (!changed) return;
            identityInvalidated = true;
            if (reader != null) reader.Cancel();
            lastResult = null;
            resultSource = null;
            history.ClearHistory("账号或微信运行状态变化，已清空历史列表。");
            history.SetStatus(new SourceStatus { State = "unavailable", Headline = "请重新确认当前账号",
                Detail = HistoryWorker.ErrorText("ACCOUNT_CHANGED"), ClientVersion = source == null ? HistoryWorker.SupportedVersion : source.Version,
                Coverage = "未验证", LastSuccess = "尚无" });
            tray.Text = "@我 · 等待重新读取";
        }

        protected override async void ExitThreadCore()
        {
            if (exiting) return;
            exiting = true;
            // Stop new UI requests before StopAsync captures each view's tasks.
            history.Enabled = backup.Enabled = communication.Enabled = false;
            menu.Enabled = false;
            if (reader != null) reader.Cancel();
            if (accountCancellation != null) accountCancellation.Cancel();
            timer.Stop();
            Task<HistoryResult> reading = activeReadTask;
            Task<AccountCatalog> discovering = activeAccountTask;
            Task stopBackups = backupScheduler.StopAsync();
            Task stopViews = backup.StopAsync();
            Task stopCommunications = communication.StopAsync();
            Task stopUpdates = updates.StopAsync();
            try { if (reading != null) await reading; } catch (Exception) { }
            try { if (discovering != null) await discovering; } catch (Exception) { }
            await Task.WhenAll(stopBackups, stopViews, stopCommunications, stopUpdates);
            tray.Visible = false;
            history.AllowClose = true;
            history.Close();
            backup.AllowClose = true;
            backup.Close();
            communication.AllowClose = true;
            communication.Close();
            updateForm.AllowClose = true;
            updateForm.Close();
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose(); tray.Dispose(); menu.Dispose();
                history.Dispose(); backup.Dispose(); communication.Dispose(); updateForm.Dispose(); appIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
