using System;
using System.Diagnostics;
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
[assembly: AssemblyVersion("0.9.0.0")]
[assembly: AssemblyFileVersion("0.9.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace WechatMentions
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (UpdateInstaller.TryRecoverPendingInstall(AppDomain.CurrentDomain.BaseDirectory)) return;
            string scope = System.Security.Principal.WindowsIdentity.GetCurrent().User.Value;
            using (Mutex mutex = new Mutex(false, @"Local\WechatMentions.Entry." + scope))
            {
                // An updater may retain an open handle after releasing ownership
                // for restart. Object existence does not mean an app is running.
                if (!TryAcquireInstanceMutex(mutex))
                {
                    // The first process may still be initializing its wake event.
                    for (int retry = 0; retry < 20; retry++)
                    {
                        try {
                            using (EventWaitHandle signal = EventWaitHandle.OpenExisting(@"Local\WechatMentions.Open." + scope)) signal.Set();
                            return;
                        }
                        catch (WaitHandleCannotBeOpenedException) { Thread.Sleep(50); }
                    }
                    MessageBox.Show("程序已经在运行，请从系统托盘打开 @我 面板。", "@我", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                try
                {
                    using (EventWaitHandle signal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\WechatMentions.Open." + scope))
                    using (MentionsContext context = new MentionsContext(signal)) Application.Run(context);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        internal static bool TryAcquireInstanceMutex(Mutex mutex)
        {
            try { return mutex.WaitOne(0); }
            catch (AbandonedMutexException) { return true; }
        }
    }

    internal sealed class MentionsContext : ApplicationContext
    {
        private readonly FloatingButtonForm floating;
        private readonly HistoryForm history;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly ToolStripMenuItem alwaysItem;
        private readonly ToolStripMenuItem wechatOnlyItem;
        private readonly ToolStripMenuItem hiddenPetItem;
        private readonly ToolStripMenuItem petEnabledItem;
        private readonly ToolStripMenuItem petBubblesItem;
        private readonly ToolStripMenuItem companionSceneItem;
        private readonly ToolStripMenuItem typingSceneItem;
        private readonly ToolStripMenuItem feedPetItem;
        private readonly ToolStripMenuItem nestPetItem;
        private readonly DesktopPetController pet;
        private PetSettings petSettings;
        private readonly PetSettingsForm petSettingsForm;
        private readonly string petSettingsPath;
        private readonly string petActivityPath;
        private bool petSaveWarningShown;
        private readonly System.Windows.Forms.Timer timer;
        private readonly EventWaitHandle wake;
        private readonly AppSettings settings;
        private readonly string settingsPath;
        private readonly Icon appIcon;
        private bool exiting;
        private bool refreshing;
        private readonly uint ownPid;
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

        public MentionsContext(EventWaitHandle signal)
        {
            wake = signal;
            ownPid = (uint)Process.GetCurrentProcess().Id;
            settingsPath = Path.Combine(AppSettings.DirectoryPath, "settings.ini");
            settings = AppSettings.Load(settingsPath);
            petSettingsPath = Path.Combine(AppSettings.DirectoryPath, "pet-settings.json");
            petActivityPath = Path.Combine(AppSettings.DirectoryPath, "pet-state.json");
            petSettings = PetSettings.Load(petSettingsPath, File.Exists(settingsPath) ? settings : null);
            settings.AlwaysVisible = petSettings.Visibility == PetVisibility.Always;
            PetActivityState petActivity = PetActivityState.Load(petActivityPath);
            pet = new DesktopPetController(petSettings, petActivity);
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
            floating = new FloatingButtonForm();
            floating.ShowBubbles = petSettings.ShowBubbles;
            floating.Scene = petSettings.Scene;
            floating.SetPetState(pet.Current);
            floating.RefreshStateRequested += delegate { if (!exiting) floating.SetPetState(pet.Tick()); };
            petSettingsForm = new PetSettingsForm(ApplyPetSettings);
            petSettingsForm.Icon = appIcon;
            history.Icon = appIcon;
            backup.Icon = appIcon;
            communication.Icon = appIcon;
            floating.Icon = appIcon;
            menu = new ContextMenuStrip();
            menu.Items.Add("打开 @我 面板", null, delegate { OpenPanel(); });
            menu.Items.Add("文件与照片备份", null, delegate { OpenBackups(); });
            menu.Items.Add("沟通助手", null, delegate { OpenCommunications(); });
            menu.Items.Add("检查更新", null, delegate { CheckForUpdates(); });
            menu.Items.Add("重新检测本机账号", null, delegate { LoadAccounts(); });
            menu.Items.Add(new ToolStripSeparator());
            var petMenu = new ToolStripMenuItem("桌面宠物");
            petEnabledItem = new ToolStripMenuItem("启用桌面宠物", null, delegate {
                PetSettings proposed = petSettings.Copy();
                proposed.Enabled = !proposed.Enabled;
                ApplyPetSettings(proposed);
            });
            alwaysItem = new ToolStripMenuItem("始终显示在桌面", null, delegate { SetPetVisibility(PetVisibility.Always); });
            wechatOnlyItem = new ToolStripMenuItem("仅微信或本工具前台显示", null, delegate { SetPetVisibility(PetVisibility.WhenWeChat); });
            hiddenPetItem = new ToolStripMenuItem("隐藏宠物（保留托盘入口）", null, delegate { SetPetVisibility(PetVisibility.Hidden); });
            petBubblesItem = new ToolStripMenuItem("显示问候和作息提醒", null, delegate {
                PetSettings proposed = petSettings.Copy();
                proposed.ShowBubbles = !proposed.ShowBubbles;
                ApplyPetSettings(proposed);
            });
            companionSceneItem = new ToolStripMenuItem("日常陪伴", null, delegate { SetPetScene(PetScene.Companion); });
            typingSceneItem = new ToolStripMenuItem("同步打字", null, delegate { SetPetScene(PetScene.Typing); });
            petMenu.DropDownItems.AddRange(new ToolStripItem[] { petEnabledItem, new ToolStripSeparator(),
                alwaysItem, wechatOnlyItem, hiddenPetItem, new ToolStripSeparator(),
                companionSceneItem, typingSceneItem, new ToolStripSeparator(), petBubblesItem });
            petMenu.DropDownItems.Add("宠物设置…", null, delegate { if (!exiting) petSettingsForm.Open(petSettings); });
            menu.Items.Add(petMenu);
            feedPetItem = new ToolStripMenuItem("喂食小猫", null, delegate { FeedPet(); });
            nestPetItem = new ToolStripMenuItem("让小猫回窝", null, delegate { ReturnPetToNest(); });
            menu.Items.Add(feedPetItem);
            menu.Items.Add(nestPetItem);
            menu.Items.Add("重置宠物位置", null, delegate {
                floating.Location = DefaultPosition();
                settings.ButtonPosition = floating.Location;
                SaveSettings();
                OpenPanel();
            });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { ExitThread(); });
            floating.ContextMenuStrip = menu;
            floating.InteractRequested += delegate { InteractWithPet(); };
            floating.PositionChanged += delegate {
                settings.ButtonPosition = floating.Location;
                SaveSettings();
            };
            history.RefreshRequested += delegate { RefreshStatus(); };
            history.CancelRequested += delegate { CancelRead(); };
            history.AccountSelectionChanged += delegate { SelectAccount(); };
            history.ReplyMarkRequested += HandleReplyMark;
            history.BackupRequested += delegate { OpenBackups(); };
            history.CommunicationRequested += delegate { OpenCommunications(); };
            history.UpdateRequested += delegate { CheckForUpdates(); };
            tray = new NotifyIcon { Icon = appIcon, Text = "@我 · 历史提及汇总", ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += delegate { OpenPanel(); };
            if (!File.Exists(petSettingsPath))
            {
                string initialPetError;
                if (!petSettings.Save(petSettingsPath, out initialPetError))
                    tray.ShowBalloonTip(4000, "宠物设置未保存", initialPetError, ToolTipIcon.Warning);
            }
            pet.StateChanged += delegate { SavePetActivity(); };
            pet.ReminderRaised += ShowPetReminder;
            RefreshPetMenu();
            // The pet uses explicit DPI sizing. Its deferred native presentation
            // rechecks the surface size and working area after handle creation.
            IntPtr ignored = floating.Handle;
            floating.Location = settings.ButtonPosition.HasValue
                ? NativeMethods.ClampToWorkingArea(settings.ButtonPosition.Value, floating.Size) : DefaultPosition();
            timer = new System.Windows.Forms.Timer { Interval = 300 };
            timer.Tick += delegate {
                if (exiting) return;
                if (wake.WaitOne(0)) OpenPanel();
                floating.SetPetState(pet.Tick());
                UpdateVisibility();
                CheckIdentity();
                backupScheduler.Tick(refreshing || pendingRead || accountsLoading || communication.IsReading);
                updates.Tick();
            };
            timer.Start();
            OpenPanel();
            LoadAccounts();
            if (replyStates.Error != null) tray.ShowBalloonTip(5000, "手动标记读取失败", replyStates.Error, ToolTipIcon.Warning);
            if (!String.IsNullOrEmpty(backupSettings.LoadError)) tray.ShowBalloonTip(5000, "备份配置读取失败，已暂停", backupSettings.LoadError, ToolTipIcon.Warning);
            if (!String.IsNullOrEmpty(updateSettings.LoadError)) tray.ShowBalloonTip(5000, "自动更新检查已暂停", updateSettings.LoadError, ToolTipIcon.Warning);
            if (!String.IsNullOrEmpty(petSettings.LoadError) || !String.IsNullOrEmpty(petActivity.LoadError))
                tray.ShowBalloonTip(5000, "宠物设置提示", petSettings.LoadError ?? petActivity.LoadError, ToolTipIcon.Warning);
        }

        private bool ApplyPetSettings(PetSettings proposed)
        {
            if (exiting) return false;
            string error;
            if (!proposed.Save(petSettingsPath, out error))
            {
                tray.ShowBalloonTip(4000, "宠物设置未保存", error, ToolTipIcon.Warning);
                return false;
            }
            petSettings = proposed.Copy();
            pet.Configure(petSettings);
            floating.ShowBubbles = petSettings.ShowBubbles;
            floating.Scene = petSettings.Scene;
            floating.SetPetState(pet.Current);
            // Preserve the old preference for users who later run an earlier version.
            settings.AlwaysVisible = petSettings.Visibility == PetVisibility.Always;
            SaveSettings();
            RefreshPetMenu();
            UpdateVisibility();
            return true;
        }

        private void SetPetVisibility(PetVisibility visibility)
        {
            PetSettings proposed = petSettings.Copy();
            proposed.Visibility = visibility;
            ApplyPetSettings(proposed);
        }

        private void SetPetScene(PetScene scene)
        {
            PetSettings proposed = petSettings.Copy();
            proposed.Scene = scene;
            ApplyPetSettings(proposed);
        }

        private void RefreshPetMenu()
        {
            petEnabledItem.Checked = petSettings.Enabled;
            alwaysItem.Checked = petSettings.Visibility == PetVisibility.Always;
            wechatOnlyItem.Checked = petSettings.Visibility == PetVisibility.WhenWeChat;
            hiddenPetItem.Checked = petSettings.Visibility == PetVisibility.Hidden;
            petBubblesItem.Checked = petSettings.ShowBubbles;
            companionSceneItem.Checked = petSettings.Scene == PetScene.Companion;
            typingSceneItem.Checked = petSettings.Scene == PetScene.Typing;
            feedPetItem.Enabled = nestPetItem.Enabled = petSettings.Enabled;
        }

        private void SavePetActivity()
        {
            if (exiting) return;
            string error;
            if (!pet.Activity.Save(petActivityPath, out error) && !petSaveWarningShown)
            {
                petSaveWarningShown = true;
                tray.ShowBalloonTip(4000, "宠物进度未保存", error, ToolTipIcon.Warning);
            }
        }

        private void ShowPetReminder(object sender, PetReminderEventArgs e)
        {
            if (exiting || !petSettings.Enabled || !petSettings.ShowBubbles) return;
            floating.ShowMessage(e.Message, 15);
            if (!floating.Visible) tray.ShowBalloonTip(5000, "小猫提醒", e.Message, ToolTipIcon.Info);
        }

        private void InteractWithPet()
        {
            if (exiting || !petSettings.Enabled) return;
            DesktopPetSnapshot current = pet.Tick();
            if (current.VisualState == DesktopPetVisualState.Sleeping)
            {
                floating.SetPetState(pet.Click());
                floating.ShowMessage("喵，见到你真好！陪你 " +
                    Math.Ceiling(petSettings.CompanionSeconds / 60.0).ToString("0") + " 分钟再回窝。", 10);
            }
            else OpenPanel();
        }

        private void FeedPet()
        {
            if (exiting || !petSettings.Enabled) return;
            DesktopPetSnapshot fed = pet.Feed();
            floating.SetPetState(fed);
            floating.ShowMessage(fed.Overlay == DesktopPetOverlay.Feeding ? "谢谢你，吃饱啦！" : "肚子饱饱的，下一餐再叫你喵。", 8);
        }

        private void ReturnPetToNest()
        {
            if (exiting || !petSettings.Enabled) return;
            floating.SetPetState(pet.ReturnToNest());
            floating.ShowMessage("我回窝休息啦，点我还能叫醒我。", 8);
        }

        private Point DefaultPosition()
        {
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            return NativeMethods.ClampToWorkingArea(new Point(area.Right - floating.Width - 24,
                area.Top + area.Height / 2 - floating.Height / 2), floating.Size);
        }

        private void SaveSettings()
        {
            if (!settings.Save(settingsPath))
            {
                tray.ShowBalloonTip(3500, "设置未保存", "当前位置或显示选项仅在本次运行有效。请检查本机设置目录是否可写。", ToolTipIcon.Warning);
            }
        }

        private void OpenPanel()
        {
            if (exiting) return;
            if (!history.Visible) history.Show();
            if (history.WindowState == FormWindowState.Minimized) history.WindowState = FormWindowState.Normal;
            history.Location = NativeMethods.ClampToWorkingArea(history.Location, history.Size);
            history.Activate();
            NativeMethods.SetForegroundWindow(history.Handle);
            UpdateVisibility();
        }

        private void OpenBackups()
        {
            if (exiting) return;
            backup.OpenFor(history.SelectedAccountId);
            backup.ShowSchedule(backupScheduler.Statuses, backupScheduler.IsRunning, backupScheduler.NextCheck);
            UpdateVisibility();
        }

        private void OpenCommunications()
        {
            if (exiting) return;
            communication.OpenFor(history.SelectedAccountId);
            UpdateVisibility();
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
                Detail = "每个账号单独读取和显示历史消息。", ClientVersion = HistoryWorker.SupportedVersion });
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
                    Detail = HistoryWorker.ErrorText(known == null ? "ACCOUNT_UNKNOWN" : known.Code), ClientVersion = HistoryWorker.SupportedVersion,
                    Coverage = "未验证", LastSuccess = "尚无" });
            }
            finally
            {
                if (accountCancellation == cancellation) accountCancellation = null;
                activeAccountTask = null;
                cancellation.Dispose();
                accountsLoading = false;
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
                ClientVersion = HistoryWorker.SupportedVersion, Coverage = "未验证", LastSuccess = "尚无" });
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
            history.SetStatus(new SourceStatus { State = lastResult == null ? "unavailable" : "partial", Headline = "读取已取消",
                Detail = "已取消本次读取。可选择账号或点击读取历史重试。" + (lastResult == null ? "" : " 下方保留本账号上次成功结果。"),
                ClientVersion = HistoryWorker.SupportedVersion, Coverage = lastResult == null ? "未验证" : lastResult.Coverage,
                LastSuccess = lastResult == null ? "尚无" : lastResult.LastSuccess });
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
                    history.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true,
                        Headline = "准备重新读取", Detail = "正在结束上一次读取，随后开始新的请求。",
                        ClientVersion = HistoryWorker.SupportedVersion });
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
            history.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true,
                Headline = "正在读取所选账号", Detail = "正在核对这个账号的数据来源；首次读取可能需要几分钟。",
                ClientVersion = HistoryWorker.SupportedVersion });
            try
            {
                Task<HistoryResult> reading = active.ReadAsync(delegate(SourceStatus status) {
                    if (exiting || history.IsDisposed || !history.IsHandleCreated) return;
                    try { history.BeginInvoke(new Action(delegate {
                        if (IsCurrentSelection(generation, selected.Id) && reader == active && !identityInvalidated && !userCancelled) history.SetStatus(status);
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
                history.SetStatus(new SourceStatus {
                    State = result.Complete ? "ready" : "partial", Headline = result.Records.Count > 0 ? "已找到历史提及" : "本次未找到可确认的提及",
                    Detail = result.Summary, ClientVersion = resultSource.Version,
                    Coverage = result.Coverage, LastSuccess = result.LastSuccess
                });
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
                history.SetStatus(new SourceStatus {
                    State = lastResult == null ? "unavailable" : "partial", Headline = code == "CANCELLED" ? "读取已取消" : "本次未能完成读取",
                    Detail = HistoryWorker.ErrorText(code) + (lastResult == null ? "" : " 下方保留上次成功读取的结果，尚未更新。"),
                    ClientVersion = HistoryWorker.SupportedVersion, Coverage = lastResult == null ? "未验证" : lastResult.Coverage,
                    LastSuccess = lastResult == null ? "尚无" : lastResult.LastSuccess
                });
            }
            finally
            {
                active.Dispose();
                if (reader == active) reader = null;
                refreshing = false;
                activeReadTask = null;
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
                Coverage = "未验证", LastSuccess = "尚无", IsRefreshing = refreshing });
            tray.Text = "@我 · 等待重新读取";
        }

        private void UpdateVisibility()
        {
            if (exiting) return;
            uint pid;
            NativeMethods.GetWindowThreadProcessId(NativeMethods.GetForegroundWindow(), out pid);
            string processName = null;
            if (pid != 0 && pid != ownPid && petSettings.Visibility == PetVisibility.WhenWeChat)
            {
                try { using (Process process = Process.GetProcessById((int)pid)) processName = process.ProcessName; }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            bool visible = PetDisplayPolicy.ShouldShow(petSettings, pid == ownPid, processName, floating.Capture || menu.Visible);
            // Keep a drag or menu interaction alive even if the foreground process changes.
            Point clipped = NativeMethods.ClampToWorkingArea(floating.Location, floating.Size);
            if (floating.Location != clipped) floating.Location = clipped;
            if (visible && !floating.Visible) floating.Show();
            else if (!visible && floating.Visible) floating.Hide();
        }

        protected override async void ExitThreadCore()
        {
            if (exiting) return;
            exiting = true;
            // Stop new UI requests before StopAsync captures each view's tasks.
            history.Enabled = backup.Enabled = communication.Enabled = floating.Enabled = false;
            petSettingsForm.Enabled = false;
            menu.Enabled = false;
            if (reader != null) reader.Cancel();
            if (accountCancellation != null) accountCancellation.Cancel();
            timer.Stop();
            pet.Stop();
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
            floating.Close();
            history.AllowClose = true;
            history.Close();
            backup.AllowClose = true;
            backup.Close();
            communication.AllowClose = true;
            communication.Close();
            updateForm.AllowClose = true;
            updateForm.Close();
            petSettingsForm.AllowClose = true;
            petSettingsForm.Close();
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                timer.Dispose(); tray.Dispose(); menu.Dispose();
                pet.Dispose(); petSettingsForm.Dispose();
                floating.Dispose(); history.Dispose(); backup.Dispose(); communication.Dispose(); updateForm.Dispose(); appIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
