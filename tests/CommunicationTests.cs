using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WechatMentions
{
    // Every response, account and clock in this suite is synthetic. No reader is launched.
    internal static class CommunicationTests
    {
        private static int assertions;
        private static readonly DateTimeOffset SampleNow = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.FromHours(8));
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }
        private static void Equal<T>(T expected, T actual, string message)
        { Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " (expected " + expected + ", got " + actual + ")"); }
        private static void Drain() { for (int index = 0; index < 5; index++) Application.DoEvents(); }
        private static void Pump(int milliseconds)
        { Stopwatch watch = Stopwatch.StartNew(); do { Drain(); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < milliseconds); }
        private static void Until(Func<bool> predicate, string message)
        { Stopwatch watch = Stopwatch.StartNew(); while (!predicate() && watch.ElapsedMilliseconds < 3000) Pump(10); Check(predicate(), message); }
        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            { yield return child; foreach (Control nested in Descendants(child)) yield return nested; }
        }
        private static T Named<T>(Control parent, string name) where T : Control
        { return Descendants(parent).OfType<T>().Single(control => control.AccessibleName == name); }
        private static T Field<T>(object value, string name)
        { return (T)value.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(value); }

        private static CommunicationRecord Record(string id, long waitingSeconds, string name = null)
        {
            return new CommunicationRecord { conversationId = id, peerId = id, peerName = name ?? "合成联系人 " + id,
                pendingSince = SampleNow.ToUnixTimeSeconds() - waitingSeconds, lastIncomingAt = SampleNow.ToUnixTimeSeconds() - Math.Min(waitingSeconds, 60),
                state = "pending", reason = "" };
        }
        private static CommunicationResult Result(string account, params CommunicationRecord[] records)
        {
            return new CommunicationResult { accountId = account, accountName = "合成账号", sourcePid = 1,
                readAt = SampleNow.ToUnixTimeSeconds(), records = records.ToList(), failures = new List<CommunicationFailure>(),
                coverage = new CommunicationCoverage { complete = true, filesRead = 2, filesTotal = 2, scanned = 300, conversations = records.Length } };
        }

        private sealed class FakeWorker : ICommunicationWorker
        {
            internal readonly TaskCompletionSource<CommunicationResult> Completion = new TaskCompletionSource<CommunicationResult>();
            internal bool Cancelled;
            internal bool Disposed;
            internal string AccountId;
            internal Action<string> Progress;
            public Task<CommunicationResult> ReadAsync(AccountOption account, Action<string> progress)
            { AccountId = account.Id; Progress = progress; return Completion.Task; }
            public void Cancel() { Cancelled = true; }
            public void Dispose() { Disposed = true; }
        }

        private sealed class Fixture : IDisposable
        {
            internal readonly CommunicationForm Form;
            internal readonly List<FakeWorker> Requests = new List<FakeWorker>();
            internal DateTimeOffset Now = SampleNow;
            internal int ReadEvents;
            internal Fixture()
            {
                Form = new CommunicationForm(delegate {
                    var worker = new FakeWorker(); Requests.Add(worker); return worker;
                }, delegate { return Now; });
                Form.ReadRequested += delegate { Check(Form.IsReading, "read event observes foreground busy state"); ReadEvents++; };
                Form.ShowInTaskbar = false;
                Form.Opacity = 0;
                Form.SetLocalAccounts(new[] { Account("synthetic-a"), Account("synthetic-b") });
                Form.OpenFor("synthetic-a");
                Drain();
            }
            internal static AccountOption Account(string id)
            { return new AccountOption { Id = id, Folder = "synthetic-folder-" + id, Label = "用于测试账号隔离的合成账号 " + id }; }
            internal DataGridView Grid { get { return Named<DataGridView>(Form, "私聊待回复联系人列表"); } }
            internal ComboBox Accounts { get { return Named<ComboBox>(Form, "沟通助手微信账号"); } }
            internal TextBox Search { get { return Named<TextBox>(Form, "搜索沟通联系人"); } }
            internal ComboBox State { get { return Named<ComboBox>(Form, "沟通统计状态"); } }
            internal Button Refresh { get { return Named<Button>(Form, "读取或刷新沟通统计"); } }
            internal Button Cancel { get { return Named<Button>(Form, "取消沟通统计读取"); } }
            internal Label Status { get { return Named<Label>(Form, "沟通读取状态"); } }
            internal Label ReadTime { get { return Named<Label>(Form, "沟通最近成功统计时间"); } }
            internal Label Pages { get { return Named<Label>(Form, "沟通列表分页"); } }
            internal FakeWorker Read()
            {
                int before = Requests.Count;
                Refresh.PerformClick(); Drain();
                Equal(before + 1, Requests.Count, "explicit read creates one worker");
                return Requests.Last();
            }
            internal void Complete(FakeWorker worker, CommunicationResult result)
            { worker.Completion.SetResult(result); Drain(); Until(() => worker.Disposed, "completed worker is disposed"); }
            public void Dispose()
            {
                Task stopping = Form.StopAsync();
                foreach (FakeWorker worker in Requests.Where(value => !value.Completion.Task.IsCompleted))
                    worker.Completion.TrySetResult(Result(worker.AccountId));
                Until(() => stopping.IsCompleted, "StopAsync waits until pending fake work has cleaned up");
                stopping.GetAwaiter().GetResult();
                Form.AllowClose = true;
                Form.Close();
                Form.Dispose();
                Drain();
            }
        }

        private static void ModelTests()
        {
            long now = SampleNow.ToUnixTimeSeconds();
            var samples = new Dictionary<long, string> {
                { 0, "不足1分钟未回复" }, { 1, "不足1分钟未回复" }, { 59, "不足1分钟未回复" },
                { 60, "1分钟未回复" }, { 3599, "59分钟未回复" }, { 3600, "1个小时未回复" },
                { 86399, "23个小时未回复" }, { 86400, "1天0个小时未回复" },
                { 3 * 86400, "3天0个小时未回复" }, { 7 * 86400 + 10 * 3600 + 59 * 60, "7天10个小时未回复" }
            };
            foreach (var sample in samples)
            {
                Equal(sample.Value, CommunicationText.Duration(now - sample.Key, SampleNow), "duration boundary " + sample.Key);
                Equal(sample.Value, CommunicationText.Duration(now - sample.Key, SampleNow.ToUniversalTime()), "duration uses elapsed seconds regardless of local date");
            }
            Equal("时间需核实", CommunicationText.Duration(now + 1, SampleNow), "future time is not clamped into zero wait");
            Equal("时间需核实", CommunicationText.Duration(null, SampleNow), "missing start is uncertain");
            Equal("时间需核实", CommunicationText.Duration(-1, SampleNow), "negative timestamp is uncertain");
            Equal("时间需核实", CommunicationText.Duration(Int64.MaxValue, SampleNow), "oversized timestamp is uncertain without overflow");
            Equal("时间未知", CommunicationText.Time(null), "missing date display");
            Equal("时间未知", CommunicationText.Time(-1), "invalid date display");
            Check(CommunicationText.Time(now).EndsWith("00"), "known timestamp displays seconds");

            var recent = Record("recent", 3601, "测试 ALPHA");
            var older = Record("older", 7199, "测试 beta");
            var tieZ = Record("z", 10000, "同名");
            var tieA = Record("a", 10000, "同名");
            var week = Record("week", 7 * 86400 + 10 * 3600, "等待一周");
            var review = Record("review", 20000); review.state = "needs_review"; review.reason = "UNKNOWN_SEND_STATE";
            var future = Record("future", -60);
            var incomplete = Record("incomplete", 100); incomplete.pendingSince = null;
            var all = new[] { recent, older, tieZ, tieA, week, review, future, incomplete };
            var pending = CommunicationText.Filter(all, "", "pending", SampleNow);
            Equal("week,a,z,older,recent", String.Join(",", pending.Select(value => value.peerId)), "actual seconds, stable id ties and uncertainties separated");
            Equal(CommunicationText.Duration(recent.pendingSince, SampleNow), CommunicationText.Duration(older.pendingSince, SampleNow), "two rows round to same hour but exact order differs");
            Equal("recent", CommunicationText.Filter(all, " alpha ", "pending", SampleNow).Single().peerId, "trimmed case insensitive name search");
            Equal("recent", CommunicationText.Filter(all, "RECENT", "pending", SampleNow).Single().peerId, "stable peer id is searchable");
            Equal(2, CommunicationText.Filter(all, "同名", "pending", SampleNow).Count, "same displayed names remain distinct");
            Equal(3, CommunicationText.Filter(all, "", "needs_review", SampleNow).Count, "review contains upstream review, future and missing start");
            Equal(0, CommunicationText.Filter(all, "%_", "pending", SampleNow).Count, "special characters are literal search");
            Equal(0, CommunicationText.Filter(null, "", "pending", SampleNow).Count, "empty input is safe");
            var reversed = Record("reverse", 100); reversed.lastIncomingAt = reversed.pendingSince - 1;
            Equal("needs_review", CommunicationText.State(reversed, SampleNow), "incoming before start is uncertain");
            var outgoing = Record("outgoing", 100); outgoing.lastOutgoingAt = outgoing.pendingSince;
            Equal("needs_review", CommunicationText.State(outgoing, SampleNow), "same-second outgoing is not confidently pending");
            outgoing.lastOutgoingAt = outgoing.pendingSince - 1;
            Equal("pending", CommunicationText.State(outgoing, SampleNow), "older outgoing permits new round");
            outgoing.lastIncomingAt = now + 1;
            Equal("needs_review", CommunicationText.State(outgoing, SampleNow), "future latest incoming needs review");
            Check(CommunicationText.Reason(review, SampleNow).Contains("需核实"), "uncertainty has readable explanation");
            foreach (var reason in new Dictionary<string, string> { { "SAME_SECOND", "同一秒" }, { "IDENTITY_CONFLICT", "存在冲突" },
                { "TIME_INVALID", "时间异常" }, { "SENDER_UNKNOWN", "发送人尚未确认" }, { "MESSAGE_UNVERIFIED", "发送状态尚未确认" } })
            {
                review.pendingSince = null;
                review.reason = "COMMUNICATION_" + reason.Key;
                Check(CommunicationText.Reason(review, SampleNow).Contains(reason.Value), "backend-prefixed review reason remains specific: " + reason.Key);
                review.reason = reason.Key;
                Check(CommunicationText.Reason(review, SampleNow).Contains(reason.Value), "unprefixed review reason is compatible: " + reason.Key);
            }
            Check(CommunicationText.Name(new CommunicationRecord { peerId = "synthetic-id" }).Contains("名称未知"), "missing contact name retains stable identity");
            var partial = Result("synthetic-a"); partial.coverage.complete = false; partial.coverage.filesRead = 1;
            partial.coverage.unknownConversations = 2; partial.coverage.unknownMessages = 3; partial.coverage.conflicts = 4;
            partial.coverage.missingNames = 5;
            partial.coverage.limitReached = true; partial.failures.Add(new CommunicationFailure { code = "SHARD_READ_FAILED", shard = "synthetic.db" });
            string coverage = CommunicationText.Coverage(partial);
            foreach (string text in new[] { "部分结果", "1/2", "2 个会话", "3 条消息", "4 项身份冲突", "5 位联系人名称未取得", "上限", "1 项来源", "本机" })
                Check(coverage.Contains(text), "partial coverage exposes " + text);
        }

        private static void PagingAndSearchTests()
        {
            using (var f = new Fixture())
            {
                Equal(0, f.Requests.Count, "opening does not silently scan");
                Equal("尚未读取", f.Pages.Text, "unread is distinct from no pending contacts");
                var records = Enumerable.Range(0, 245).Select(index => Record("person-" + index.ToString("D4"), (300 - index) * 3600L,
                    "合成联系人 " + index.ToString("D4"))).ToList();
                var uncertain = Record("uncertain", 5000); uncertain.state = "needs_review"; uncertain.reason = "SAME_SECOND_UNCERTAIN";
                records.Add(uncertain);
                f.Complete(f.Read(), Result("synthetic-a", records.ToArray()));
                Equal(100, f.Grid.Rows.Count, "first page is bounded");
                Equal("1", (string)f.Grid.Rows[0].Cells[0].Value, "first rank");
                Equal("100", (string)f.Grid.Rows[99].Cells[0].Value, "end of first page rank");
                Check(f.Pages.Text.Contains("1 / 3") && f.Pages.Text.Contains("245"), "pagination excludes review state");
                Named<Button>(f.Form, "沟通列表下一页").PerformClick(); Drain();
                Equal("101", (string)f.Grid.Rows[0].Cells[0].Value, "second page rank continues exact full ranking");
                Named<Button>(f.Form, "沟通列表下一页").PerformClick(); Drain();
                Equal(45, f.Grid.Rows.Count, "last page count");
                Equal("245", (string)f.Grid.Rows[44].Cells[0].Value, "last rank");
                Check(!Named<Button>(f.Form, "沟通列表下一页").Enabled, "next disabled at end");
                f.Search.Text = "联系人 024"; Drain();
                Equal(5, f.Grid.Rows.Count, "search applies to all records before paging");
                Equal("1", (string)f.Grid.Rows[0].Cells[0].Value, "filtered ranking restarts");
                Check(f.Pages.Text.Contains("1 / 1"), "filter resets page");
                f.Search.Text = "not-a-contact"; Drain();
                Equal(0, f.Grid.Rows.Count, "no matching search has empty rows");
                Check(f.Pages.Text.Contains("没有匹配"), "empty filtered result distinguishes search miss");
                f.Search.Clear(); f.State.SelectedIndex = 1; Drain();
                Equal(1, f.Grid.Rows.Count, "review view is separate");
                Equal("—", (string)f.Grid.Rows[0].Cells[0].Value, "review has no normal TOP rank");
                Equal("需核实", (string)f.Grid.Rows[0].Cells[4].Value, "review does not display certain wait duration");
                Check(Named<Label>(f.Form, "沟通联系人统计依据").Text.Contains("同一秒"), "review detail explains source reason");
                Equal(1, f.ReadEvents, "search, paging and state changes do not scan");
                f.Accounts.SelectedIndex = 1; Drain();
                Equal(0, f.Grid.Rows.Count, "account switch immediately clears prior rows");
                Equal("", f.Search.Text, "account switch clears search");
                Equal(0, f.State.SelectedIndex, "account switch resets state");
                Check(f.ReadTime.Text.Contains("尚无"), "account switch clears last success");
                f.Complete(f.Read(), Result("synthetic-b"));
                Check(f.Pages.Text.Contains("未发现待回复"), "successful empty scan differs from unread");
                Check(f.ReadTime.Text.Contains("2026"), "successful empty scan retains scan time");
            }
        }

        private static void LifecycleTests()
        {
            using (var f = new Fixture())
            {
                FakeWorker firstA = f.Read();
                firstA.Progress("正在检查合成分库 1/2"); Drain();
                Check(f.Status.Text.Contains("合成分库"), "current progress displayed");
                f.Accounts.SelectedIndex = 1; Drain();
                Check(firstA.Cancelled, "switch cancels A request");
                FakeWorker firstB = f.Read();
                Equal("synthetic-b", firstB.AccountId, "worker receives selected stable account");
                f.Accounts.SelectedIndex = 0; Drain();
                Check(firstB.Cancelled, "switch cancels B request");
                FakeWorker newestA = f.Read();
                f.Complete(firstA, Result("synthetic-a", Record("late-a", 1000)));
                Equal(0, f.Grid.Rows.Count, "A to B to A rejects earlier A result");
                f.Complete(firstB, Result("synthetic-b", Record("late-b", 1000)));
                Equal(0, f.Grid.Rows.Count, "earlier B cannot appear under A");
                f.Complete(newestA, Result("synthetic-a", Record("current-a", 3500)));
                Equal("current-a", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "newest current A accepted");
                string scanTime = f.ReadTime.Text;
                FakeWorker cancelled = f.Read(); f.Cancel.PerformClick(); Drain();
                Check(cancelled.Cancelled && !f.Form.IsReading, "explicit cancellation invalidates request and clears busy state");
                Check(f.Status.Text.Contains("取消") && f.Status.Text.Contains("上次统计"), "cancel preserves old result with clear status");
                f.Complete(cancelled, Result("synthetic-a", Record("late-cancelled", 1000)));
                Equal("current-a", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "cancelled late result ignored");
                Equal(scanTime, f.ReadTime.Text, "cancel does not reset last success");
                string statusBefore = f.Status.Text; cancelled.Progress("此迟到进度不得显示"); Drain();
                Equal(statusBefore, f.Status.Text, "cancelled late progress ignored");
                FakeWorker failing = f.Read(); failing.Completion.SetException(new ReaderException("READ_FAILED")); Drain();
                Until(() => failing.Disposed, "failed worker disposed");
                Equal("current-a", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "same-account failure preserves previous data");
                Equal(scanTime, f.ReadTime.Text, "same-account failure preserves timestamp");
                Check(f.Status.Text.Contains("失败") && f.Status.Text.Contains("保留上次"), "failure is explicitly stale");
                FakeWorker wrongAccount = f.Read();
                f.Complete(wrongAccount, Result("synthetic-b", Record("wrong-account", 1000)));
                Equal(0, f.Grid.Rows.Count, "mismatched response invalidates previous account summary");
                Check(f.ReadTime.Text.Contains("尚无"), "identity invalidation clears old successful timestamp");
                Check(f.Status.Text.Contains("失败"), "mismatched account reports failure");
                foreach (string code in new[] { "ACCOUNT_CHANGED", "ACCOUNT_UNKNOWN", "ACCOUNT_SOURCE_AMBIGUOUS", "UNSUPPORTED_VERSION", "WECHAT_NOT_RUNNING", "PROCESS_UNAVAILABLE" })
                {
                    f.Complete(f.Read(), Result("synthetic-a", Record("current-a", 3500)));
                    FakeWorker invalidated = f.Read(); invalidated.Completion.SetException(new ReaderException(code)); Drain();
                    Until(() => invalidated.Disposed, "identity invalidation worker disposed: " + code);
                    Equal(0, f.Grid.Rows.Count, "identity invalidation clears old rows: " + code);
                    Check(f.ReadTime.Text.Contains("尚无") && f.Pages.Text.Contains("尚未读取"), "identity invalidation clears old timestamp and pagination: " + code);
                    Check(!f.Status.Text.Contains("保留上次"), "identity invalidation does not promise stale results: " + code);
                }
                f.Complete(f.Read(), Result("synthetic-a", Record("current-a", 3500)));
                FakeWorker hidden = f.Read(); f.Form.Hide(); Drain();
                Check(hidden.Cancelled, "hiding cancels current scan");
                Check(!Field<System.Windows.Forms.Timer>(f.Form, "elapsedTimer").Enabled, "hidden form stops elapsed timer");
                f.Complete(hidden, Result("synthetic-a", Record("late-hidden", 1000)));
                Equal("current-a", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "hidden response cannot replace data");
                int requestsBefore = f.Requests.Count;
                f.Form.OpenFor("synthetic-a"); Drain();
                Equal(requestsBefore, f.Requests.Count, "reopening shows cache without silently rescanning");
                Equal(scanTime, f.ReadTime.Text, "reopening retains old scan time");
                Check(Field<System.Windows.Forms.Timer>(f.Form, "elapsedTimer").Enabled, "reopening starts timer");
                FakeWorker removed = f.Read();
                f.Form.SetLocalAccounts(new[] { Fixture.Account("synthetic-b") }); Drain();
                Check(removed.Cancelled, "account catalog removal cancels old read");
                Equal("synthetic-b", f.Form.SelectedAccountId, "catalog falls back to available stable account");
                Equal(0, f.Grid.Rows.Count, "catalog replacement clears old account result");
                f.Complete(removed, Result("synthetic-a", Record("removed-a", 1000)));
                Equal(0, f.Grid.Rows.Count, "removed account result ignored");
                FakeWorker stopping = f.Read();
                Task stop = f.Form.StopAsync(); Drain();
                Check(stopping.Cancelled && !stop.IsCompleted, "StopAsync cancels then waits for cleanup");
                stopping.Completion.SetResult(Result("synthetic-b", Record("late-exit", 1000)));
                Until(() => stop.IsCompleted, "StopAsync completes after worker termination");
                stop.GetAwaiter().GetResult();
                Equal(0, f.Grid.Rows.Count, "exit late result not applied");
                Check(f.Requests.All(worker => worker.Disposed), "all completed and cancelled workers disposed");
            }
            using (var f = new Fixture())
            {
                FakeWorker failure = f.Read(); failure.Completion.SetException(new ReaderException("READ_FAILED")); Drain();
                Until(() => failure.Disposed, "initial failure worker disposed");
                Check(f.Status.Text.Contains("尚未取得"), "initial failure does not claim successful empty result");
                Check(f.ReadTime.Text.Contains("尚无"), "initial failure has no successful scan date");
                f.Form.SetLocalAccounts(new AccountOption[0]); Drain();
                Check(!f.Refresh.Enabled, "no account disables reader");
            }
        }

        private static void ClockTests()
        {
            using (var f = new Fixture())
            {
                f.Complete(f.Read(), Result("synthetic-a", Record("clock", 3599)));
                Equal("59分钟未回复", (string)f.Grid.Rows[0].Cells[4].Value, "initial fixed-clock duration");
                string scanTime = f.ReadTime.Text;
                var timer = Field<System.Windows.Forms.Timer>(f.Form, "elapsedTimer");
                Equal(60000, timer.Interval, "visible timer cadence is one minute");
                f.Now = SampleNow.AddSeconds(1);
                typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(timer, new object[] { EventArgs.Empty }); Drain();
                Equal("1个小时未回复", (string)f.Grid.Rows[0].Cells[4].Value, "actual timer callback updates hour boundary");
                f.Now = SampleNow.AddSeconds(86400 - 3599);
                f.Form.RefreshElapsed(); Drain();
                Equal("1天0个小时未回复", (string)f.Grid.Rows[0].Cells[4].Value, "day boundary keeps zero hours");
                Equal(scanTime, f.ReadTime.Text, "elapsed timer does not claim a new successful scan");
                f.Form.Hide(); Drain(); f.Now = SampleNow.AddDays(3);
                f.Form.RefreshElapsed(); Drain();
                Equal("1天0个小时未回复", (string)f.Grid.Rows[0].Cells[4].Value, "hidden refresh skips rows");
                f.Form.OpenFor("synthetic-a"); Drain();
                Equal("3天0个小时未回复", (string)f.Grid.Rows[0].Cells[4].Value, "reopening immediately recomputes elapsed time");
                f.Now = SampleNow.AddDays(7).AddHours(10).AddMinutes(1);
                typeof(CommunicationForm).GetMethod("HandlePowerModeChanged", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(f.Form, new object[] { null, new PowerModeChangedEventArgs(PowerModes.Resume) }); Drain();
                Equal("7天11个小时未回复", (string)f.Grid.Rows[0].Cells[4].Value, "resume event immediately refreshes hours");
                Equal(scanTime, f.ReadTime.Text, "resume retains data scan timestamp");
                Equal(1, f.Requests.Count, "time changes never launch another worker");
                f.Now = SampleNow.AddHours(-2); f.Form.RefreshElapsed(); Drain();
                Equal(0, f.Grid.Rows.Count, "backwards clock moves future records out of normal TOP");
                f.State.SelectedIndex = 1; Drain();
                Equal(1, f.Grid.Rows.Count, "future record remains available in review view");
                Equal("需核实", (string)f.Grid.Rows[0].Cells[4].Value, "future record does not display negative wait");
            }
        }

        private static void TimerSelectionTests()
        {
            using (var f = new Fixture())
            {
                f.Complete(f.Read(), Result("synthetic-a", Enumerable.Range(0, 245)
                    .Select(index => Record("selection-" + index.ToString("D3"), 300000 - index * 60)).ToArray()));
                Named<Button>(f.Form, "沟通列表下一页").PerformClick(); Drain();
                f.Grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                foreach (DataGridViewColumn column in f.Grid.Columns) column.Width = 500;
                f.Grid.CurrentCell = f.Grid.Rows[35].Cells[3];
                f.Grid.FirstDisplayedScrollingRowIndex = 30;
                f.Grid.HorizontalScrollingOffset = 650;
                Drain();
                var rows = f.Grid.Rows.Cast<DataGridViewRow>().ToArray();
                DataGridViewCell cell = f.Grid.CurrentCell;
                int first = f.Grid.FirstDisplayedScrollingRowIndex;
                int horizontal = f.Grid.HorizontalScrollingOffset;
                string pageText = f.Pages.Text, scanTime = f.ReadTime.Text;
                string duration = (string)f.Grid.Rows[0].Cells[4].Value;
                int removed = 0, added = 0, selectionChanges = 0;
                f.Grid.RowsRemoved += delegate { removed++; };
                f.Grid.RowsAdded += delegate { added++; };
                f.Grid.SelectionChanged += delegate { selectionChanges++; };
                f.Now = f.Now.AddHours(1);
                var timer = Field<System.Windows.Forms.Timer>(f.Form, "elapsedTimer");
                typeof(System.Windows.Forms.Timer).GetMethod("OnTick", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(timer, new object[] { EventArgs.Empty }); Drain();
                Check(Object.ReferenceEquals(cell, f.Grid.CurrentCell), "timer retains exact selected cell object for copying");
                Check(rows.SequenceEqual(f.Grid.Rows.Cast<DataGridViewRow>()), "timer retains all current row objects");
                Equal(0, removed, "timer does not clear stable rows");
                Equal(0, added, "timer does not rebuild stable rows");
                Equal(0, selectionChanges, "timer does not disturb current selection");
                Equal(3, f.Grid.CurrentCell.ColumnIndex, "timer preserves the selected text column");
                Equal(first, f.Grid.FirstDisplayedScrollingRowIndex, "timer preserves vertical scroll");
                Equal(horizontal, f.Grid.HorizontalScrollingOffset, "timer preserves horizontal scroll");
                Equal(pageText, f.Pages.Text, "timer preserves current page");
                Equal(scanTime, f.ReadTime.Text, "timer keeps true reader timestamp");
                Check(duration != (string)f.Grid.Rows[0].Cells[4].Value, "timer still updates visible elapsed values");
                Check(f.Grid.CurrentRow.Selected, "selected row remains selected after elapsed update");
                Equal(1, f.Requests.Count, "timer selection preservation never re-reads messages");
                Check(f.Grid.ContextMenuStrip != null, "communication grid has shared copy menu");
                Equal("复制联系人名称", f.Grid.ContextMenuStrip.Items[0].Text, "contact-name copy is the primary grid action");
                Check(f.Status.ContextMenuStrip != null && f.ReadTime.ContextMenuStrip != null && f.Pages.ContextMenuStrip != null,
                    "status, timestamps and pagination have selectable copy menus");
                Check(f.Accounts.ContextMenuStrip != null && f.State.ContextMenuStrip != null,
                    "account and state selectors have text copy menus");
            }
            using (var f = new Fixture())
            {
                var records = Enumerable.Range(0, 120).Select(index => {
                    CommunicationRecord record = Record("review-" + index.ToString("D3"), 172800 - index * 60);
                    record.state = "needs_review"; record.reason = "COMMUNICATION_SAME_SECOND";
                    return record;
                }).ToList();
                CommunicationRecord future = Record("future-incoming", 259200);
                future.lastIncomingAt = SampleNow.ToUnixTimeSeconds() + 30;
                records.Add(future);
                f.Complete(f.Read(), Result("synthetic-a", records.ToArray()));
                f.State.SelectedIndex = 1; Drain();
                Equal(100, f.Grid.Rows.Count, "review fixture begins with a full page");
                Equal("future-incoming", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "future message starts in review view");
                f.Grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                foreach (DataGridViewColumn column in f.Grid.Columns) column.Width = 500;
                f.Grid.CurrentCell = f.Grid.Rows[35].Cells[2];
                f.Grid.FirstDisplayedScrollingRowIndex = 30;
                f.Grid.HorizontalScrollingOffset = 500; Drain();
                DataGridViewCell oldCell = f.Grid.CurrentCell;
                string selected = ((CommunicationRecord)f.Grid.CurrentRow.Tag).conversationId;
                string top = ((CommunicationRecord)f.Grid.Rows[f.Grid.FirstDisplayedScrollingRowIndex].Tag).conversationId;
                int horizontal = f.Grid.HorizontalScrollingOffset;
                f.Now = SampleNow.AddMinutes(1); f.Form.RefreshElapsed(); Drain();
                Check(!Object.ReferenceEquals(oldCell, f.Grid.CurrentCell), "changed review membership rerenders its page");
                Equal(selected, ((CommunicationRecord)f.Grid.CurrentRow.Tag).conversationId, "rerender keeps selected contact after earlier row disappears");
                Equal(2, f.Grid.CurrentCell.ColumnIndex, "rerender keeps selected text column");
                Equal(top, ((CommunicationRecord)f.Grid.Rows[f.Grid.FirstDisplayedScrollingRowIndex].Tag).conversationId,
                    "rerender keeps first visible contact as row indexes shift");
                Equal(horizontal, f.Grid.HorizontalScrollingOffset, "rerender preserves horizontal scroll");
                Check(f.Grid.CurrentRow.Selected, "rerender preserves row selection");
                Check(f.Pages.Text.Contains("120"), "review total updates after clock makes an item certain");
                Equal("review-000", ((CommunicationRecord)f.Grid.Rows[0].Tag).peerId, "future item correctly leaves review after time catches up");
                Equal(1, f.Requests.Count, "state reevaluation does not start another reader");
            }
        }

        private static void Reach(Control control)
        {
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
            { var scroll = parent as ScrollableControl; if (scroll != null && scroll.AutoScroll) scroll.ScrollControlIntoView(control); }
            Drain();
        }

        private static void LayoutFits(CommunicationForm form, string context)
        {
            foreach (Button button in Descendants(form).OfType<Button>())
            {
                Reach(button);
                Size text = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                Check(button.ClientSize.Width >= text.Width && button.ClientSize.Height >= text.Height, context + " button text fits: " + button.Text);
                Rectangle visible = button.RectangleToScreen(button.ClientRectangle);
                for (Control parent = button.Parent; parent != null; parent = parent.Parent)
                    Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(visible), context + " button can be reached: " + button.Text);
            }
            foreach (Label label in Descendants(form).OfType<Label>().Where(value => !String.IsNullOrEmpty(value.Text)))
            {
                Reach(label);
                Size text = TextRenderer.MeasureText(label.Text, label.Font, new Size(Math.Max(1, label.ClientSize.Width), Int32.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                Check(label.ClientSize.Height >= text.Height, context + " label wraps without clipping: " + label.AccessibleName + " " + label.ClientSize + " / " + text);
            }
            foreach (ComboBox combo in Descendants(form).OfType<ComboBox>())
            {
                Reach(combo);
                Check(combo.ClientSize.Height >= combo.Font.Height, context + " combo height fits");
            }
            DataGridView grid = Named<DataGridView>(form, "私聊待回复联系人列表");
            Check(grid.ClientSize.Height > grid.ColumnHeadersHeight + grid.RowTemplate.Height, context + " grid retains visible data area");
            foreach (DataGridViewColumn column in grid.Columns)
                Check(column.Resizable != DataGridViewTriState.False, context + " each column remains draggable");
        }

        private static void SaveLayout(Form form, string name)
        {
            foreach (ScrollableControl scroll in Descendants(form).OfType<ScrollableControl>().Where(control => control.AutoScroll))
                scroll.AutoScrollPosition = Point.Empty;
            Drain();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name + ".png");
            using (var bitmap = new Bitmap(form.Width, form.Height))
            { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size)); bitmap.Save(path, System.Drawing.Imaging.ImageFormat.Png); }
            Console.WriteLine("Synthetic layout image: " + path);
        }

        private static void HistoryEntryTests(bool screenshots)
        {
            using (var form = new HistoryForm())
            {
                form.Opacity = 0; form.ShowInTaskbar = false; form.AllowClose = true;
                form.SetAccounts(new List<AccountOption> { Fixture.Account("synthetic-a") }, "synthetic-a");
                int backups = 0, communications = 0;
                form.BackupRequested += delegate { backups++; };
                form.CommunicationRequested += delegate { communications++; };
                form.Show(); Drain();
                var backup = Named<Button>(form, "文件与照片备份");
                var communication = Named<Button>(form, "沟通助手");
                foreach (bool minimum in new[] { false, true })
                {
                    if (minimum) { form.Size = form.MinimumSize; Drain(); }
                    string context = minimum ? "minimum history entry" : "default history entry";
                    Equal(backup.Parent, communication.Parent, context + " buttons share same adjacent flow");
                    Check(backup.Right <= communication.Left && backup.Top == communication.Top, context + " communication follows backup on same line");
                    foreach (Button button in new[] { backup, communication })
                    {
                        Size text = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                        Check(button.Visible && button.Enabled, context + " button visible and enabled: " + button.Text);
                        Check(button.ClientSize.Width >= text.Width && button.ClientSize.Height >= text.Height, context + " text fits: " + button.Text);
                        Rectangle bounds = button.RectangleToScreen(button.ClientRectangle);
                        for (Control parent = button.Parent; parent != null; parent = parent.Parent)
                            Check(parent.RectangleToScreen(parent.ClientRectangle).Contains(bounds), context + " button not clipped: " + button.Text);
                    }
                    int oldBackups = backups, oldCommunications = communications;
                    communication.PerformClick(); Drain();
                    Equal(oldCommunications + 1, communications, context + " communication click routed");
                    Equal(oldBackups, backups, context + " communication leaves backup event untouched");
                    backup.PerformClick(); Drain();
                    Equal(oldBackups + 1, backups, context + " existing backup click routed");
                    Equal(oldCommunications + 1, communications, context + " backup leaves communication event untouched");
                    if (screenshots) SaveLayout(form, minimum ? "history-entry-minimum" : "history-entry-default");
                }
                form.Close();
            }
        }

        private static void LayoutTests(bool preview, bool screenshots)
        {
            using (var f = new Fixture())
            {
                var result = Result("synthetic-a", Enumerable.Range(0, 130).Select(index => Record("layout-" + index,
                    7 * 86400 + 10 * 3600 + index, "用于检验长备注名称和高DPI显示的合成联系人 " + index)).ToArray());
                result.coverage.complete = false; result.coverage.unknownMessages = 3; result.coverage.unknownConversations = 2;
                result.coverage.conflicts = 1; result.coverage.limitReached = true;
                result.coverage.missingNames = 4;
                f.Complete(f.Read(), result);
                Equal(5, f.Grid.Columns.Count, "exactly five summary columns");
                foreach (string heading in new[] { "排名", "联系人", "本轮等待开始（本机）", "对方最近来信（本机）", "未回复时长" })
                    Check(f.Grid.Columns.Cast<DataGridViewColumn>().Any(column => column.HeaderText == heading), "expected column " + heading);
                LayoutFits(f.Form, "initial");
                if (screenshots) SaveLayout(f.Form, "communication-layout-default");
                int before = f.Grid.Columns[1].Width;
                f.Grid.Columns[1].Width = before + 90; Drain();
                Check(f.Grid.Columns[1].Width >= before + 60, "column drag equivalent changes width");
                f.Form.Size = f.Form.MinimumSize; Drain();
                LayoutFits(f.Form, "minimum window");
                if (screenshots) SaveLayout(f.Form, "communication-layout-minimum");
                var split = Named<SplitContainer>(f.Form, "统计信息与联系人列表分隔条");
                int distance = split.SplitterDistance;
                split.SplitterDistance = split.Panel1MinSize; Drain();
                Check(split.SplitterDistance <= distance, "upper region can be resized");
                Reach(f.Refresh);
                Check(f.Refresh.Enabled, "read remains reachable in scrollable compact header");
                typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(f.Form, new object[] { new KeyEventArgs(Keys.Control | Keys.F) }); Drain();
                Check(f.Search.Focused, "Ctrl+F focuses contact search");
                Check(f.Search.TabStop && f.Accounts.TabStop && f.State.TabStop && f.Refresh.TabStop, "main actions support keyboard tab navigation");
                using (Graphics graphics = f.Form.CreateGraphics())
                    Console.WriteLine("Communication layout DPI: " + graphics.DpiX + " x " + graphics.DpiY);
                if (preview)
                {
                    f.Form.Opacity = 1; f.Form.ShowInTaskbar = true;
                    f.Form.Size = new Size(1600, 1050);
                    f.Form.Text = "沟通助手布局预览 · 仅合成数据";
                    f.Form.AllowClose = true;
                    Application.Run(f.Form);
                }
            }
        }

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ModelTests();
            PagingAndSearchTests();
            LifecycleTests();
            ClockTests();
            TimerSelectionTests();
            LayoutTests(args.Contains("--preview"), args.Contains("--screenshots"));
            HistoryEntryTests(args.Contains("--screenshots"));
            Console.WriteLine("Communication tests passed: " + assertions + " assertions");
        }
    }
}
