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
    internal static class ReplyTests
    {
        private static int assertions;
        private static void Check(bool condition, string name)
        { assertions++; if (!condition) throw new Exception("FAILED: " + name); }

        private static HistoryRecord Record(int number)
        {
            return new HistoryRecord { Id = number.ToString("x64"), GroupId = "synthetic-group", GroupName = "合成测试群",
                SenderId = "synthetic-sender", SenderName = "合成发送人", Body = "合成消息正文 " + number,
                Timestamp = 1790000000 + number, MentionType = "direct", IdentityType = "local-epoch",
                IdentityScope = new string('a', 64), IdentityFingerprint = new string('b', 64), ReplyEvidence = "none" };
        }

        private static HistoryResult Result(params HistoryRecord[] records)
        { return new HistoryResult { AccountId = "synthetic-account-a", Records = records.ToList(), Complete = true }; }

        private static IEnumerable<Control> Controls(Control control)
        {
            foreach (Control child in control.Controls)
            { yield return child; foreach (Control nested in Controls(child)) yield return nested; }
        }

        private static void Click(Button button)
        { typeof(Button).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(button, new object[] { EventArgs.Empty }); }

        private static void Field(object value, string field, object content)
        { value.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(value, content); }

        [STAThread]
        public static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "WechatMentionsReplyTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                TestStore(root);
                TestProtocol();
                Application.EnableVisualStyles();
                TestUi(root);
                TestGeneration(root);
                Console.WriteLine("PASS: " + assertions + " reply assertions (atomic persistence, identity reuse, filters, actions, generation isolation).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { Directory.Delete(root, true); }
        }

        private static void TestStore(string root)
        {
            string path = Path.Combine(root, "reply-state.json");
            ReplyStateStore store = new ReplyStateStore(path);
            HistoryRecord record = Record(1);
            HistoryResult result = Result(record);
            store.Apply(result);
            Check(!record.ManuallyReplied && store.Error == null, "absent store starts empty");
            string error;
            Check(store.TrySet(result.AccountId, record, true, out error) && error == null, "mark commits atomically");
            string saved = File.ReadAllText(path);
            Check(!saved.Contains(record.Body) && !saved.Contains(record.GroupName) && !saved.Contains(record.SenderName), "no body or name persisted");
            HistoryRecord fresh = Record(1);
            new ReplyStateStore(path).Apply(Result(fresh));
            Check(fresh.ManuallyReplied && fresh.ReplyLabel == "手动标记，我已回复", "restart restores marker");
            string markedAt = fresh.ManualMarkedAt;
            Check(store.TrySet(result.AccountId, record, true, out error) && record.ManualMarkedAt == markedAt, "repeat mark is idempotent");
            HistoryResult other = Result(Record(1)); other.AccountId = "synthetic-account-b";
            store.Apply(other);
            Check(!other.Records[0].ManuallyReplied, "account isolation");
            HistoryRecord reused = Record(1); reused.IdentityScope = new string('c', 64);
            store.Apply(Result(reused)); Check(!reused.ManuallyReplied, "different source epoch rejects marker");
            reused = Record(1); reused.IdentityFingerprint = new string('c', 64);
            store.Apply(Result(reused)); Check(!reused.ManuallyReplied, "local id reuse rejects marker");
            HistoryRecord invalid = Record(1); invalid.IdentityType = "unverified";
            Check(!store.TrySet(result.AccountId, invalid, true, out error), "unverified identity cannot persist");
            record.ReplyTime = record.Timestamp + 2; record.ReplyEvidence = "subsequent-self-message";
            Check(record.ReplyState == "manual", "manual provenance wins automatic");
            Check(store.TrySet(result.AccountId, record, false, out error) && record.ReplyState == "automatic", "undo exposes automatic evidence");
            store.Apply(Result(fresh)); Check(!fresh.ManuallyReplied, "latest store replaces stale refresh marker");
            Check(!Directory.GetFiles(root, "*.partial").Any(), "successful writes leave no temporary files");
            Check(store.TrySet(result.AccountId, record, true, out error), "can mark again");
            using (FileStream locked = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Check(!store.TrySet(result.AccountId, record, false, out error), "locked destination reports failure");
                Check(record.ManuallyReplied, "failed undo does not mutate memory");
            }
            new ReplyStateStore(path).Apply(Result(fresh)); Check(fresh.ManuallyReplied, "failed save preserved disk");
            string corrupt = Path.Combine(root, "corrupt.json"); File.WriteAllText(corrupt, "{broken");
            ReplyStateStore broken = new ReplyStateStore(corrupt);
            Check(broken.Error != null && !broken.TrySet(result.AccountId, record, true, out error), "corruption is visible and prevents overwrite");
            Check(File.ReadAllText(corrupt) == "{broken", "corrupt state retained for recovery");
            File.WriteAllText(corrupt, "{\"Version\":9,\"Markers\":[]}");
            Check(new ReplyStateStore(corrupt).Error != null, "unsupported store schema fails closed without throwing");
            File.WriteAllText(corrupt, "{\"Version\":9999999999999999999,\"Markers\":[]}");
            Check(new ReplyStateStore(corrupt).Error != null, "overflowing corrupt schema fails closed");
            string blocker = Path.Combine(root, "not-directory"); File.WriteAllText(blocker, "keep");
            ReplyStateStore denied = new ReplyStateStore(Path.Combine(blocker, "reply.json"));
            HistoryRecord untouched = Record(90);
            Check(!denied.TrySet(result.AccountId, untouched, true, out error) && !untouched.ManuallyReplied, "filesystem failure cannot falsely mark");
            HistoryRecord sameSecond = Record(50); sameSecond.ReplyTime = sameSecond.Timestamp; sameSecond.ReplyEvidence = "subsequent-self-message";
            Check(sameSecond.ReplyState == "unseen", "same second never automatic in UI model");
        }

        private static void TestProtocol()
        {
            var serializer = new JavaScriptSerializer();
            Type eventType = typeof(HistoryWorker).GetNestedType("WorkerEvent", BindingFlags.NonPublic);
            string json = serializer.Serialize(new { type = "result", data = new {
                accountId = "synthetic-account", records = new[] { new { id = new string('a', 64), groupId = "synthetic-room",
                    senderId = "synthetic-sender", body = "synthetic", mentionType = "direct", timestamp = 1000,
                    identityType = "local-epoch", identityScope = new string('b', 64), identityFingerprint = new string('c', 64),
                    replyTime = 2000, replyEvidence = "subsequent-self-message" } },
                counts = new { direct = 1, all = 0, scanned = 10, unknown = 5, groupsScanned = 1 },
                complete = true, filesRead = 1, filesTotal = 1,
                replyCoverage = new { shardsRead = 1, shardsTotal = 1, complete = true, unknownSender = 0, unverifiedSelf = 0, conflicts = 0, limitReached = false }
            } });
            object envelope = serializer.Deserialize(json, eventType);
            object data = eventType.GetProperty("data").GetValue(envelope, null);
            HistoryResult result = (HistoryResult)typeof(HistoryWorker).GetMethod("ConvertResult", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new[] { data });
            Check(result.Records[0].ReplyState == "automatic" && result.Records[0].ReplyTime == 2000, "worker automatic reply evidence roundtrip");
            Check(ReplyStateStore.CanPersist(result.Records[0]), "worker persistent identity roundtrip");
            Check(result.UnknownCount == 5 && result.ReplyCoverage.Contains("已核对"), "reply coverage independent of mention unknown count");
        }

        private static void TestUi(string root)
        {
            using (HistoryForm form = new HistoryForm())
            {
                form.SetAccounts(new List<AccountOption> { new AccountOption { Id = "synthetic-account-a" }, new AccountOption { Id = "synthetic-account-b" } }, "synthetic-account-a");
                form.SelectionGeneration = 7;
                HistoryRecord[] rows = Enumerable.Range(1, 101).Select(Record).ToArray();
                HistoryResult result = Result(rows);
                form.SetHistory(result);
                Control[] controls = Controls(form).ToArray();
                DataGridView grid = controls.OfType<DataGridView>().Single();
                ComboBox filter = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "按回复状态筛选");
                Button mark = controls.OfType<Button>().Single(c => c.AccessibleName == "手动标记，我已回复");
                Button undo = controls.OfType<Button>().Single(c => c.AccessibleName == "撤销手动标记");
                Button next = controls.OfType<Button>().Single(c => c.Text == "下一页");
                ReplyMarkEventArgs captured = null;
                ReplyStateStore store = new ReplyStateStore(Path.Combine(root, "ui.json"));
                form.ReplyMarkRequested += delegate(object sender, ReplyMarkEventArgs e) {
                    captured = e; string error; Check(store.TrySet(e.AccountId, e.Record, e.Marked, out error), "UI action store save");
                    store.Apply(result); form.RefreshReplyStates();
                };
                Check(filter.Items.Count == 4 && filter.Enabled && grid.Columns.Contains("reply"), "reply selector and text column present");
                Check(mark.TabStop && undo.TabStop, "manual controls accessible by keyboard tab");
                filter.SelectedIndex = 1;
                Click(next);
                Check(grid.Rows.Count == 1 && mark.Enabled && !undo.Enabled, "last page unresolved target available");
                Click(mark);
                Check(captured != null && captured.AccountId == result.AccountId && captured.Generation == 7 && captured.Marked, "action carries account and generation");
                Check(grid.Rows.Count == 100 && controls.OfType<Label>().Any(c => c.Text == "第 1 / 1 页"), "state removal clamps page");
                filter.SelectedIndex = 3;
                Check(grid.Rows.Count == 1 && undo.Enabled && !mark.Enabled, "manual-only filter and undo");
                captured.Record.ReplyTime = captured.Record.Timestamp + 50;
                captured.Record.ReplyEvidence = "subsequent-self-message";
                Click(undo);
                Check(grid.Rows.Count == 0, "undo leaves manual-only filter");
                filter.SelectedIndex = 2;
                Check(grid.Rows.Count == 1 && ((HistoryRecord)grid.Rows[0].Tag).ReplyState == "automatic", "undo restores automatic state");
                Check(controls.OfType<Label>().Single(c => c.AccessibleName == "回复判定依据").Text.Contains("本人于"), "automatic time explained");
                DateTime day = DateTimeOffset.FromUnixTimeSeconds(rows[0].Timestamp).LocalDateTime.Date;
                List<HistoryRecord> combined = HistoryFilter.Filter(rows, "synthetic-group", day, day, false, "automatic");
                Check(combined.Count == 1, "status combines with group/date/direct filters");
                rows[0].MentionType = "all";
                Check(HistoryFilter.Filter(rows, "synthetic-group", day, day, false, "automatic").Count == 0, "all excluded by default with reply filter");
                Check(HistoryFilter.Filter(rows, "synthetic-group", day, day, true, "automatic").Count == 1, "all switch combines with reply filter");
                ComboBox accounts = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "选择微信账号");
                accounts.SelectedIndex = 1;
                Check(grid.Rows.Count == 0 && !mark.Enabled && !undo.Enabled && filter.SelectedIndex == 0, "switch account clears operation target and filter");
                string preview = Environment.GetEnvironmentVariable("WECHAT_REPLY_TEST_PREVIEW");
                if (!String.IsNullOrEmpty(preview))
                {
                    accounts.SelectedIndex = 0; form.SetHistory(result); filter.SelectedIndex = 0;
                    rows[1].ManuallyReplied = true; form.RefreshReplyStates();
                    form.Show(); Application.DoEvents();
                    using (Bitmap bitmap = new Bitmap(form.Width, form.Height))
                    { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size)); bitmap.Save(preview); }
                }
            }
        }

        private static void TestGeneration(string root)
        {
            using (HistoryForm form = new HistoryForm())
            {
                form.SetAccounts(new List<AccountOption> { new AccountOption { Id = "synthetic-account-a" }, new AccountOption { Id = "synthetic-account-b" } }, "synthetic-account-a");
                MentionsContext context = (MentionsContext)FormatterServices.GetUninitializedObject(typeof(MentionsContext));
                ReplyStateStore store = new ReplyStateStore(Path.Combine(root, "generation.json"));
                HistoryResult result = Result(Record(500)); form.SetHistory(result);
                Field(context, "history", form); Field(context, "replyStates", store); Field(context, "lastResult", result); Field(context, "selectionGeneration", 3);
                MethodInfo handler = typeof(MentionsContext).GetMethod("HandleReplyMark", BindingFlags.Instance | BindingFlags.NonPublic);
                ReplyMarkEventArgs request = new ReplyMarkEventArgs { AccountId = result.AccountId, Generation = 1, Record = Record(500), Marked = true };
                handler.Invoke(context, new object[] { form, request });
                Check(!result.Records[0].ManuallyReplied, "A-B-A old generation blocked");
                request.Generation = 3; request.AccountId = "synthetic-account-b";
                handler.Invoke(context, new object[] { form, request });
                Check(!result.Records[0].ManuallyReplied, "wrong account action blocked");
                request.AccountId = result.AccountId; request.Record.IdentityFingerprint = new string('c', 64);
                handler.Invoke(context, new object[] { form, request });
                Check(!result.Records[0].ManuallyReplied, "reused message id action blocked");
                request.Record = Record(500); Field(context, "refreshing", true);
                handler.Invoke(context, new object[] { form, request });
                Check(result.Records[0].ManuallyReplied, "mark allowed during same-account refresh");
                HistoryResult late = Result(Record(500)); store.Apply(late);
                Check(late.Records[0].ManuallyReplied, "late refresh merges latest persisted marker");
                request.Marked = false; Field(context, "selectionGeneration", 4);
                handler.Invoke(context, new object[] { form, request });
                Check(result.Records[0].ManuallyReplied, "cancel generation blocks late undo");
                Field(context, "selectionGeneration", 3); Field(context, "identityInvalidated", true);
                handler.Invoke(context, new object[] { form, request });
                Check(result.Records[0].ManuallyReplied, "invalidated source blocks stale action");
                GC.SuppressFinalize(context);
            }
        }
    }
}
