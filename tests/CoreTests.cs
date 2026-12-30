using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class CoreTests
    {
        private static int assertions;
        private static void Assert(bool condition, string name)
        {
            assertions++;
            if (!condition) throw new Exception("FAILED: " + name);
        }

        [STAThread]
        public static int Main()
        {
            string testRoot = Path.Combine(Path.GetTempPath(), "WechatMentionsTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(testRoot);
            try
            {
                Assert(DisplayPolicy.Clamp(new Point(5000, 5000), new Size(66,66), new Rectangle(0,0,1920,1040)) == new Point(1854,974), "offscreen restore");
                Assert(DisplayPolicy.Clamp(new Point(-3000,-900), new Size(66,66), new Rectangle(-1920,0,1920,1040)) == new Point(-1920,0), "negative monitor origin");
                Assert(DisplayPolicy.Clamp(new Point(10,10), new Size(100,100), new Rectangle(0,0,50,50)) == new Point(0,0), "small screen bounds");
                SourceStatus unknown = SourceStatus.Unavailable("4.2.0.53", true);
                Assert(unknown.State == "idle" && unknown.Coverage == "未验证" && unknown.LastSuccess == "尚无", "not-yet-read has no false zero or coverage");
                Assert(SourceStatus.Unavailable(null, false).Detail.Contains("未检测到"), "not running explained");
                TestHistoryFilter();
                TestWorkerProtocol();
                TestAccountSourceStamp(testRoot);
                Application.EnableVisualStyles();
                TestIdentityInvalidation(testRoot);
                using (HistoryForm form = new HistoryForm())
                {
                    form.SetStatus(unknown);
                    var controls = Descendants(form).ToArray();
                    Assert(controls.OfType<ComboBox>().All(c => !c.Enabled), "group filter unavailable");
                    Assert(controls.OfType<DateTimePicker>().All(c => !c.Enabled), "date filters unavailable");
                    Assert(controls.OfType<CheckBox>().All(c => !c.Enabled), "all-mention filter unavailable");
                    Assert(!controls.Any(c => c.Text.Contains("0条") || c.Text.Contains("查看原消息")), "no empty-result or locator claim");
                    Assert(controls.Any(c => c.Text == "4.2.0.53"), "client version shown");
                    int refreshed = 0;
                    form.RefreshRequested += delegate { refreshed++; };
                    Button refresh = controls.OfType<Button>().Single(c => c.AccessibleName == "读取或刷新历史提及");
                    unknown.IsRefreshing = true;
                    form.SetStatus(unknown);
                    Assert(!refresh.Enabled, "refresh busy guard");
                    unknown.IsRefreshing = false;
                    form.SetStatus(unknown);
                    Assert(refresh.Enabled, "refresh re-enabled");
                    Click(refresh);
                    Assert(refreshed == 1, "refresh event wired");
                    TestHistoryUi(form);
                }
                TestAccountSelectionUi();
                TestSelectionGeneration();
                TestQueuedAccountCancellation();
                Console.WriteLine("PASS: " + assertions + " assertions (window bounds, history filters, pagination, partial/unavailable UI, account clearing).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error.Message); return 1; }
            finally
            {
                // Only our uniquely named temporary test directory is removed.
                Directory.Delete(testRoot, true);
            }
        }

        private static HistoryRecord Record(string id, string group, DateTime time, string type)
        {
            return new HistoryRecord {
                Id = id, GroupId = group, GroupName = group == "group-a" ? "测试群 A" : "测试群 B",
                SenderId = "sender-1", SenderName = "测试发送人", Body = "合成测试正文 " + id,
                MentionType = type, Timestamp = new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Local)).ToUnixTimeSeconds()
            };
        }

        private static void TestHistoryFilter()
        {
            DateTime day = new DateTime(2026, 10, 10);
            List<HistoryRecord> rows = new List<HistoryRecord> {
                Record("before", "group-a", day.AddSeconds(-1), "direct"),
                Record("start", "group-a", day, "direct"),
                Record("end", "group-a", day.AddDays(1).AddSeconds(-1), "direct"),
                Record("after", "group-a", day.AddDays(1), "direct"),
                Record("everyone", "group-a", day.AddHours(3), "all"),
                Record("both", "group-a", day.AddHours(4), "direct+all"),
                Record("other-group", "group-b", day.AddHours(5), "direct"),
                Record("unknown", "group-a", day.AddHours(6), "unknown"),
                Record("text-only", "group-a", day.AddHours(7), "text")
            };
            List<HistoryRecord> direct = HistoryFilter.Filter(rows, null, null, null, false);
            Assert(direct.Count == 6, "default includes direct and direct+all only");
            Assert(!direct.Any(r => r.Id == "everyone" || r.Id == "unknown" || r.Id == "text-only"), "unconfirmed and all excluded by default");
            Assert(HistoryFilter.Filter(rows, null, null, null, true).Count == 7, "all option adds only confirmed all");
            Assert(HistoryFilter.Filter(rows, null, null, null, true).Count(r => r.Id == "both") == 1, "direct+all appears once");
            List<HistoryRecord> oneDay = HistoryFilter.Filter(rows, "group-a", day, day, false);
            Assert(oneDay.Select(r => r.Id).SequenceEqual(new[] { "end", "both", "start" }), "group and inclusive local date bounds");
            Assert(HistoryFilter.Filter(rows, "group-b", null, null, true).Single().Id == "other-group", "stable group ID filters separately");
            Assert(HistoryFilter.Filter(rows, "missing", null, null, true).Count == 0, "unknown group matches none");
            Assert(HistoryFilter.Filter(rows, null, day.AddDays(1), day, true).Count == 0, "inverted date bounds match none");
            HistoryRecord a = Record("a", "group-a", day, "direct");
            HistoryRecord b = Record("b", "group-a", day, "direct");
            HistoryRecord c = Record("a", "group-b", day, "direct");
            a.Body = b.Body = c.Body = "相同时间与相同正文的独立消息";
            List<HistoryRecord> same = new List<HistoryRecord> { c, b, a };
            List<HistoryRecord> sorted = HistoryFilter.Filter(same, null, null, null, false);
            Assert(sorted.Count == 3, "distinct real messages never merge by time/body");
            Assert(sorted[0] == a && sorted[1] == b && sorted[2] == c, "stable tie order uses group then message ID");
            same.Reverse();
            Assert(HistoryFilter.Filter(same, null, null, null, false).SequenceEqual(sorted), "stable ordering independent of source enumeration");
        }

        private static void TestWorkerProtocol()
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            Type eventType = typeof(HistoryWorker).GetNestedType("WorkerEvent", BindingFlags.NonPublic);
            MethodInfo convert = typeof(HistoryWorker).GetMethod("ConvertResult", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo progress = typeof(HistoryWorker).GetMethod("ProgressStatus", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(eventType != null && convert != null && progress != null, "worker protocol reflection targets present");
            string json = "{\"type\":\"result\",\"data\":{\"accountId\":\"synthetic-account\",\"sourcePid\":123,\"records\":[{\"id\":\"message-1\",\"groupId\":\"group-a\",\"groupName\":\"测试群\",\"senderId\":\"sender\",\"senderName\":\"测试发送人\",\"body\":\"合成正文 @我\",\"mentionType\":\"direct+all\",\"timestamp\":1790812800}],\"groups\":[\"group-a\"],\"failures\":[],\"counts\":{\"direct\":1,\"all\":1,\"scanned\":12,\"unknown\":0},\"spanMin\":1790812800,\"spanMax\":1790812800,\"complete\":true,\"filesRead\":1,\"filesTotal\":2,\"readAt\":\"2026-10-01 09:00:00\"}}";
            object message = serializer.Deserialize(json, eventType);
            object data = eventType.GetProperty("data").GetValue(message, null);
            HistoryResult result = (HistoryResult)convert.Invoke(null, new[] { data });
            Assert(result.AccountId == "synthetic-account" && result.SourcePid == 123, "private nested worker DTO deserializes on Framework");
            Assert(result.Records.Count == 1 && result.Records[0].Body == "合成正文 @我" && result.Records[0].MentionType == "direct+all", "unicode records and mention type survive protocol");
            Assert(result.Coverage.Contains("1/2") && result.Coverage.Contains("不保证连续"), "worker coverage includes actual files and gap caveat");
            Assert(result.LastSuccess == "2026-10-01 09:00:00" && result.DirectCount == 1, "worker metadata retained");
            Assert(!result.Complete, "incomplete file count overrides helper complete flag");
            object unknown = serializer.Deserialize(json.Replace("\"unknown\":0", "\"unknown\":3"), eventType);
            HistoryResult partial = (HistoryResult)convert.Invoke(null, new[] { eventType.GetProperty("data").GetValue(unknown, null) });
            Assert(!partial.Complete && partial.UnknownCount == 3 && partial.ReadState == "partial", "file coverage failure remains visible with unknown mention evidence");
            object update = serializer.Deserialize("{\"type\":\"progress\",\"stage\":\"snapshot\",\"current\":2,\"total\":3}", eventType);
            SourceStatus state = (SourceStatus)progress.Invoke(null, new[] { update, "4.2.0.53" });
            Assert(state.IsRefreshing && state.State == "reading" && state.Detail.Contains("2 / 3"), "worker progress marshals stage and counts");
            object invalid = serializer.Deserialize("{\"type\":\"result\",\"data\":{\"accountId\":\"\",\"records\":[],\"counts\":{}}}", eventType);
            bool rejected = false;
            try { convert.Invoke(null, new[] { eventType.GetProperty("data").GetValue(invalid, null) }); }
            catch (TargetInvocationException error) { rejected = error.InnerException is ReaderException && ((ReaderException)error.InnerException).Code == "INVALID_RESULT"; }
            Assert(rejected, "worker rejects unknown account result");
            Assert(!HistoryWorker.ErrorText("private body password=example").Contains("password"), "unexpected error code cannot leak arbitrary content");
            Assert(HistoryWorker.ErrorText("CANCELLED").Contains("取消"), "cancel message is explicit");
            Assert(HistoryWorker.IsVerifiedVersion("4.2.0.53") && HistoryWorker.IsVerifiedVersion("4.2.1.56") && HistoryWorker.IsVerifiedVersion("4.2.1.57"), "verified WeChat versions recorded");
            Assert(!HistoryWorker.IsVerifiedVersion("4.2.2.10"), "future unverified version not marked verified");
            Assert(HistoryWorker.IsSupportedVersion("4.2.0.53") && HistoryWorker.IsSupportedVersion("4.2.1.57") && HistoryWorker.IsSupportedVersion("4.2.2.10") && HistoryWorker.IsSupportedVersion("5.0.0.1"), "WeChat 4.x+ versions allowed for compatibility attempt");
            Assert(!HistoryWorker.IsSupportedVersion("3.9.10.27") && !HistoryWorker.IsSupportedVersion("0.0.0.0") && !HistoryWorker.IsSupportedVersion("../4.2.1.57") && !HistoryWorker.IsSupportedVersion("") && !HistoryWorker.IsSupportedVersion(null), "legacy 3.x and malformed versions rejected");
            Assert(HistoryWorker.ErrorText("UNSUPPORTED_VERSION").Contains("4.x") && HistoryWorker.ErrorText("UNSUPPORTED_VERSION").Contains("4.2.1.57"), "unsupported version error explains 4.x compatibility and verified versions");
            object unverifiedMsg = serializer.Deserialize(json.Replace("\"readAt\":\"2026-10-01 09:00:00\"", "\"readAt\":\"2026-10-01 09:00:00\",\"sourceVersion\":\"4.2.2.10\""), eventType);
            HistoryResult unverifiedResult = (HistoryResult)convert.Invoke(null, new[] { eventType.GetProperty("data").GetValue(unverifiedMsg, null) });
            Assert(unverifiedResult.ReadDetails.Contains("4.2.2.10") && unverifiedResult.ReadDetails.Contains("尚未专门验证"), "unverified 4.x version adds transparent note in read details");
            object verifiedMsg = serializer.Deserialize(json.Replace("\"readAt\":\"2026-10-01 09:00:00\"", "\"readAt\":\"2026-10-01 09:00:00\",\"sourceVersion\":\"4.2.1.57\""), eventType);
            HistoryResult verifiedResult = (HistoryResult)convert.Invoke(null, new[] { eventType.GetProperty("data").GetValue(verifiedMsg, null) });
            Assert(!verifiedResult.ReadDetails.Contains("尚未专门验证"), "verified version omits unverified compatibility note");
            using (HistoryWorker worker = new HistoryWorker()) { worker.Cancel(); worker.Cancel(); }
            Assert(true, "worker cancellation idempotent before process launch");
        }

        private static void TestAccountSourceStamp(string testRoot)
        {
            string root = Path.Combine(testRoot, "explicit-account-root");
            string folder = Path.Combine(root, "synthetic-account-folder");
            string messageDir = Path.Combine(folder, "db_storage", "message");
            string configDir = Path.Combine(root, "all_users", "config");
            Directory.CreateDirectory(messageDir);
            Directory.CreateDirectory(configDir);
            File.WriteAllText(Path.Combine(configDir, "global_config"), "synthetic-global-account-a");
            File.WriteAllText(Path.Combine(configDir, "global_config.crc"), "synthetic-global-crc");
            string message = Path.Combine(messageDir, "message_0.db");
            byte[] bytes = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(message, bytes);
            ReaderSource source = new ReaderSource { Root = root, AccountFolder = folder, AccountId = "synthetic-account-a" };
            string initial = HistoryWorker.SourceStamp(source);
            Assert(initial != null, "explicit account source stamp reads synthetic first 16 bytes");
            File.WriteAllText(Path.Combine(configDir, "global_config"), "synthetic-global-account-b-with-new-length");
            Assert(HistoryWorker.SourceStamp(source) == initial, "global last-login changes do not invalidate explicitly selected account");
            bytes[40] ^= 0x3f;
            File.WriteAllBytes(message, bytes);
            Assert(HistoryWorker.SourceStamp(source) == initial, "ordinary message content changes preserve account source identity");
            bytes[0] ^= 0x7f;
            File.WriteAllBytes(message, bytes);
            string changedSalt = HistoryWorker.SourceStamp(source);
            Assert(changedSalt != null && changedSalt != initial, "first database salt change invalidates prior source stamp");
            File.WriteAllBytes(message, new byte[12]);
            Assert(HistoryWorker.SourceStamp(source) == null, "short database header fails closed");
            File.WriteAllBytes(message, bytes);
            string moved = folder + "-moved";
            Directory.Move(folder, moved);
            Assert(HistoryWorker.SourceStamp(source) == null, "missing selected account directory invalidates source");
            Directory.Move(moved, folder);
            string outside = Path.Combine(testRoot, "outside-account-folder");
            Directory.CreateDirectory(Path.Combine(outside, "db_storage", "message"));
            File.WriteAllBytes(Path.Combine(outside, "db_storage", "message", "message_0.db"), bytes);
            Assert(HistoryWorker.SourceStamp(new ReaderSource { Root = root, AccountFolder = outside, AccountId = "synthetic-account-a" }) == null, "account folder outside declared data root rejected");
            string nested = Path.Combine(folder, "nested-account");
            Directory.CreateDirectory(Path.Combine(nested, "db_storage", "message"));
            File.WriteAllBytes(Path.Combine(nested, "db_storage", "message", "message_0.db"), bytes);
            Assert(HistoryWorker.SourceStamp(new ReaderSource { Root = root, AccountFolder = nested, AccountId = "synthetic-account-a" }) == null, "account source must be a direct child of data root");
            Assert(HistoryWorker.SourceStamp(null) == null, "missing source fails closed");
        }

        private static void TestIdentityInvalidation(string testRoot)
        {
            string accountRoot = Path.Combine(testRoot, "identity-source");
            string configDir = Path.Combine(accountRoot, "all_users", "config");
            Directory.CreateDirectory(configDir);
            File.WriteAllText(Path.Combine(configDir, "global_config"), "synthetic-first-account");
            File.WriteAllText(Path.Combine(configDir, "global_config.crc"), "synthetic-crc");
            string previousStamp = HistoryWorker.IdentityStamp(accountRoot);
            Assert(previousStamp != null, "identity stamp available for complete source pair");
            File.WriteAllText(Path.Combine(configDir, "global_config"), "synthetic-second-account-different-length");
            string newStamp = HistoryWorker.IdentityStamp(accountRoot);
            Assert(newStamp != null && newStamp != previousStamp, "identity stamp changes on source metadata change");
            ReaderSource oldSource = new ReaderSource { Root = accountRoot, IdentityStamp = previousStamp, Version = "4.2.0.53", Processes = new List<ReaderProcess>() };
            ReaderSource newSource = new ReaderSource { Root = accountRoot, IdentityStamp = newStamp, Version = "4.2.0.53", Processes = new List<ReaderProcess>() };
            // Skip the production constructor so this test never starts a real history read.
            using (HistoryForm form = new HistoryForm())
            using (NotifyIcon tray = new NotifyIcon())
            using (HistoryWorker active = new HistoryWorker())
            {
                MentionsContext context = (MentionsContext)FormatterServices.GetUninitializedObject(typeof(MentionsContext));
                SetField(context, "history", form);
                SetField(context, "tray", tray);
                SetField(context, "reader", active);
                SetField(context, "refreshing", true);
                HistoryResult oldResult = new HistoryResult { AccountId = "synthetic-old", SourcePid = -1,
                    Records = new List<HistoryRecord> { Record("old", "group-a", new DateTime(2026, 10, 1), "direct") } };
                form.SetHistory(oldResult);
                SetField(context, "lastResult", oldResult);
                SetField(context, "resultSource", oldSource);
                SetField(active, "source", newSource);
                typeof(MentionsContext).GetMethod("CheckIdentity", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, new object[] { true });
                Assert(GetField(context, "lastResult") == null && GetField(context, "resultSource") == null, "new reader source cannot hide stale displayed account binding");
                Assert((bool)GetField(context, "identityInvalidated") && (bool)GetField(active, "cancelled"), "stale displayed identity cancels active read");
                Assert(Descendants(form).OfType<DataGridView>().Single().Rows.Count == 0 && Descendants(form).OfType<TextBox>().Single(c => c.AccessibleName == "选中消息的完整正文").Text.Length == 0, "identity invalidation clears visible records and body");
                // This context was never constructed; dispose only the explicit test controls above.
                GC.SuppressFinalize(context);
            }
            using (HistoryForm form = new HistoryForm())
            using (NotifyIcon tray = new NotifyIcon())
            using (HistoryWorker active = new HistoryWorker())
            {
                MentionsContext context = (MentionsContext)FormatterServices.GetUninitializedObject(typeof(MentionsContext));
                SetField(context, "history", form);
                SetField(context, "tray", tray);
                SetField(context, "reader", active);
                SetField(active, "source", newSource);
                typeof(MentionsContext).GetMethod("CheckIdentity", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, new object[] { true });
                Assert(!(bool)GetField(context, "identityInvalidated") && !(bool)GetField(active, "cancelled"), "unchanged new source is not invalidated");
                SetField(active, "source", oldSource);
                typeof(MentionsContext).GetMethod("CheckIdentity", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, new object[] { true });
                Assert((bool)GetField(context, "identityInvalidated") && (bool)GetField(active, "cancelled"), "active reader source is independently invalidated");
                GC.SuppressFinalize(context);
            }
            File.Delete(Path.Combine(configDir, "global_config.crc"));
            Assert(HistoryWorker.IdentityStamp(accountRoot) == null, "missing identity companion fails closed");
        }

        private static void SetField(object target, string name, object value)
        {
            target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
        }

        private static object GetField(object target, string name)
        {
            return target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(target);
        }

        private static void TestHistoryUi(HistoryForm form)
        {
            Control[] controls = Descendants(form).ToArray();
            ComboBox group = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "按群聊筛选");
            DateTimePicker start = controls.OfType<DateTimePicker>().Single(c => c.AccessibleName.StartsWith("开始"));
            DateTimePicker end = controls.OfType<DateTimePicker>().Single(c => c.AccessibleName.StartsWith("结束"));
            CheckBox all = controls.OfType<CheckBox>().Single();
            DataGridView grid = controls.OfType<DataGridView>().Single();
            TextBox body = controls.OfType<TextBox>().Single(c => c.AccessibleName == "选中消息的完整正文");
            Button previous = controls.OfType<Button>().Single(c => c.Text == "上一页");
            Button next = controls.OfType<Button>().Single(c => c.Text == "下一页");
            Button refresh = controls.OfType<Button>().Single(c => c.AccessibleName == "读取或刷新历史提及");
            Button cancel = controls.OfType<Button>().Single(c => c.Text == "取消读取");
            DateTime day = new DateTime(2026, 10, 1);
            List<HistoryRecord> records = Enumerable.Range(0, 205)
                .Select(i => Record(i.ToString("D3"), i % 2 == 0 ? "group-a" : "group-b", day.AddHours(i), i == 0 ? "direct+all" : "direct")).ToList();
            records.Add(Record("all-a", "group-a", day.AddHours(210), "all"));
            records.Add(Record("all-b", "group-b", day.AddHours(211), "all"));
            HistoryResult result = new HistoryResult {
                AccountId = "synthetic-account-a", Records = records, Complete = false,
                Coverage = "仅合成测试范围，覆盖有缺口", LastSuccess = "2026-10-10 12:00:00", Summary = "合成测试"
            };
            form.SetHistory(result);
            Assert(form.Text == "@我的历史消息 · 已确认 205 条直接提及", "window title reports confirmed direct count without message text");
            Assert(group.Enabled && start.Enabled && end.Enabled && all.Enabled, "filters enabled with real result model");
            Assert(!start.Checked && !end.Checked && !all.Checked, "default all dates and direct-only");
            Assert(group.Items.Count == 3, "all groups and two distinct groups listed");
            Assert(grid.Rows.Count == 100, "first page capped at 100");
            Assert(((HistoryRecord)grid.Rows[0].Tag).Id == "204", "first page newest record first");
            Assert(body.ReadOnly && body.Text == "合成测试正文 204", "selected full body visible and read-only");
            Assert(!previous.Enabled && next.Enabled, "first-page navigation bounds");
            Assert(controls.Any(c => c.Text.Contains("筛选 205 条") && c.Text.Contains("本机已读取结果")), "count and local result scope shown");
            Click(next);
            Assert(grid.Rows.Count == 100 && ((HistoryRecord)grid.Rows[0].Tag).Id == "104", "second page starts at correct record");
            Assert(previous.Enabled && next.Enabled, "middle-page navigation");
            Click(next);
            Assert(grid.Rows.Count == 5 && ((HistoryRecord)grid.Rows[0].Tag).Id == "004", "last page contains remainder");
            Assert(previous.Enabled && !next.Enabled, "last-page navigation bounds");
            Click(previous);
            Assert(((HistoryRecord)grid.Rows[0].Tag).Id == "104", "previous page restores records");
            all.Checked = true;
            Assert(((HistoryRecord)grid.Rows[0].Tag).Id == "all-b", "all option resets to first page and includes all mentions");
            Assert(controls.Any(c => c.Text.Contains("筛选 207 条")), "all option total count");
            for (int i = 0; i < group.Items.Count; i++) if (group.Items[i].ToString() == "测试群 A") group.SelectedIndex = i;
            Assert(grid.Rows.Cast<DataGridViewRow>().All(r => ((HistoryRecord)r.Tag).GroupId == "group-a"), "group filter applies to page");
            Assert(controls.Any(c => c.Text.Contains("筛选 104 条")), "group and all option combine");
            group.SelectedIndex = 0;
            all.Checked = false;
            end.Value = day;
            end.Checked = true;
            // Checked changes are delivered by the native DateTimePicker notification in the UI.
            RaiseValueChanged(end);
            Assert(grid.Rows.Count == 24, "UI inclusive end day includes all 24 hours");
            start.Value = day.AddDays(1);
            start.Checked = true;
            RaiseValueChanged(start);
            Assert(grid.Rows.Count == 0 && controls.Any(c => c.Text.Contains("开始日期不能晚于")), "UI invalid range explains error");
            start.Checked = false;
            end.Checked = false;
            RaiseValueChanged(end);
            Assert(grid.Rows.Count == 100, "clearing dates restores history");
            SourceStatus reading = new SourceStatus { State = "reading", IsRefreshing = true, Headline = "正在读取", Detail = "合成测试进度", ClientVersion = "4.2.0.53" };
            form.SetStatus(reading);
            Assert(!refresh.Enabled && grid.Rows.Count == 100, "reading keeps existing page and disables refresh");
            Assert(controls.Any(c => c.Text.Contains("上次结果")) && controls.Any(c => c.Text.Contains("结果时间与计数未更新")), "reading clearly marks old result and unchanged batch");
            int cancellations = 0;
            form.CancelRequested += delegate { cancellations++; };
            Click(cancel);
            Assert(cancellations == 1 && !cancel.Enabled && cancel.Text == "正在取消…", "cancel emits once and prevents repeated click");
            form.SetStatus(new SourceStatus { State = "partial", Headline = "读取已取消", Detail = "仅保留之前读取结果", ClientVersion = "4.2.0.53" });
            Assert(refresh.Enabled && grid.Rows.Count == 100, "cancel completion preserves prior data and enables refresh");
            Assert(controls.Any(c => c.Text == "数据状态 · 部分消息读取失败"), "partial failure state distinct");
            form.SetStatus(SourceStatus.Unavailable("4.2.0.53", true));
            Assert(grid.Rows.Count == 100 && controls.Any(c => c.Text == "数据状态 · 尚未读取"), "probe is explicitly not-yet-read and does not fabricate a completed scan");
            all.Checked = true;
            start.Value = day;
            start.Checked = true;
            form.SetHistory(new HistoryResult { AccountId = "synthetic-account-b", Records = new List<HistoryRecord> { Record("new-account", "group-b", day, "direct") }, Complete = false, Coverage = "测试账号 B 范围" });
            Assert(grid.Rows.Count == 1 && ((HistoryRecord)grid.Rows[0].Tag).Id == "new-account", "new account replaces old records");
            Assert(!start.Checked && !end.Checked && !all.Checked, "account switch clears prior filters");
            HistoryRecord missing = Record("missing-body", "group-b", day, "direct");
            missing.Body = null;
            form.SetHistory(new HistoryResult { AccountId = "synthetic-account-b", Records = new List<HistoryRecord> { missing }, Complete = false });
            Assert(body.Text == "正文不可取得" && grid.Rows[0].Cells[4].Value.ToString() == "正文不可取得", "missing body explicitly marked");
            form.ClearHistory("账号已变化，请重新读取");
            Assert(form.Text == "@我的历史消息", "clear resets title count");
            Assert(grid.Rows.Count == 0 && body.Text.Length == 0, "clear immediately removes rows and full body");
            Assert(!group.Enabled && !start.Enabled && !end.Enabled && !all.Enabled, "clear disables filters");
            Assert(!next.Enabled && !previous.Enabled && refresh.Enabled, "clear disables paging but allows fresh read");
            Assert(controls.Any(c => c.Text == "账号已变化，请重新读取") && controls.Any(c => c.Text == "尚无"), "clear reason and no prior success metadata");
            form.SetHistory(new HistoryResult { AccountId = "synthetic-account-b", Records = new List<HistoryRecord>(), Complete = false });
            Assert(controls.Any(c => c.Text.Contains("本次未找到可确认的直接 @我消息")), "empty result is explicitly limited to confirmable direct mentions");
            form.SetHistory(new HistoryResult { AccountId = "synthetic-account-b", Records = new List<HistoryRecord>(), Complete = true });
            Assert(controls.Any(c => c.Text == "本次未找到可确认的直接 @我消息"), "completed reading does not imply account-wide absence of mentions");
            Assert(!controls.Any(c => c.Text.Contains("查看原消息") || c.Text.Contains("全部历史中从未")), "no unverified locator or global empty claim");
        }

        private static void TestAccountSelectionUi()
        {
            using (HistoryForm form = new HistoryForm())
            {
                Control[] controls = Descendants(form).ToArray();
                ComboBox accounts = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "选择微信账号");
                ComboBox groups = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "按群聊筛选");
                DateTimePicker[] dates = controls.OfType<DateTimePicker>().ToArray();
                CheckBox all = controls.OfType<CheckBox>().Single();
                DataGridView grid = controls.OfType<DataGridView>().Single();
                TextBox body = controls.OfType<TextBox>().Single(c => c.AccessibleName == "选中消息的完整正文");
                int selectionEvents = 0;
                form.AccountSelectionChanged += delegate {
                    selectionEvents++;
                    Assert(grid.Rows.Count == 0 && body.Text.Length == 0, "account event follows immediate data clearing");
                    Assert(!dates.Any(d => d.Checked) && !all.Checked && groups.SelectedIndex == 0, "account event follows complete filter reset");
                };
                List<AccountOption> options = new List<AccountOption> {
                    new AccountOption { Id = "synthetic-account-a", Label = "同名账号", Folder = "synthetic-folder-a" },
                    new AccountOption { Id = "synthetic-account-b", Label = "同名账号", Folder = "synthetic-folder-b" }
                };
                form.SetAccounts(options, "synthetic-account-a");
                Assert(selectionEvents == 0 && form.SelectedAccountId == "synthetic-account-a", "setting accounts selects preferred ID without user event");
                Assert(accounts.Enabled && accounts.Items.Count == 2, "account selector lists both accounts");
                Assert(accounts.Items[0].ToString().Contains("synthetic-account-a") && accounts.Items[1].ToString().Contains("synthetic-account-b"), "same-named accounts remain identifiable by ID");
                Assert(form.Text.Contains("synthetic-account-a") && !form.Text.Contains("已确认"), "selected account appears in empty window title");
                DateTime day = new DateTime(2026, 10, 1);
                HistoryRecord recordA = Record("same-message-id", "group-a", day, "direct");
                recordA.Body = "账号 A 的合成正文";
                HistoryRecord recordB = Record("same-message-id", "group-a", day, "direct");
                recordB.Body = "账号 B 的合成正文";
                HistoryResult accountA = new HistoryResult { AccountId = "synthetic-account-a", Records = new List<HistoryRecord> { recordA }, DirectCount = 1, Complete = false };
                HistoryResult accountB = new HistoryResult { AccountId = "synthetic-account-b", Records = new List<HistoryRecord> { recordB }, DirectCount = 1, Complete = false };
                form.SetHistory(accountA);
                Assert(grid.Rows.Count == 1 && body.Text == recordA.Body && form.Text.Contains("已确认 1 条"), "selected account A records and count displayed");
                groups.SelectedIndex = 1;
                all.Checked = true;
                foreach (DateTimePicker picker in dates) { picker.Value = day; picker.Checked = true; RaiseValueChanged(picker); }
                form.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true, Headline = "正在读取合成账号", Detail = "合成进度" });
                Assert(accounts.Enabled, "account selector remains enabled while reading");
                accounts.SelectedIndex = 1;
                Assert(selectionEvents == 1 && form.SelectedAccountId == "synthetic-account-b", "user account switch fires exactly one event");
                Assert(grid.Rows.Count == 0 && body.Text.Length == 0 && groups.Items.Count == 1, "switch clears rows body and prior group names");
                Assert(!groups.Enabled && dates.All(d => !d.Checked && !d.Enabled) && !all.Checked, "switch resets and disables old filters");
                Assert(form.Text.Contains("synthetic-account-b") && !form.Text.Contains("已确认"), "new account title carries no old count");
                form.SetHistory(accountA);
                Assert(grid.Rows.Count == 0 && !form.Text.Contains("已确认"), "late account A result rejected while B selected");
                form.SetHistory(accountB);
                Assert(grid.Rows.Count == 1 && body.Text == recordB.Body, "same group/message IDs across accounts remain isolated");
                form.SetHistory(accountA);
                Assert(grid.Rows.Count == 1 && body.Text == recordB.Body && ((HistoryRecord)grid.Rows[0].Tag) == recordB, "late old result cannot replace populated current account");
                form.SetSelectedAccountLabel("synthetic-account-b", "工作账号");
                Assert(selectionEvents == 1 && form.SelectedAccountId == "synthetic-account-b", "updating account label does not switch or raise event");
                Assert(accounts.SelectedItem.ToString() == "工作账号（synthetic-account-b）" && form.Text.Contains("工作账号（synthetic-account-b）") && form.Text.Contains("已确认 1 条"), "account name and ID shown with current count");
                form.SetSelectedAccountLabel("not-listed", "无关账号");
                Assert(form.SelectedAccountId == "synthetic-account-b" && body.Text == recordB.Body, "unknown label update leaves selection and data unchanged");
                form.SetAccounts(options, "synthetic-account-b");
                Assert(selectionEvents == 1 && body.Text == recordB.Body, "refreshing same account catalog preserves current result without event");
                form.SetAccounts(new List<AccountOption> { options[0] }, "synthetic-account-a");
                Assert(selectionEvents == 1 && form.SelectedAccountId == "synthetic-account-a" && grid.Rows.Count == 0, "programmatic changed selection clears data without event");
                form.SetHistory(accountA);
                form.SetAccounts(new List<AccountOption>(), null);
                Assert(selectionEvents == 1 && form.SelectedAccountId == null && !accounts.Enabled && grid.Rows.Count == 0, "empty catalog clears data and disables selector");
                form.SetHistory(accountA);
                Assert(grid.Rows.Count == 0 && body.Text.Length == 0, "configured empty catalog fails closed on delayed results");
                form.SetAccounts(new List<AccountOption> { options[0], options[0], null, new AccountOption { Id = "", Label = "invalid" } }, null);
                Assert(accounts.Items.Count == 1 && form.SelectedAccountId == "synthetic-account-a" && selectionEvents == 1, "invalid and duplicate account entries ignored without event");
                string preview = Environment.GetEnvironmentVariable("WECHAT_MENTIONS_TEST_PREVIEW");
                if (!String.IsNullOrWhiteSpace(preview))
                {
                    form.SetAccounts(options, "synthetic-account-a");
                    form.SetSelectedAccountLabel("synthetic-account-a", "个人账号（合成示例）");
                    form.SetSelectedAccountLabel("synthetic-account-b", "工作账号（合成示例）");
                    form.SetHistory(accountA);
                    form.SetStatus(new SourceStatus { State = "partial", Headline = "账号分开展示 · 合成界面检查", Detail = "此预览只使用测试生成的两个账号及消息。切换账号将立即清空列表，读取结果只会写入当前所选账号。", Coverage = "合成范围 · 不代表真实微信历史", LastSuccess = "2026-11-27 20:00:00", ClientVersion = "4.2.0.53" });
                    form.Show();
                    Application.DoEvents();
                    using (Bitmap bitmap = new Bitmap(form.Width, form.Height))
                    {
                        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                        bitmap.Save(Path.GetFullPath(preview), System.Drawing.Imaging.ImageFormat.Png);
                    }
                    form.AllowClose = true;
                    form.Close();
                }
            }
        }

        private static void TestSelectionGeneration()
        {
            using (HistoryForm form = new HistoryForm())
            {
                form.SetAccounts(new List<AccountOption> {
                    new AccountOption { Id = "synthetic-account-a", Label = "账号 A" },
                    new AccountOption { Id = "synthetic-account-b", Label = "账号 B" }
                }, "synthetic-account-a");
                ComboBox accounts = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "选择微信账号");
                MentionsContext context = (MentionsContext)FormatterServices.GetUninitializedObject(typeof(MentionsContext));
                SetField(context, "history", form);
                MethodInfo isCurrent = typeof(MentionsContext).GetMethod("IsCurrentSelection", BindingFlags.Instance | BindingFlags.NonPublic);
                SetField(context, "selectionGeneration", 1);
                Assert((bool)isCurrent.Invoke(context, new object[] { 1, "synthetic-account-a" }), "current account and generation accepted");
                accounts.SelectedIndex = 1;
                SetField(context, "selectionGeneration", 2);
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 1, "synthetic-account-a" }), "A result rejected after selecting B");
                Assert((bool)isCurrent.Invoke(context, new object[] { 2, "synthetic-account-b" }), "latest B generation accepted");
                accounts.SelectedIndex = 0;
                SetField(context, "selectionGeneration", 3);
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 1, "synthetic-account-a" }), "A to B to A rejects old A generation despite same account ID");
                Assert((bool)isCurrent.Invoke(context, new object[] { 3, "synthetic-account-a" }), "latest A generation accepted after return");
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 3, "synthetic-account-b" }), "same generation with mismatched account rejected");
                SetField(context, "exiting", true);
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 3, "synthetic-account-a" }), "exit blocks late results");
                SetField(context, "exiting", false);
                form.Dispose();
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 3, "synthetic-account-a" }), "disposed view blocks late results");
                GC.SuppressFinalize(context);
            }
        }

        private static void TestQueuedAccountCancellation()
        {
            using (HistoryForm form = new HistoryForm())
            using (NotifyIcon tray = new NotifyIcon())
            using (HistoryWorker oldWorker = new HistoryWorker())
            {
                List<AccountOption> options = new List<AccountOption> {
                    new AccountOption { Id = "synthetic-account-a", Label = "账号 A" },
                    new AccountOption { Id = "synthetic-account-b", Label = "账号 B" }
                };
                form.SetAccounts(options, "synthetic-account-b");
                ComboBox accounts = Descendants(form).OfType<ComboBox>().Single(c => c.AccessibleName == "选择微信账号");
                Button refresh = Descendants(form).OfType<Button>().Single(c => c.AccessibleName == "读取或刷新历史提及");
                form.SetStatus(new SourceStatus { State = "reading", IsRefreshing = true, Headline = "正在切换账号", Detail = "正在结束账号 A，随后读取账号 B。" });
                MentionsContext context = (MentionsContext)FormatterServices.GetUninitializedObject(typeof(MentionsContext));
                SetField(context, "history", form);
                SetField(context, "tray", tray);
                SetField(context, "accounts", options);
                SetField(context, "reader", oldWorker);
                SetField(context, "refreshing", true);
                SetField(context, "pendingRead", true);
                SetField(context, "selectionGeneration", 2);
                MethodInfo cancel = typeof(MentionsContext).GetMethod("CancelRead", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo startPending = typeof(MentionsContext).GetMethod("StartPendingRead", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo isCurrent = typeof(MentionsContext).GetMethod("IsCurrentSelection", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo refreshStatus = typeof(MentionsContext).GetMethod("RefreshStatus", BindingFlags.Instance | BindingFlags.NonPublic);
                cancel.Invoke(context, null);
                Assert(!(bool)GetField(context, "pendingRead") && (bool)GetField(context, "userCancelled"), "cancel clears pending next-account read and records intent");
                Assert((int)GetField(context, "selectionGeneration") == 3, "cancel advances selection generation");
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 2, "synthetic-account-b" }), "cancel rejects already-completed same-account callback from prior generation");
                Assert((bool)GetField(oldWorker, "cancelled"), "cancel requests old worker termination");
                Assert(accounts.Enabled && form.SelectedAccountId == "synthetic-account-b", "cancel preserves selected account and selector remains usable");
                Assert(!refresh.Enabled && Descendants(form).Any(c => c.Text == "正在取消读取"), "cancel remains explicit until worker cleanup completes");
                // Keep the old read active so RefreshStatus can only queue a retry, never start real I/O.
                refreshStatus.Invoke(context, null);
                Assert((bool)GetField(context, "pendingRead"), "immediate refresh after cancel queues a retry during old-worker cleanup");
                Assert(Object.ReferenceEquals(GetField(context, "reader"), oldWorker) && (bool)GetField(context, "refreshing"), "queued retry does not replace or start a worker before cleanup");
                Assert(!refresh.Enabled && accounts.Enabled && Descendants(form).Any(c => c.Text == "准备重新读取"), "queued retry shows busy status while account selection remains available");
                Assert(!(bool)isCurrent.Invoke(context, new object[] { 2, "synthetic-account-b" }), "queued retry cannot revive a cancelled callback generation");
                cancel.Invoke(context, null);
                Assert(!(bool)GetField(context, "pendingRead") && !refresh.Enabled, "second cancel removes queued retry while cleanup remains pending");
                // Complete the old worker synthetically, then run the same pending-read gate as its finally block.
                SetField(context, "refreshing", false);
                SetField(context, "reader", null);
                startPending.Invoke(context, null);
                Assert(GetField(context, "reader") == null && !(bool)GetField(context, "refreshing"), "finishing old worker cannot launch cancelled next-account read");
                Assert((bool)GetField(context, "userCancelled") && !(bool)GetField(context, "pendingRead"), "cancelled state remains after old cleanup");
                cancel.Invoke(context, null);
                Assert(refresh.Enabled && accounts.Enabled, "repeat cancel remains safe without active worker");
                // A later explicit selection is allowed to request a fresh read. Block its start to keep this synthetic.
                SetField(context, "accountsLoading", true);
                accounts.SelectedIndex = 0;
                typeof(MentionsContext).GetMethod("SelectAccount", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, null);
                Assert(!(bool)GetField(context, "userCancelled") && (bool)GetField(context, "pendingRead"), "new explicit selection can supersede prior cancel");
                Assert(accounts.Enabled && form.SelectedAccountId == "synthetic-account-a", "account remains selectable after cancelling queued read");
                cancel.Invoke(context, null);
                Assert((bool)GetField(context, "userCancelled") && !(bool)GetField(context, "pendingRead") && !refresh.Enabled, "cancel during account-loading cleanup removes auto-read intent");
                refreshStatus.Invoke(context, null);
                Assert(!(bool)GetField(context, "userCancelled") && (bool)GetField(context, "pendingRead"), "explicit refresh during account loading restores read intent after cancellation");
                Assert(GetField(context, "reader") == null && (bool)GetField(context, "accountsLoading"), "account-loading retry waits for catalog without starting a worker");
                cancel.Invoke(context, null);
                Assert(!(bool)GetField(context, "pendingRead"), "catalog-loading retry remains cancellable");
                HistoryResult previous = new HistoryResult {
                    AccountId = "synthetic-account-a", Records = new List<HistoryRecord> { Record("prior", "group-a", new DateTime(2026, 10, 1), "direct") },
                    Coverage = "合成旧范围", LastSuccess = "合成成功时间", ReadDetails = "合成旧批次：扫描286条、未知180条"
                };
                form.SetHistory(previous);
                SetField(context, "lastResult", previous);
                cancel.Invoke(context, null);
                Assert(Descendants(form).OfType<DataGridView>().Single().Rows.Count == 1, "same-account previous result survives cancelled refresh");
                Assert(Descendants(form).Any(c => c.Text == "合成旧范围") && Descendants(form).Any(c => c.Text == "合成成功时间"), "cancel preserves previous coverage and last-success metadata");
                MethodInfo previousStatus = typeof(MentionsContext).GetMethod("WithPreviousResult", BindingFlags.Instance | BindingFlags.NonPublic);
                SourceStatus failedRefresh = (SourceStatus)previousStatus.Invoke(context, new object[] { new SourceStatus { State = "unavailable", Headline = "合成刷新失败", Detail = "本次读取未完成" } });
                Assert(failedRefresh.RetainsPreviousResult && failedRefresh.ReadDetails.Contains(previous.ReadDetails)
                    && failedRefresh.LastSuccess == previous.LastSuccess && failedRefresh.Coverage == previous.Coverage,
                    "failed request keeps old batch details and time independently from execution state");
                SetField(context, "accountsLoading", false);
                typeof(MentionsContext).GetMethod("ShowCancelledStatus", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(context, null);
                Assert(refresh.Enabled && Descendants(form).Any(c => c.Text == "数据状态 · 本次读取已取消"), "cleanup completion restores refresh and final cancelled caption");
                SetField(context, "lastResult", new HistoryResult { AccountId = "synthetic-account-b", ReadDetails = "不得出现的另一账号结果" });
                SourceStatus wrongAccount = (SourceStatus)previousStatus.Invoke(context, new object[] { new SourceStatus { State = "reading", Detail = "合成进度" } });
                Assert(!wrongAccount.RetainsPreviousResult && !wrongAccount.ReadDetails.Contains("不得出现"), "retained result helper rejects another account's batch");
                GC.SuppressFinalize(context);
            }
        }

        private static void Click(Button button)
        {
            Assert(button.Enabled, "test click targets enabled control");
            typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(button, new object[] { EventArgs.Empty });
        }

        private static void RaiseValueChanged(DateTimePicker picker)
        {
            typeof(DateTimePicker).GetMethod("OnValueChanged", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(picker, new object[] { EventArgs.Empty });
        }

        private static System.Collections.Generic.IEnumerable<Control> Descendants(Control root)
        {
            foreach (Control child in root.Controls) {
                yield return child;
                foreach (Control nested in Descendants(child)) yield return nested;
            }
        }
    }
}
