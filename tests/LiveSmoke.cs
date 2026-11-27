using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // Opt-in release smoke: prints anonymous aggregate metrics only. Never prints message data.
    public sealed class LiveSmokeRunner : MarshalByRefObject
    {
        public override object InitializeLifetimeService() { return null; }

        public int Run()
        {
            Stopwatch watch = Stopwatch.StartNew();
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                AccountCatalog catalog = HistoryWorker.ListAccountsAsync().GetAwaiter().GetResult();
                Console.WriteLine("account_count=" + catalog.Accounts.Count);
                List<HistoryResult> previous = new List<HistoryResult>();
                List<AccountOption> ordered = catalog.Accounts.OrderBy(a => a.Id == catalog.DefaultAccountId ? 0 : 1).ToList();
                for (int accountIndex = 0; accountIndex < ordered.Count; accountIndex++)
                {
                    AccountOption account = ordered[accountIndex];
                    int progressEvents = 0;
                    Stopwatch reading = Stopwatch.StartNew();
                    HistoryResult result;
                    using (HistoryWorker worker = new HistoryWorker(account))
                    {
                        Task<HistoryResult> task = worker.ReadAsync(delegate { System.Threading.Interlocked.Increment(ref progressEvents); });
                        result = task.GetAwaiter().GetResult();
                    }
                    Check(result.AccountId == account.Id, "ACCOUNT_BINDING_FAILED");
                    Check(previous.All(old => !old.Records.Select(r => r.Id).Intersect(result.Records.Select(r => r.Id)).Any()), "CROSS_ACCOUNT_ID_COLLISION");
                    Console.WriteLine("account_index=" + (accountIndex + 1) + " reader_ok=true identity_bound=true elapsed_seconds=" + reading.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                    Console.WriteLine("progress_events=" + progressEvents + " scanned=" + result.ScannedCount + " direct=" + result.DirectCount + " all=" + result.AllCount + " unknown=" + result.UnknownCount + " complete=" + result.Complete.ToString().ToLowerInvariant());
                    Console.WriteLine("records=" + result.Records.Count + " own_display_name_available=" + (!String.IsNullOrWhiteSpace(result.AccountName) && result.AccountName != result.AccountId).ToString().ToLowerInvariant());
                    CheckUi(result, catalog, previous.LastOrDefault());
                    previous.Add(result);
                }
                Console.WriteLine("live_smoke=PASS total_seconds=" + watch.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
                return 0;
            }
            catch (Exception error)
            {
                // No exception message/stack/path: a dependency error may contain private text.
                ReaderException known = error as ReaderException;
                string code = known == null ? "SMOKE_FAILED" : SafeCode(known.Code);
                Console.Error.WriteLine("live_smoke=FAIL code=" + code);
                return 1;
            }
        }

        private static string SafeCode(string code)
        {
            return !String.IsNullOrEmpty(code) && code.Length <= 50 && code.All(c => c == '_' || (c >= 'A' && c <= 'Z')) ? code : "READ_FAILED";
        }

        private static void Check(bool condition, string code)
        {
            if (!condition) throw new ReaderException(code);
        }

        private static void CheckUi(HistoryResult result, AccountCatalog catalog, HistoryResult oldResult)
        {
            using (HistoryForm form = new HistoryForm())
            {
                form.SetAccounts(catalog.Accounts, result.AccountId);
                form.SetSelectedAccountLabel(result.AccountId, result.AccountName);
                form.SetHistory(result);
                form.SetStatus(new SourceStatus {
                    State = result.Complete ? "ready" : "partial", Headline = "已找到历史提及",
                    Detail = result.Summary, Coverage = result.Coverage,
                    LastSuccess = result.LastSuccess, ClientVersion = HistoryWorker.SupportedVersion
                });
                form.Show();
                Application.DoEvents();
                Control[] controls = Controls(form).ToArray();
                DataGridView grid = controls.OfType<DataGridView>().Single();
                ComboBox groups = controls.OfType<ComboBox>().Single(c => c.AccessibleName == "按群聊筛选");
                CheckBox everyone = controls.OfType<CheckBox>().Single();
                DateTimePicker start = controls.OfType<DateTimePicker>().Single(c => c.AccessibleName.StartsWith("开始"));
                DateTimePicker end = controls.OfType<DateTimePicker>().Single(c => c.AccessibleName.StartsWith("结束"));
                TextBox body = controls.OfType<TextBox>().Single();
                List<HistoryRecord> direct = HistoryFilter.Filter(result.Records, null, null, null, false);
                if (oldResult != null)
                {
                    form.SetHistory(oldResult);
                    Check(grid.Rows.Count == Math.Min(100, direct.Count), "LATE_ACCOUNT_RESULT_VISIBLE");
                    Check(grid.Rows.Cast<DataGridViewRow>().Select(r => (HistoryRecord)r.Tag).SequenceEqual(direct.Take(100)), "LATE_ACCOUNT_RECORDS_VISIBLE");
                    Console.WriteLine("other_account_late_result_rejected=true");
                }
                Check(!everyone.Checked && !start.Checked && !end.Checked, "DEFAULT_FILTERS_INVALID");
                Check(grid.Rows.Count == Math.Min(100, direct.Count), "DEFAULT_ROW_COUNT_INVALID");
                Check(grid.Rows.Cast<DataGridViewRow>().Select(r => (HistoryRecord)r.Tag).SequenceEqual(direct.Take(100)), "DEFAULT_SORT_INVALID");
                Console.WriteLine("ui_default_direct_total=" + direct.Count + " ui_default_page_rows=" + grid.Rows.Count);
                everyone.Checked = true;
                Application.DoEvents();
                List<HistoryRecord> included = HistoryFilter.Filter(result.Records, null, null, null, true);
                Check(grid.Rows.Count == Math.Min(100, included.Count), "ALL_ROW_COUNT_INVALID");
                Check(grid.Rows.Cast<DataGridViewRow>().Select(r => (HistoryRecord)r.Tag).SequenceEqual(included.Take(100)), "ALL_SORT_INVALID");
                Console.WriteLine("ui_include_all_total=" + included.Count + " ui_include_all_page_rows=" + grid.Rows.Count);
                if (included.Count > 0)
                {
                    HistoryRecord anchor = direct.FirstOrDefault() ?? included[0];
                    for (int i = 1; i < groups.Items.Count; i++)
                    {
                        FieldInfo id = groups.Items[i].GetType().GetField("Id", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (id != null && String.Equals((string)id.GetValue(groups.Items[i]), anchor.GroupId, StringComparison.Ordinal)) { groups.SelectedIndex = i; break; }
                    }
                    Check(groups.SelectedIndex > 0, "GROUP_SELECTION_FAILED");
                    List<HistoryRecord> grouped = HistoryFilter.Filter(result.Records, anchor.GroupId, null, null, true);
                    Check(grid.Rows.Count == Math.Min(100, grouped.Count), "GROUP_FILTER_INVALID");
                    DateTime localDate = DateTimeOffset.FromUnixTimeSeconds(anchor.Timestamp).LocalDateTime.Date;
                    start.Value = localDate;
                    end.Value = localDate;
                    start.Checked = end.Checked = true;
                    typeof(DateTimePicker).GetMethod("OnValueChanged", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(end, new object[] { EventArgs.Empty });
                    Application.DoEvents();
                    List<HistoryRecord> combination = HistoryFilter.Filter(result.Records, anchor.GroupId, localDate, localDate, true);
                    Check(grid.Rows.Count == Math.Min(100, combination.Count), "COMBINED_FILTER_INVALID");
                    Check(grid.Rows.Cast<DataGridViewRow>().Select(r => (HistoryRecord)r.Tag).SequenceEqual(combination.Take(100)), "COMBINED_RECORDS_INVALID");
                    Check(grid.Rows.Count > 0, "COMBINED_ANCHOR_MISSING");
                    HistoryRecord selected = (HistoryRecord)grid.CurrentRow.Tag;
                    Check(body.ReadOnly && body.Text == (String.IsNullOrEmpty(selected.Body) ? "正文不可取得" : selected.Body), "FULL_BODY_INVALID");
                    Console.WriteLine("ui_group_filtered_total=" + grouped.Count + " ui_group_date_filtered_total=" + combination.Count + " full_body_matches=true");
                }
                else Console.WriteLine("combined_filter_check=SKIPPED_NO_CONFIRMED_RECORDS");
                form.ClearHistory("冒烟检查完成，已清空结果。");
                Check(grid.Rows.Count == 0 && body.Text.Length == 0, "CLEAR_FAILED");
                form.AllowClose = true;
                form.Close();
                Application.DoEvents();
            }
        }

        internal static IEnumerable<Control> Controls(Control root)
        {
            foreach (Control child in root.Controls) {
                yield return child;
                foreach (Control nested in Controls(child)) yield return nested;
            }
        }
    }

    internal static class LiveSmoke
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--synthetic-preview") return SyntheticPreview(args[1]);
            if (args.Length != 1)
            {
                Console.Error.WriteLine("Usage: LiveSmoke.exe <release-directory> OR --synthetic-preview <png-path>");
                return 2;
            }
            string release = Path.GetFullPath(args[0]);
            if (!File.Exists(Path.Combine(release, "reader", "WechatMentions.Reader.exe"))) { Console.Error.WriteLine("code=HELPER_MISSING"); return 2; }
            AppDomain domain = AppDomain.CreateDomain("WechatMentions.LiveSmoke", null, new AppDomainSetup { ApplicationBase = release });
            try
            {
                LiveSmokeRunner runner = (LiveSmokeRunner)domain.CreateInstanceFromAndUnwrap(Assembly.GetExecutingAssembly().Location, typeof(LiveSmokeRunner).FullName);
                return runner.Run();
            }
            finally { AppDomain.Unload(domain); }
        }

        private static int SyntheticPreview(string output)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            List<HistoryRecord> rows = new List<HistoryRecord>();
            for (int i = 0; i < 12; i++) rows.Add(new HistoryRecord {
                Id = "synthetic-" + i, GroupId = i % 2 == 0 ? "synthetic-a" : "synthetic-b",
                GroupName = i % 2 == 0 ? "产品讨论（合成示例）" : "读书小组（合成示例）",
                SenderId = "synthetic-sender", SenderName = i % 2 == 0 ? "小林（示例）" : "小陈（示例）",
                Timestamp = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.FromHours(8)).AddMinutes(i * 30).ToUnixTimeSeconds(),
                Body = "@示例用户 这是一条用于界面检查的合成消息，没有读取真实聊天。\r\n可以在下方查看完整正文并复制。",
                MentionType = i % 4 == 0 ? "all" : "direct"
            });
            using (HistoryForm form = new HistoryForm())
            {
                form.SetHistory(new HistoryResult { AccountId = "synthetic-only", Records = rows, Complete = false, Coverage = "合成示例：2/3 个分库 · 2 个群\n2026-11-27（不保证连续）", LastSuccess = "2026-11-27 16:00:00" });
                form.SetStatus(new SourceStatus { State = "partial", Headline = "合成界面检查：已找到历史提及", Detail = "这里显示的是合成数据。实际程序只展示已验证的提及，并在覆盖不完整时保留提示。消息时间跨度不代表中间没有缺口。", ClientVersion = "4.2.0.53", Coverage = "合成示例：2/3 个分库 · 2 个群\n2026-11-27（不保证连续）", LastSuccess = "2026-11-27 16:00:00" });
                form.Show();
                Application.DoEvents();
                using (Bitmap picture = new Bitmap(form.Width, form.Height)) { form.DrawToBitmap(picture, new Rectangle(Point.Empty, form.Size)); picture.Save(Path.GetFullPath(output), ImageFormat.Png); }
                form.AllowClose = true;
                form.Close();
            }
            Console.WriteLine("synthetic_preview=PASS real_data_read=false");
            return 0;
        }
    }
}
