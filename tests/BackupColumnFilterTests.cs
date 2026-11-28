using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // Native layout tests use the production DPI manifest and synthetic offline replies only.
    internal static class BackupColumnFilterTests
    {
        private static int assertions;
        private static readonly string[] Titles = { "账号", "会话", "发送人", "接收人或群", "方向", "消息时间", "原始名称", "类别", "副本质量", "备份状态" };
        private static readonly string[] Keys = { "account", "conversation", "sender", "recipient", "direction", "timestamp", "original_name", "kind", "quality", "status" };

        private static void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new Exception("FAILED: " + message);
        }

        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (Control nested in Descendants(child)) yield return nested;
            }
        }

        private static T Named<T>(Control parent, string accessible) where T : Control
        { return Descendants(parent).OfType<T>().Single(control => control.AccessibleName == accessible); }

        private static void Drain()
        { for (int index = 0; index < 5; index++) Application.DoEvents(); }

        private static void Pump(int milliseconds)
        {
            Stopwatch watch = Stopwatch.StartNew();
            do { Drain(); Thread.Sleep(5); } while (watch.ElapsedMilliseconds < milliseconds);
        }

        private static void Until(Func<bool> predicate, string message)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!predicate() && watch.ElapsedMilliseconds < 2500) Pump(10);
            Check(predicate(), message);
        }

        private static void Enter(TextBox editor)
        {
            typeof(Control).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(editor, new object[] { new KeyEventArgs(KeysEnter) });
            Drain();
        }

        private const System.Windows.Forms.Keys KeysEnter = System.Windows.Forms.Keys.Enter;

        private static BackupPage Page(int page, string eventId, string account = "column-account-a")
        {
            return new BackupPage { page = page, pages = 3, page_size = 100, total = 250,
                records = Enumerable.Range(1, 20).Select(index => new BackupRecord {
                    account_id = account, account_name = "合成账号", conversation_id = "column-room",
                    conversation_name = "合成工作群", sender_id = "column-sender", sender_name = "合成发送人",
                    recipient_name = "合成工作群", event_id = eventId + "-" + index, direction = "received", timestamp = 1795824000,
                    original_name = "合成文件_" + index + ".xlsx", kind = "file", quality = "original", status = "backed_up"
                }).ToList() };
        }

        private static BackupResponse Catalog(string account)
        {
            return new BackupResponse {
                accounts = new List<BackupAccount> {
                    new BackupAccount { account_id = "column-account-a", account_name = "合成账号 A" },
                    new BackupAccount { account_id = "column-account-b", account_name = "合成账号 B" }
                },
                conversations = new List<BackupConversation> { new BackupConversation { account_id = account, conversation_id = "column-room", conversation_name = "合成工作群" } }
            };
        }

        private sealed class Query
        {
            public Dictionary<string, object> Request;
            public readonly TaskCompletionSource<BackupResponse> Completion = new TaskCompletionSource<BackupResponse>();
        }

        private sealed class Fixture : IDisposable
        {
            public readonly List<Dictionary<string, object>> Requests = new List<Dictionary<string, object>>();
            public readonly List<Query> Queries = new List<Query>();
            public readonly List<Query> Catalogs = new List<Query>();
            public readonly BackupForm Form;
            public bool CompleteImmediately = true;
            public bool CompleteCatalogImmediately = true;

            public Fixture()
            {
                var settings = new BackupSettings { Root = @"D:\SyntheticColumnFilterPreview", Enabled = false,
                    AccountsConfigured = true, IntervalSeconds = 60, AccountIds = new List<string> { "column-account-a" } };
                Form = new BackupForm(settings, Execute);
                Form.AllowClose = true;
                Form.Text = "列筛选验证 · 仅合成数据";
                Form.ShowInTaskbar = false;
                Form.Opacity = 0;
                Form.SetLocalAccounts(new[] { new AccountOption { Id = "column-account-a", Label = "合成账号 A" } });
                Named<Button>(Form, "保存备份设置").Enabled = false;
                Form.Show();
                Form.OpenFor("column-account-a");
                Drain();
            }

            private Task<BackupResponse> Execute(Dictionary<string, object> request)
            {
                Requests.Add(request);
                string action = (string)request["action"];
                if (action == "backup_catalog")
                {
                    var catalog = new Query { Request = request };
                    Catalogs.Add(catalog);
                    if (CompleteCatalogImmediately) catalog.Completion.SetResult(Catalog((string)request["accountId"]));
                    return catalog.Completion.Task;
                }
                if (action == "backup_query")
                {
                    var query = new Query { Request = request };
                    Queries.Add(query);
                    if (CompleteImmediately) query.Completion.SetResult(new BackupResponse { page = Page((int)request["page"], "synthetic-page", (string)request["accountId"]) });
                    return query.Completion.Task;
                }
                return Task.FromResult(new BackupResponse { failures = new List<object>() });
            }

            public DataGridView Grid { get { return Named<DataGridView>(Form, "文件与照片收发清单"); } }
            public TextBox Editor(int index) { return Named<TextBox>(Form, Titles[index] + "列筛选"); }

            public void ResetRequests() { Queries.Clear(); Catalogs.Clear(); Requests.Clear(); }

            public void Dispose()
            {
                Task stop = Form.StopAsync();
                foreach (Query query in Queries.Where(item => !item.Completion.Task.IsCompleted))
                    query.Completion.TrySetResult(new BackupResponse { page = Page(1, "disposed") });
                foreach (Query catalog in Catalogs.Where(item => !item.Completion.Task.IsCompleted))
                    catalog.Completion.TrySetResult(Catalog((string)catalog.Request["accountId"]));
                Until(() => stop.IsCompleted, "synthetic pending requests finish when form stops");
                stop.GetAwaiter().GetResult();
                Form.Dispose();
            }
        }

        private static IDictionary Filters(Dictionary<string, object> request)
        { return (IDictionary)request["filters"]; }

        private static IDictionary Columns(Dictionary<string, object> request)
        {
            IDictionary filters = Filters(request);
            return filters.Contains("columns") ? (IDictionary)filters["columns"] : new Dictionary<string, string>();
        }

        private static void TestProtocolAndDebounce()
        {
            using (var fixture = new Fixture())
            {
                Check(fixture.Grid.Columns.Count == 10, "ledger keeps all ten data columns");
                for (int index = 0; index < Titles.Length; index++)
                    Check(!fixture.Editor(index).ReadOnly && fixture.Editor(index).Enabled, Titles[index] + " header has an editable text filter");
                Named<ComboBox>(fixture.Form, "按收发方向筛选").SelectedIndex = 2;
                Named<ComboBox>(fixture.Form, "按附件类别筛选").SelectedIndex = 1;
                Named<ComboBox>(fixture.Form, "按备份状态筛选").SelectedIndex = 1;
                fixture.Form.PresentPage(Page(3, "third-page"));
                fixture.ResetRequests();
                string[] values = { "合成账号", "工作群", "发送人", "接收方", "接收", "2026-11", "report_100%.xlsx", "文件", "消息原件", "已备份" };
                for (int index = 0; index < values.Length; index++) fixture.Editor(index).Text = "  " + values[index] + "  ";
                Check(fixture.Grid.Rows.Count == 0, "typing invalidates old rows immediately before the debounce request");
                Check(!Named<Button>(fixture.Form, "备份清单下一页").Enabled, "typing disables pagination of old results");
                Pump(120);
                Check(fixture.Queries.Count == 0, "typing waits for a pause rather than querying each keystroke");
                fixture.Editor(6).Text = "  " + values[6] + "  ";
                fixture.Editor(6).AppendText("x");
                fixture.Editor(6).Text = "  " + values[6] + "  ";
                Pump(120);
                Check(fixture.Queries.Count == 0, "subsequent keystrokes restart the debounce delay");
                Until(() => fixture.Queries.Count == 1, "one query follows the completed multi-column edit");
                Dictionary<string, object> request = fixture.Queries.Single().Request;
                IDictionary columns = Columns(request);
                Check(columns.Count == 10, "all ten column terms travel together for server-side AND filtering");
                for (int index = 0; index < values.Length; index++)
                    Check((string)columns[Keys[index]] == values[index], Titles[index] + " maps to the correct trimmed protocol key");
                Check((int)request["page"] == 1 && (int)request["pageSize"] == 100, "changed terms reset to the first bounded server page");
                Check((string)request["accountId"] == "column-account-a", "column filtering preserves selected account scope");
                Check((string)Filters(request)["direction"] == "received" && (string)Filters(request)["kind"] == "file" &&
                    (string)Filters(request)["status"] == "backed_up", "column terms combine with existing toolbar filters");
                Pump(480);
                Check(fixture.Queries.Count == 1, "completed debounce does not emit duplicate queries");

                Named<Button>(fixture.Form, "备份清单下一页").PerformClick();
                Drain();
                Check(fixture.Queries.Count == 2 && (int)fixture.Queries.Last().Request["page"] == 2, "next page queries the filtered server result");
                Check(Columns(fixture.Queries.Last().Request).Count == 10 && (string)Columns(fixture.Queries.Last().Request)["original_name"] == values[6],
                    "paging retains every active column term");

                fixture.ResetRequests();
                fixture.Editor(6).Text = "立即查询";
                Enter(fixture.Editor(6));
                Check(fixture.Queries.Count == 1 && (string)Columns(fixture.Queries[0].Request)["original_name"] == "立即查询", "Enter applies edited text immediately");
                Check((int)fixture.Queries[0].Request["page"] == 1, "Enter resets paging for the changed filter");
                Pump(480);
                Check(fixture.Queries.Count == 1, "Enter cancels the pending delayed duplicate");

                fixture.ResetRequests();
                fixture.Editor(6).Text = "导出最新输入";
                Named<Button>(fixture.Form, "导出当前筛选CSV").PerformClick();
                Drain();
                Dictionary<string, object> exported = fixture.Requests.Single(item => (string)item["action"] == "backup_export");
                Check(Columns(exported).Count == 10 && (string)Columns(exported)["original_name"] == "导出最新输入", "export uses current full-ledger column filters even before debounce fires");
                Pump(480);
                Check(fixture.Queries.Count == 1, "export refresh does not leave a delayed duplicate query");

                fixture.ResetRequests();
                Named<Button>(fixture.Form, "清空列筛选").PerformClick();
                Drain();
                Check(Enumerable.Range(0, Titles.Length).All(index => fixture.Editor(index).Text.Length == 0), "clear resets all ten inputs together");
                Until(() => fixture.Queries.Count == 1, "clear refreshes the result exactly once");
                Check(Columns(fixture.Queries[0].Request).Count == 0 && (int)fixture.Queries[0].Request["page"] == 1, "clear removes column restrictions and returns to page one");
                Check((string)Filters(fixture.Queries[0].Request)["direction"] == "received", "clear retains existing toolbar filter scope");
                Pump(480);
                Check(fixture.Queries.Count == 1, "clearing multiple editors does not cause extra delayed queries");
                fixture.ResetRequests();
                fixture.Editor(2).Text = "   ";
                Enter(fixture.Editor(2));
                Check(fixture.Queries.Count <= 1 && (fixture.Queries.Count == 0 || Columns(fixture.Queries[0].Request).Count == 0), "whitespace-only column text is not sent as a filter");
            }
        }

        private static void TestTypingDuringCatalogLoad()
        {
            using (var fixture = new Fixture())
            {
                fixture.ResetRequests();
                fixture.CompleteCatalogImmediately = false;
                Named<ComboBox>(fixture.Form, "按备份账号筛选").SelectedIndex = 2;
                Check(fixture.Catalogs.Count == 1 && (string)fixture.Catalogs[0].Request["accountId"] == "column-account-b", "switching account starts its catalog request");
                fixture.Editor(2).Text = "目录等待中的输入";
                Pump(120);
                fixture.Editor(2).Text = "最终发送人";
                Enter(fixture.Editor(2));
                Pump(480);
                Check(fixture.Queries.Count == 0, "typing and Enter wait for the selected account catalog to finish");
                fixture.Catalogs[0].Completion.SetResult(Catalog("column-account-b"));
                Drain();
                Check(fixture.Queries.Count == 1, "current catalog completion starts a single page query");
                Dictionary<string, object> request = fixture.Queries.Single().Request;
                Check((string)request["accountId"] == "column-account-b" && (int)request["page"] == 1 &&
                    (string)Columns(request)["sender"] == "最终发送人", "completed catalog uses its account and the latest edited column terms");
                Check(fixture.Grid.Rows.Count == 20 && ((BackupRecord)fixture.Grid.Rows[0].Tag).account_id == "column-account-b", "only the newly selected account result is shown");
                Pump(480);
                Check(fixture.Queries.Count == 1, "catalog completion cancels the delayed duplicate query");
            }
        }

        private static void TestStaleResultsAndClosing()
        {
            using (var fixture = new Fixture())
            {
                fixture.CompleteImmediately = false;
                fixture.ResetRequests();
                fixture.Editor(6).Text = "旧条件";
                Enter(fixture.Editor(6));
                Check(fixture.Queries.Count == 1, "old filter query is in flight");
                Query old = fixture.Queries[0];
                fixture.Editor(6).Text = "新条件";
                old.Completion.SetResult(new BackupResponse { page = Page(1, "stale-filter") });
                Drain();
                Check(fixture.Grid.Rows.Count == 0, "old result cannot reappear while the new debounce is still pending");
                Until(() => fixture.Queries.Count == 2, "new terms start a new query after debounce");
                fixture.Queries[1].Completion.SetResult(new BackupResponse { page = Page(1, "current-filter") });
                Drain();
                Check(fixture.Grid.Rows.Count == 20 && ((BackupRecord)fixture.Grid.Rows[0].Tag).event_id == "current-filter-1", "only the current result populates the ledger");
                fixture.Editor(2).Text = "关闭前的输入";
                int count = fixture.Queries.Count;
                Task stopping = fixture.Form.StopAsync();
                Until(() => stopping.IsCompleted, "form can stop with a scheduled column-filter update");
                Pump(480);
                Check(fixture.Queries.Count == count, "closed form does not dispatch a delayed filter request");
            }
        }

        private static Rectangle ScreenBounds(Control control)
        { return control.RectangleToScreen(control.ClientRectangle); }

        private static Rectangle VisibleBounds(Control control)
        {
            Rectangle visible = ScreenBounds(control);
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
                visible = Rectangle.Intersect(visible, ScreenBounds(parent));
            return visible;
        }

        private static void HeaderAlignment(Fixture fixture, string context)
        {
            DataGridView grid = fixture.Grid;
            int visibleEditors = 0;
            for (int index = 0; index < grid.Columns.Count; index++)
            {
                TextBox editor = fixture.Editor(index);
                Rectangle cell = grid.GetCellDisplayRectangle(index, -1, false);
                Rectangle header = grid.RectangleToScreen(cell);
                Rectangle clippedHeader = Rectangle.Intersect(header, ScreenBounds(grid));
                Rectangle visible = editor.Visible ? VisibleBounds(editor) : Rectangle.Empty;
                if (clippedHeader.Width <= 0) { Check(!editor.Visible || visible.Width <= 0, context + " hides off-screen filter " + Titles[index]); continue; }
                if (clippedHeader.Width < 30) continue;
                visibleEditors++;
                Check(editor.Visible && visible.Width > 0 && visible.Height > 0, context + " shows visible header filter " + Titles[index]);
                Check(visible.Left >= clippedHeader.Left - 1 && visible.Right <= clippedHeader.Right + 1,
                    context + " keeps " + Titles[index] + " input within its own column: editor=" + visible + ", header=" + clippedHeader);
                int insetAllowance = Math.Max(12, grid.Font.Height);
                Check(Math.Abs(visible.Left - clippedHeader.Left) <= insetAllowance && Math.Abs(visible.Right - clippedHeader.Right) <= insetAllowance,
                    context + " aligns " + Titles[index] + " input to its column edges");
                Check(visible.Top >= header.Top + grid.Font.Height && visible.Bottom <= header.Bottom + 1,
                    context + " positions " + Titles[index] + " input below the header title");
                Check(visible.Height >= TextRenderer.MeasureText("Ag中文", editor.Font).Height,
                    context + " avoids vertically clipped input text for " + Titles[index]);
            }
            Check(visibleEditors > 0, context + " has visible column editors");
        }

        private static void TestHeaderLayout()
        {
            using (var fixture = new Fixture())
            {
                fixture.Form.WindowState = FormWindowState.Maximized;
                Drain();
                using (Graphics graphics = fixture.Form.CreateGraphics()) Console.WriteLine("Column filter display DPI: " + graphics.DpiX + " x " + graphics.DpiY);
                HeaderAlignment(fixture, "maximized");
                DataGridView grid = fixture.Grid;
                int initialWidth = grid.Columns[6].Width;
                grid.Columns[6].Width = initialWidth + 150;
                Drain();
                HeaderAlignment(fixture, "after column resize");
                fixture.Form.WindowState = FormWindowState.Normal;
                fixture.Form.Size = fixture.Form.MinimumSize;
                Drain();
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                foreach (DataGridViewColumn column in grid.Columns) column.Width = Math.Max(column.Width, grid.Font.Height * 9);
                Drain();
                HeaderAlignment(fixture, "narrow window before horizontal scroll");
                grid.HorizontalScrollingOffset = Math.Min(400, grid.Columns.GetColumnsWidth(DataGridViewElementStates.Visible) - grid.ClientSize.Width);
                Drain();
                Check(grid.HorizontalScrollingOffset > 0, "test exercises horizontal scrolling");
                HeaderAlignment(fixture, "after horizontal scroll");
                grid.FirstDisplayedScrollingRowIndex = 10;
                Drain();
                HeaderAlignment(fixture, "after vertical scroll");
                grid.Columns[6].Width += 120;
                Drain();
                HeaderAlignment(fixture, "resize while horizontally scrolled");
                fixture.Form.WindowState = FormWindowState.Maximized;
                Drain();
                HeaderAlignment(fixture, "restored maximized");
                Check(grid.Rows.Count == 20, "layout changes preserve the returned records");
            }
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                TestProtocolAndDebounce();
                TestStaleResultsAndClosing();
                TestTypingDuringCatalogLoad();
                TestHeaderLayout();
                Console.WriteLine("PASS: " + assertions + " backup column-filter assertions (protocol, debounce, stale replies, paging, native DPI layout).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
