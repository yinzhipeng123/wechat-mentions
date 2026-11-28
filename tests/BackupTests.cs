using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class BackupTests
    {
        private static int assertions;
        private static void Check(bool value, string message)
        { assertions++; if (!value) throw new Exception("FAILED: " + message); }
        private static object Get(object target, string name)
        { return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target); }
        private static void Set(object target, string name, object value)
        { target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value); }
        private static object Call(object target, string name, params object[] args)
        { return target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, args); }
        private static void Click(Button button)
        { typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(button, new object[] { EventArgs.Empty }); }
        private static IEnumerable<Control> Controls(Control control)
        {
            foreach (Control child in control.Controls)
            { yield return child; foreach (Control nested in Controls(child)) yield return nested; }
        }
        private static List<AccountOption> Accounts()
        { return new List<AccountOption> { new AccountOption { Id = "account-a", Label = "合成账号 A" }, new AccountOption { Id = "account-b", Label = "合成账号 B" } }; }
        private static BackupSettings Settings()
        { return new BackupSettings { Enabled = true, AccountsConfigured = true, AccountIds = new List<string> { "account-a", "account-b" } }; }

        private sealed class FakeWorker : IBackupScanWorker
        {
            public readonly TaskCompletionSource<BackupResponse> Done = new TaskCompletionSource<BackupResponse>();
            public string AccountId;
            public string Root;
            public bool Cancelled;
            public bool Disposed;
            public bool ForceFullScan;
            public Task<BackupResponse> ScanAsync(AccountOption account, string root, Action<string> progress, bool forceFullScan = false)
            { AccountId = account.Id; Root = root; ForceFullScan = forceFullScan; return Done.Task; }
            public void Cancel() { Cancelled = true; }
            public void Dispose() { Disposed = true; }
            public void Complete()
            { Done.SetResult(new BackupResponse { summary = new BackupSummary { accountId = AccountId, backedUp = 7, pending = 2, filesRead = 2, filesTotal = 2, sourceComplete = true } }); }
            public void Fail(string code) { Done.SetException(new ReaderException(code)); }
        }

        [STAThread]
        public static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "WechatMentionsBackupTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                TestSettings(root);
                TestCoordinator();
                TestScheduler();
                Application.EnableVisualStyles();
                TestUi(root);
                TestCatalogProtocol();
                TestAsyncUi(root);
                Console.WriteLine("PASS: " + assertions + " backup assertions (settings, priority/cancellation, queue, offline ledger UI).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { Directory.Delete(root, true); }
        }

        private static void TestSettings(string root)
        {
            string path = Path.Combine(root, "backup-settings.json");
            BackupSettings initial = BackupSettings.Load(path);
            Check(initial.Root == @"D:\WeChatMentionsBackup" && initial.IntervalSeconds == 60 && !initial.Enabled, "safe default path and interval");
            initial.Enabled = true; initial.AccountIds.Add("account-a"); initial.AccountsConfigured = true;
            string error;
            Check(initial.Save(path, out error), "settings initial save");
            BackupSettings loaded = BackupSettings.Load(path);
            Check(loaded.Enabled && loaded.AccountsConfigured && loaded.AccountIds.SequenceEqual(new[] { "account-a" }), "enabled/account configuration roundtrip");
            BackupSettings clone = loaded.Copy(); clone.AccountIds.Clear();
            Check(loaded.AccountIds.Count == 1, "settings copy isolates selected accounts");
            loaded.Enabled = false; Check(loaded.Save(path, out error) && !BackupSettings.Load(path).Enabled, "pause persists after restart");
            string prior = File.ReadAllText(path);
            using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            { loaded.Enabled = true; Check(!loaded.Save(path, out error), "atomic save failure reported"); }
            Check(File.ReadAllText(path) == prior && !BackupSettings.Load(path).Enabled, "failed save preserves prior paused settings");
            Check(!Directory.GetFiles(root, "*.tmp").Any(), "settings save removes own temporary file");
            foreach (string invalid in new[] { "relative", @"D:relative", @"\relative", @"D:\", @"\\server\share\folder", "D:\bad\0path", new string('x', 200) })
                Check(!BackupSettings.ValidRoot(invalid), "invalid backup root rejected");
            Check(BackupSettings.ValidRoot(@"D:\合成备份目录"), "absolute local Unicode directory accepted");
            loaded.Root = "relative"; Check(!loaded.Save(path, out error), "invalid root cannot be saved");
            loaded.Root = @"D:\valid"; loaded.IntervalSeconds = 1; Check(!loaded.Save(path, out error), "invalid interval cannot be saved");
            File.WriteAllText(path, "{broken");
            BackupSettings broken = BackupSettings.Load(path);
            Check(!broken.Enabled && broken.LoadError != null && File.ReadAllText(path) == "{broken", "corrupt settings pause and retain old file");
            File.WriteAllText(path, "{\"Version\":9}");
            Check(BackupSettings.Load(path).LoadError != null, "unsupported settings version visible");
            File.WriteAllText(path, "{\"Version\":9999999999999999999}");
            Check(BackupSettings.Load(path).LoadError != null, "overflowing corrupt settings schema fails closed");
            Check(BackupText.Error("DISK_FULL").Contains("空间不足") && BackupText.Error("DISK_FULL").Contains("保留"), "disk full preserves completed copies in message");
        }

        private static void TestCoordinator()
        {
            ReaderCoordinator coordinator = new ReaderCoordinator();
            IDisposable first = coordinator.EnterAsync(false, CancellationToken.None).Result;
            Task<IDisposable> background = coordinator.EnterAsync(false, CancellationToken.None);
            CancellationTokenSource cancellation = new CancellationTokenSource();
            Task<IDisposable> cancelled = coordinator.EnterAsync(true, cancellation.Token);
            Task<IDisposable> foreground = coordinator.EnterAsync(true, CancellationToken.None);
            Check(!background.IsCompleted && !foreground.IsCompleted, "one reader owns source slot");
            cancellation.Cancel(); Check(cancelled.IsCanceled, "waiting cancellation completes without source work");
            first.Dispose(); first.Dispose();
            Check(foreground.IsCompleted && !background.IsCompleted, "foreground takes next slot; repeated release cannot overlap");
            foreground.Result.Dispose(); Check(background.IsCompleted, "background resumes after foreground cleanup");
            background.Result.Dispose();
            using (coordinator.EnterAsync(false, CancellationToken.None).Result) Check(true, "released queue accepts next account");
            Task<IDisposable> alreadyCancelled = coordinator.EnterAsync(true, cancellation.Token);
            Check(alreadyCancelled.IsCanceled, "pre-cancelled request never acquires slot");
            cancellation.Dispose();
        }

        private static void TestScheduler()
        {
            DateTime now = new DateTime(2026, 11, 27, 12, 0, 0, DateTimeKind.Utc);
            var workers = new List<FakeWorker>();
            Func<IBackupScanWorker> create = () => { var next = new FakeWorker(); workers.Add(next); return next; };
            BackupScheduler scheduler = new BackupScheduler(Settings(), create, () => now);
            scheduler.SetAccounts(Accounts());
            scheduler.Tick(true); Check(workers.Count == 0, "foreground busy prevents new scan");
            scheduler.Tick(false); Check(workers.Count == 1 && workers[0].AccountId == "account-a", "startup begins configured history accounts");
            Check(workers[0].ForceFullScan, "restart must reconcile even unchanged recent metadata");
            scheduler.Tick(false); scheduler.Tick(false); Check(workers.Count == 1, "ticks cannot overlap active scan");
            workers[0].Fail("KEY_NOT_AVAILABLE");
            Check(!scheduler.IsRunning && workers[0].Disposed, "failed account cleaned before next task");
            scheduler.Tick(false); Check(workers.Count == 2 && workers[1].AccountId == "account-b", "one failed account does not block another");
            // Foreground selection has no scheduling side effect: label refresh keeps the queue and account binding.
            scheduler.SetAccounts(Accounts().AsEnumerable().Reverse());
            Check(!workers[1].Cancelled && workers[1].AccountId == "account-b", "foreground catalog refresh does not cancel bound backup");
            now = now.AddMinutes(2); workers[1].Complete(); scheduler.Tick(false);
            Check(scheduler.NextCheck == now.AddSeconds(60), "interval begins after last account completes");
            Check(scheduler.Statuses.Single(s => s.AccountId == "account-b").Summary.backedUp == 7, "summary attributed to source account");
            now = now.AddSeconds(59); scheduler.Tick(false); Check(workers.Count == 2, "no early polling overlap");
            now = now.AddSeconds(1); scheduler.Tick(false); Check(workers.Count == 3, "due cycle revisits old attachments");
            scheduler.YieldToForeground(); Check(workers[2].Cancelled, "foreground requests cooperative cancellation");
            scheduler.Tick(false); Check(workers.Count == 3, "cancelled scan retains slot until cleanup completes");
            workers[2].Fail("CANCELLED");
            scheduler.Tick(true); Check(workers.Count == 3, "foreground reads before queued backups");
            scheduler.Tick(false); Check(workers.Count == 4 && workers[3].AccountId == "account-b", "other queued account keeps progress");
            Check(!workers[3].ForceFullScan && workers[2].ForceFullScan, "completed account can reuse hints; failed account must reconcile");
            workers[3].Complete(); scheduler.Tick(false);
            Check(workers.Count == 5 && workers[4].AccountId == "account-a", "preempted account retried after foreground");
            BackupSettings paused = Settings(); paused.Enabled = false;
            scheduler.Configure(paused); Check(workers[4].Cancelled, "pause cancels active task");
            scheduler.Tick(false); Check(workers.Count == 5, "pause waits for cleanup");
            workers[4].Fail("CANCELLED"); scheduler.Tick(false); now = now.AddHours(1); scheduler.Tick(false);
            Check(workers.Count == 5 && !scheduler.NextCheck.HasValue, "paused scheduler starts no future tasks");
            scheduler.CheckNow("account-b"); scheduler.Tick(false);
            Check(workers.Count == 6 && workers[5].AccountId == "account-b", "manual check binds selected account while paused");
            Check(workers[5].ForceFullScan, "explicit immediate check reconciles history");
            Task stopping = scheduler.StopAsync();
            Check(workers[5].Cancelled && !stopping.IsCompleted, "exit waits cooperative cleanup");
            workers[5].Fail("CANCELLED"); stopping.GetAwaiter().GetResult();
            scheduler.CheckNow("account-a"); scheduler.Tick(false);
            Check(workers.Count == 6 && !scheduler.IsRunning, "stopped scheduler cannot launch residual task");

            var absent = new BackupScheduler(Settings(), create, () => now);
            absent.SetAccounts(new[] { Accounts()[1] }); absent.Tick(false);
            Check(absent.Statuses.Single(s => s.AccountId == "account-a").Detail.Contains("已有清单"), "missing local account retains offline provenance");
            absent.Tick(false); Check(workers.Last().AccountId == "account-b", "missing account does not block available account");
            workers.Last().Complete(); absent.StopAsync().GetAwaiter().GetResult();

            var manual = new BackupScheduler(paused, create, () => now);
            manual.SetAccounts(Accounts()); manual.CheckNow(""); manual.Tick(false);
            FakeWorker cancelledManual = workers.Last();
            manual.CancelCurrentCycle();
            Check(cancelledManual.Cancelled && manual.IsRunning, "manual scan can cancel while continuous backup is disabled");
            cancelledManual.Fail("CANCELLED");
            int workerCount = workers.Count;
            manual.Tick(false);
            Check(workers.Count == workerCount && !manual.IsRunning, "cancelled manual cycle does not start queued second account");
            Check(manual.Statuses.Single(s => s.AccountId == cancelledManual.AccountId).Detail.Contains("本轮检查已取消"), "cancel status survives late helper callback");
            manual.StopAsync().GetAwaiter().GetResult();
        }

        private static void TestUi(string root)
        {
            using (BackupForm form = new BackupForm(Settings()))
            {
                form.SetLocalAccounts(Accounts());
                Control[] all = Controls(form).ToArray();
                ComboBox accounts = all.OfType<ComboBox>().Single(c => c.AccessibleName == "按备份账号筛选");
                ComboBox conversations = all.OfType<ComboBox>().Single(c => c.AccessibleName == "按备份会话筛选");
                Set(form, "updating", true);
                accounts.Items.Add(new BackupAccount { account_id = "account-a", account_name = "合成账号 A（离线）" }); accounts.SelectedIndex = 0;
                conversations.Items.Add(new BackupConversation { id = "synthetic-room", name = "合成群聊" }); conversations.SelectedIndex = 0;
                Set(form, "updating", false);
                all.OfType<ComboBox>().Single(c => c.AccessibleName == "按收发方向筛选").SelectedIndex = 2;
                all.OfType<ComboBox>().Single(c => c.AccessibleName == "按附件类别筛选").SelectedIndex = 2;
                all.OfType<ComboBox>().Single(c => c.AccessibleName == "按备份状态筛选").SelectedIndex = 1;
                DateTime day = new DateTime(2026, 11, 27);
                foreach (DateTimePicker date in all.OfType<DateTimePicker>()) { date.Value = day; date.Checked = true; }
                var query = (Dictionary<string, object>)Call(form, "Request", "backup_query");
                var filter = (Dictionary<string, object>)query["filters"];
                Check((string)query["accountId"] == "account-a" && (string)filter["conversation_id"] == "synthetic-room", "offline query binds account and conversation");
                Check((string)filter["direction"] == "received" && (string)filter["kind"] == "photo" && (string)filter["status"] == "backed_up", "combined direction/type/state filters");
                Check((long)filter["from_time"] == new DateTimeOffset(day).ToUnixTimeSeconds() && (long)filter["to_time"] == new DateTimeOffset(day.AddDays(1)).ToUnixTimeSeconds() - 1, "inclusive local dates transmitted");
                Check((int)query["pageSize"] == 100, "bounded page request");
                var export = (Dictionary<string, object>)Call(form, "Request", "backup_export");
                var exportFilters = (Dictionary<string, object>)export["filters"];
                Check(filter.All(p => exportFilters.ContainsKey(p.Key) && Equals(exportFilters[p.Key], p.Value)), "CSV uses same filter mapping");
                string checkedAccount = null;
                form.CheckRequested += id => checkedAccount = id;
                Click(all.OfType<Button>().Single(c => c.AccessibleName == "立即检查和重试附件"));
                Check(checkedAccount == "account-a", "retry action targets selected account");
                BackupSettings proposal = null; form.SettingsRequested += value => proposal = value;
                all.OfType<TextBox>().Single(c => c.AccessibleName == "备份根目录").Text = "unfinished invalid edit";
                Click(all.OfType<Button>().Single(c => c.AccessibleName == "暂停或继续备份"));
                Check(proposal != null && !proposal.Enabled && proposal.Root == Settings().Root, "pause applies saved settings despite unfinished edits");
                var records = Enumerable.Range(1, 100).Select(index => new BackupRecord {
                    event_id = "synthetic-event-" + index, account_id = "account-a", account_name = "合成账号 A", conversation_id = "synthetic-room",
                    conversation_name = "合成群聊", sender_name = "测试发送者", recipient_name = "合成群聊", direction = "received",
                    timestamp = 1795740000, original_name = "合成示例 " + index + ".jpg", kind = "photo", quality = "complete-compressed", status = "backed_up",
                    relative_path = "合成账号/2026-11/合成群/照片/示例.jpg", size = 100, sha256 = new string('a', 64), backup_time = 1795740001
                }).ToList();
                form.PresentPage(new BackupPage { records = records, page = 1, page_size = 100, pages = 4000, total = 400000 });
                DataGridView grid = all.OfType<DataGridView>().Single();
                Button previous = all.OfType<Button>().Single(c => c.AccessibleName == "备份清单上一页");
                Button next = all.OfType<Button>().Single(c => c.AccessibleName == "备份清单下一页");
                Check(grid.Rows.Count == 100 && !previous.Enabled && next.Enabled, "large manifest renders single bounded page");
                Check(grid.Columns.Count == 10 && grid.Rows[0].Cells[3].Value.ToString() == "合成群聊", "ledger shows group recipient and provenance columns");
                Check(grid.Rows[0].Cells[8].Value.ToString() == "完整压缩图片", "compressed image not mislabelled camera original");
                form.PresentPage(new BackupPage { records = new List<BackupRecord> { new BackupRecord { event_id = "synthetic-unknown" } }, page = 4000, pages = 4000, total = 399901 });
                Check(grid.Rows.Count == 1 && previous.Enabled && !next.Enabled, "last page pagination accurate");
                Check(grid.Rows[0].Cells[2].Value.ToString() == "未知" && grid.Rows[0].Cells[5].Value.ToString() == "时间未知" && grid.Rows[0].Cells[6].Value.ToString() == "原名未提供", "unknown fields not fabricated");
                Check(grid.Rows[0].Cells[9].Value.ToString() == "状态未知", "unknown status never success");
                form.ShowSchedule(new[] { new BackupAccountStatus { AccountId = "account-a", Label = "合成账号", Detail = "账号离线，已存副本保留" } }, false, null);
                Check(all.OfType<TextBox>().Single(c => c.AccessibleName == "各账号备份进度").Text.Contains("账号离线"), "offline status shown while listing stored records");
                Check(((List<BackupWorker>)Get(form, "operations")).Count == 0, "offline synthetic UI performs no source or helper operations");
                int beforeRoot = (int)Get(form, "generation");
                BackupSettings changedRoot = Settings(); changedRoot.Root = Path.Combine(root, "other-backup");
                form.SetSettings(changedRoot);
                Check((int)Get(form, "generation") > beforeRoot && grid.Rows.Count == 0, "changed backup root invalidates requests and clears old ledger rows");
                Check(!all.OfType<Button>().Single(c => c.AccessibleName == "打开选中备份所在目录").Enabled, "changed root clears old file-operation target");
                string preview = Environment.GetEnvironmentVariable("WECHAT_BACKUP_TEST_PREVIEW");
                if (!String.IsNullOrEmpty(preview))
                {
                    form.SetSettings(Settings()); form.PresentPage(new BackupPage { records = records.Take(8).ToList(), page = 1, pages = 1, total = 8 });
                    form.Show(); Application.DoEvents();
                    using (Bitmap bitmap = new Bitmap(form.Width, form.Height))
                    { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size)); bitmap.Save(preview); }
                }
                form.StopAsync().GetAwaiter().GetResult();
                Check((bool)Get(form, "closing"), "form stop invalidates late operations");
            }
        }

        private static void TestCatalogProtocol()
        {
            BackupResponse response = new JavaScriptSerializer().Deserialize<BackupResponse>(
                "{\"type\":\"backup_catalog\",\"accounts\":[{\"account_id\":\"synthetic-account\",\"account_name\":\"合成账号\"}],"
                + "\"conversations\":[{\"account_id\":\"synthetic-account\",\"conversation_id\":\"synthetic-room\",\"conversation_name\":\"合成群聊\"}]}"
            );
            Check(response.conversations.Single().id == "synthetic-room" && response.conversations.Single().name == "合成群聊", "snake-case catalog fields map to UI conversation choices");
            Check(response.accounts.Single().account_id == response.conversations.Single().account_id, "offline catalog account ownership survives protocol");
        }

        private sealed class PendingOffline
        {
            public Dictionary<string, object> Request;
            public readonly TaskCompletionSource<BackupResponse> Completion = new TaskCompletionSource<BackupResponse>();
        }

        private static BackupResponse Page(string account, string eventId)
        {
            return new BackupResponse { page = new BackupPage { page = 1, pages = 1, total = 1, page_size = 100,
                records = new List<BackupRecord> { new BackupRecord { account_id = account, event_id = eventId,
                    direction = "received", kind = "file", status = "missing" } } } };
        }

        private static BackupResponse Catalog(string account)
        {
            return new BackupResponse { accounts = Accounts().Select(a => new BackupAccount { account_id = a.Id, account_name = a.Label }).ToList(),
                conversations = new List<BackupConversation> { new BackupConversation { account_id = account, id = "synthetic-room", name = "合成群" } } };
        }

        private static void Drain()
        { for (int i = 0; i < 4; i++) Application.DoEvents(); }

        private static void TestAsyncUi(string root)
        {
            var requests = new List<PendingOffline>();
            using (BackupForm form = new BackupForm(Settings(), request => {
                var pending = new PendingOffline { Request = request }; requests.Add(pending); return pending.Completion.Task;
            }))
            {
                form.SetLocalAccounts(Accounts());
                Control[] controls = Controls(form).ToArray();
                ComboBox accounts = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "按备份账号筛选");
                Set(form, "updating", true);
                foreach (AccountOption account in Accounts()) accounts.Items.Add(new BackupAccount { account_id = account.Id, account_name = account.Label });
                accounts.SelectedIndex = 0; Set(form, "updating", false);
                DataGridView grid = controls.OfType<DataGridView>().Single();
                Button verify = controls.OfType<Button>().Single(c => c.AccessibleName == "复查当前筛选的备份");
                Button export = controls.OfType<Button>().Single(c => c.AccessibleName == "导出当前筛选CSV");
                form.PresentPage(Page("account-a", "initial-a").page);
                Task oldA = (Task)Call(form, "LoadPage");
                Check(requests.Count == 1 && (string)requests[0].Request["accountId"] == "account-a", "async A query explicitly bound");
                accounts.SelectedIndex = 1;
                Check(grid.Rows.Count == 0 && requests.Count == 2 && (string)requests[1].Request["accountId"] == "account-b", "switch to B clears rows before catalog completes");
                accounts.SelectedIndex = 0;
                Check(requests.Count == 3 && (string)requests[2].Request["accountId"] == "account-a", "return to A creates new generation");
                requests[2].Completion.SetResult(Catalog("account-a")); Drain();
                Check(requests.Count == 4 && (string)requests[3].Request["action"] == "backup_query", "current catalog starts bounded page query");
                requests[3].Completion.SetResult(Page("account-a", "new-a")); Drain();
                Check(grid.Rows.Count == 1 && ((BackupRecord)grid.Rows[0].Tag).event_id == "new-a", "current A result displayed");
                requests[0].Completion.SetResult(Page("account-a", "stale-a")); Drain();
                requests[1].Completion.SetResult(Catalog("account-b")); Drain();
                Check(oldA.IsCompleted && requests.Count == 4 && ((BackupRecord)grid.Rows[0].Tag).event_id == "new-a", "old A page and B catalog rejected after A-B-A");
                Task oldRoot = (Task)Call(form, "LoadPage");
                BackupSettings changed = Settings(); changed.Root = Path.Combine(root, "new-root");
                form.SetSettings(changed);
                requests[4].Completion.SetResult(Page("account-a", "old-root-event")); Drain();
                Check(oldRoot.IsCompleted && grid.Rows.Count == 0, "old root query cannot refill new root view");
                Task newRoot = (Task)Call(form, "LoadPage");
                Check((string)requests[5].Request["backupRoot"] == changed.Root, "next page request uses new saved root");
                requests[5].Completion.SetResult(Page("account-a", "current-root-event")); Drain();
                Check(newRoot.IsCompleted && grid.Rows.Count == 1, "new root page displayed");

                Task operation = (Task)Call(form, "Operate", "backup_verify");
                Check(!verify.Enabled && !export.Enabled, "verify disables duplicate actions during operation");
                requests[6].Completion.SetResult(new BackupResponse()); Drain();
                Check(requests.Count == 8, "successful verify refreshes page");
                requests[7].Completion.SetResult(Page("account-a", "verified-event")); Drain();
                Check(operation.IsCompleted && verify.Enabled && export.Enabled, "successful operation restores controls after page generation changes");
                Label running = (Label)Get(form, "runningState"); string previousState = running.Text;
                Task staleOperation = (Task)Call(form, "Operate", "backup_verify");
                form.CancelOperations();
                requests[8].Completion.SetException(new ReaderException("DISK_FULL")); Drain();
                Check(staleOperation.IsCompleted && running.Text == previousState, "cancelled stale operation error cannot overwrite current view");
                Check(verify.Enabled && export.Enabled, "cancel restores operation controls");
                form.StopAsync().GetAwaiter().GetResult();
                Check(requests.All(p => p.Completion.Task.IsCompleted), "all synthetic async work completed without helper");
            }
        }
    }
}
