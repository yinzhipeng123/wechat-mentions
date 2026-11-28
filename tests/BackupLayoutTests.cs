using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // Run with the production DPI manifest. The preview uses only synthetic responses.
    internal static class BackupLayoutTests
    {
        private static int assertions;
        private static readonly DateTime SampleDate = new DateTime(2026, 11, 28, 11, 36, 2);
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize { public int Width; public int Height; }
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, ref NativeSize size);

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
        { for (int count = 0; count < 5; count++) Application.DoEvents(); }

        private static BackupPage SamplePage()
        {
            return new BackupPage {
                page = 1, pages = 3, total = 229, page_size = 100,
                records = Enumerable.Range(1, 30).Select(index => new BackupRecord {
                    event_id = "layout-event-" + index, account_id = "layout-account-a", account_name = "合成账号 A",
                    conversation_id = "layout-room", conversation_name = "合成测试工作群", sender_name = "合成发送人",
                    recipient_name = "合成测试工作群", direction = index % 2 == 0 ? "sent" : "received",
                    timestamp = 1795824000 + index, original_name = "用于检验较长文件名称显示与列宽调整的示例文件_" + index + ".xlsx",
                    kind = "file", quality = "original", status = "backed_up",
                    relative_path = "合成账号 A/2026-11/合成测试工作群/文件/用于检验长路径自动换行的示例文件_" + index + ".xlsx",
                    size = 123456, sha256 = new string('a', 64), backup_time = 1795824001 + index
                }).ToList()
            };
        }

        private static BackupResponse Response(Dictionary<string, object> request)
        {
            if ((string)request["action"] == "backup_catalog")
                return new BackupResponse {
                    accounts = new List<BackupAccount> {
                        new BackupAccount { account_id = "layout-account-a", account_name = "合成账号 A" },
                        new BackupAccount { account_id = "layout-account-b", account_name = "合成账号 B" }
                    },
                    conversations = new List<BackupConversation> {
                        new BackupConversation { account_id = "layout-account-a", conversation_id = "layout-room", conversation_name = "合成测试工作群" }
                    }
                };
            return new BackupResponse { page = SamplePage(), failures = new List<object>() };
        }

        private static BackupForm CreateForm(bool preview)
        {
            var settings = new BackupSettings {
                Root = @"D:\SyntheticBackupPreview", Enabled = true, AccountsConfigured = true,
                IntervalSeconds = 60, AccountIds = new List<string> { "layout-account-a", "layout-account-b" }
            };
            var form = new BackupForm(settings, request => Task.FromResult(Response(request)));
            form.AllowClose = true;
            form.Text = "备份界面布局验证 · 仅合成数据";
            form.StartPosition = FormStartPosition.Manual;
            form.Location = Screen.PrimaryScreen.WorkingArea.Location + new Size(20, 20);
            form.ShowInTaskbar = preview;
            if (!preview) form.Opacity = 0;
            form.SetLocalAccounts(new[] {
                new AccountOption { Id = "layout-account-a", Label = "合成账号 A" },
                new AccountOption { Id = "layout-account-b", Label = "合成账号 B" }
            });
            // Saving validates the live source directory; keep that unrelated path unavailable.
            Named<Button>(form, "保存备份设置").Enabled = false;
            form.Show();
            form.OpenFor("layout-account-a");
            form.ShowSchedule(new[] {
                new BackupAccountStatus { AccountId = "layout-account-a", Label = "合成账号 A", Detail = "正在备份文件与照片 392 / 17046" },
                new BackupAccountStatus { AccountId = "layout-account-b", Label = "合成账号 B", Detail = "已备份 993 项，待取得 664 项，失败 0 项", LastChecked = SampleDate }
            }, false, SampleDate);
            foreach (DateTimePicker date in Descendants(form).OfType<DateTimePicker>()) date.Value = SampleDate;
            Drain();
            return form;
        }

        private static Rectangle VisibleBounds(Control control)
        {
            Rectangle visible = control.RectangleToScreen(control.ClientRectangle);
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
                visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
            return visible;
        }

        private static void FullControl(Control control, string context)
        {
            Rectangle actual = control.RectangleToScreen(control.ClientRectangle);
            Rectangle visible = VisibleBounds(control);
            Check(actual.Width > 0 && actual.Height > 0 && visible.Width >= actual.Width - 1 && visible.Height >= actual.Height - 1,
                context + " clips " + (control.AccessibleName ?? control.Text) + ": actual=" + actual.Size + ", visible=" + visible.Size +
                (visible.Size == actual.Size ? "" : AncestorGeometry(control)));
        }

        private static string AncestorGeometry(Control control)
        {
            var values = new List<string>();
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                ScrollableControl scroll = parent as ScrollableControl;
                values.Add(parent.GetType().Name + "=" + parent.ClientSize +
                    (scroll == null ? "" : ", display=" + scroll.DisplayRectangle + ", scroll=" + scroll.AutoScrollPosition + ", vertical=" + scroll.VerticalScroll.Visible));
            }
            return " [" + String.Join("; ", values) + "]";
        }

        private static void Reach(Control control)
        {
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                ScrollableControl scrolling = parent as ScrollableControl;
                if (scrolling != null && scrolling.AutoScroll) scrolling.ScrollControlIntoView(control);
            }
            Drain();
        }

        private static void ResetScrolling(Control form)
        {
            foreach (ScrollableControl scrolling in Descendants(form).OfType<ScrollableControl>().Where(control => control.AutoScroll))
                scrolling.AutoScrollPosition = Point.Empty;
            Drain();
        }

        private static void ContentFits(BackupForm form, bool scroll, string context)
        {
            foreach (Button button in Descendants(form).OfType<Button>())
            {
                if (scroll) Reach(button);
                FullControl(button, context);
                Size text = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                Check(button.ClientSize.Width >= text.Width && button.ClientSize.Height >= text.Height,
                    context + " button text is truncated: " + button.Text + ", text=" + text + ", client=" + button.ClientSize);
            }
            foreach (Label label in Descendants(form).OfType<Label>().Where(control => !String.IsNullOrEmpty(control.Text)))
            {
                if (scroll) Reach(label);
                FullControl(label, context);
                int width = Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal);
                Size text = TextRenderer.MeasureText(label.Text, label.Font, new Size(width, Int32.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
                Check(label.ClientSize.Height >= text.Height + label.Padding.Vertical,
                    context + " label text is clipped: " + label.Text + ", needed=" + (text.Height + label.Padding.Vertical) + ", actual=" + label.ClientSize.Height);
            }
            foreach (DateTimePicker date in Descendants(form).OfType<DateTimePicker>())
            {
                if (scroll) Reach(date);
                FullControl(date, context);
                NativeSize ideal = new NativeSize();
                Check(SendMessage(date.Handle, 0x100F, IntPtr.Zero, ref ideal) != IntPtr.Zero && ideal.Width > 0,
                    "native date picker ideal size available");
                Check(date.Width >= ideal.Width && date.Height >= ideal.Height,
                    context + " date text/checkbox clipped: needed=" + ideal.Width + "x" + ideal.Height + ", actual=" + date.Size);
            }
            Label pages = (Label)typeof(BackupForm).GetField("pages", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            FullControl(pages, context + " pagination");
            Check(pages.ClientSize.Height >= TextRenderer.MeasureText(pages.Text, pages.Font).Height + pages.Padding.Vertical,
                context + " page count text clipped");
            TextBox detail = Named<TextBox>(form, "选中备份详情");
            FullControl(detail, context + " details");
            Check(detail.ClientSize.Height >= detail.Font.Height * 3, context + " detail region must show at least three lines");
            Check(detail.Multiline && detail.ReadOnly && detail.ScrollBars != ScrollBars.None, "long details remain readable using scrolling");
        }

        private static void DragSplit(SplitContainer split, string context)
        {
            Check(split.Orientation == Orientation.Horizontal && !split.IsSplitterFixed && split.Enabled, context + " split can be dragged");
            int before = split.SplitterDistance;
            int minimum = split.Panel1MinSize;
            int maximum = split.ClientSize.Height - split.SplitterWidth - split.Panel2MinSize;
            int target = before + 70 <= maximum ? before + 70 : before - 70;
            Check(target >= minimum && target <= maximum && target != before, context + " split has adjustment room");
            split.SplitterDistance = target;
            Drain();
            Check(Math.Abs(split.SplitterDistance - target) <= 1, context + " user position survives layout");
            Check(split.Panel1.Height != before && split.Panel2.Height > 0, context + " changes panel allocation");
            split.SplitterDistance = before;
            Drain();
        }

        private static void Metrics(Control control, int depth)
        {
            var table = control as TableLayoutPanel;
            string text = (control.AccessibleName ?? control.Text ?? "").Replace("\r", " ").Replace("\n", " ");
            if (text.Length > 90) text = text.Substring(0, 90);
            Console.WriteLine(new string(' ', depth * 2) + control.GetType().Name + " [" + text + "] bounds=" + control.Bounds +
                " client=" + control.ClientSize + " preferred=" + control.PreferredSize + " auto=" + control.AutoSize +
                " dock=" + control.Dock + " anchor=" + control.Anchor + " min=" + control.MinimumSize + " max=" + control.MaximumSize +
                " margin=" + control.Margin + " padding=" + control.Padding + " font=" + control.Font.Size + "/" + control.Font.Height +
                (table == null ? "" : " rows=" + String.Join(",", table.GetRowHeights()) + " cols=" + String.Join(",", table.GetColumnWidths()) +
                    " rowstyles=" + String.Join(",", table.RowStyles.Cast<RowStyle>().Select(style => style.SizeType + ":" + style.Height))));
            if (control is DataGridView || control is NumericUpDown) return;
            foreach (Control child in control.Controls) Metrics(child, depth + 1);
        }

        private static void DumpMetrics(BackupForm form)
        {
            Console.WriteLine("INITIAL");
            Metrics(form, 0);
            form.WindowState = FormWindowState.Maximized;
            Drain();
            Console.WriteLine("MAXIMIZED");
            Metrics(form, 0);
        }

        private static void CompactSettings(BackupForm form, string context, bool initial)
        {
            NumericUpDown interval = Named<NumericUpDown>(form, "备份检查间隔秒");
            Label caption = Descendants(form).OfType<Label>().Single(label => label.Text == "检查间隔");
            Rectangle numberBounds = interval.RectangleToScreen(interval.ClientRectangle);
            Rectangle captionBounds = caption.RectangleToScreen(caption.ClientRectangle);
            Check(Math.Abs(numberBounds.Top - captionBounds.Top) <= interval.Font.Height,
                context + " interval editor must align with its caption without oversized empty margins: editor=" + numberBounds + ", caption=" + captionBounds);
            DataGridView grid = Named<DataGridView>(form, "文件与照片收发清单");
            if (initial && form.ClientSize.Height >= form.Font.Height * 30)
                Check(grid.DisplayedRowCount(false) >= 6,
                    context + " default allocation must leave space for at least six complete ledger rows: actual=" + grid.DisplayedRowCount(false));
        }

        private static void Run(BackupForm form)
        {
            ContentFits(form, true, "initial window after scrolling");
            ResetScrolling(form);
            form.WindowState = FormWindowState.Maximized;
            Drain();
            using (Graphics graphics = form.CreateGraphics())
                Console.WriteLine("Actual display DPI: " + graphics.DpiX + " x " + graphics.DpiY);
            CompactSettings(form, "maximized initial layout", true);
            ContentFits(form, false, "maximized");
            TextBox states = Named<TextBox>(form, "各账号备份进度");
            FullControl(states, "maximized progress");
            Check(states.ClientSize.Height >= states.Font.Height * 2, "two account progress lines are visible");
            SplitContainer[] splits = Descendants(form).OfType<SplitContainer>().ToArray();
            Check(splits.Length >= 2, "control/list and list/detail allocations have separate draggable dividers");
            foreach (SplitContainer split in splits) DragSplit(split, split.AccessibleName ?? "backup region");
            ContentFits(form, false, "after splitter drag");
            DataGridView grid = Named<DataGridView>(form, "文件与照片收发清单");
            int originalWidth = grid.Columns[6].Width;
            Check(grid.AllowUserToResizeColumns && grid.Columns[6].Resizable != DataGridViewTriState.False, "file name column is user-resizable");
            grid.Columns[6].Width = originalWidth + 100;
            Drain();
            Check(grid.Columns[6].Width > originalWidth, "file name column retains wider allocation");
            grid.Columns[6].Width = originalWidth;
            form.WindowState = FormWindowState.Normal;
            form.Size = form.MinimumSize;
            Drain();
            ContentFits(form, true, "minimum window after scrolling");
            CompactSettings(form, "minimum window after resizing", false);
            ResetScrolling(form);
            form.WindowState = FormWindowState.Maximized;
            Drain();
            ContentFits(form, true, "restored maximized after scrolling");
            CompactSettings(form, "restored maximized layout", false);
            Check(Named<DataGridView>(form, "文件与照片收发清单").Rows.Count == 30, "resizing preserves the displayed ledger records");
            Console.WriteLine("PASS: " + assertions + " backup layout assertions (real DPI, readable controls, draggable regions, minimum window).");
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                bool preview = args.Contains("--preview");
                using (BackupForm form = CreateForm(preview))
                {
                    if (args.Contains("--metrics")) DumpMetrics(form);
                    else if (preview) { form.WindowState = FormWindowState.Maximized; Application.Run(form); }
                    else Run(form);
                    form.StopAsync().GetAwaiter().GetResult();
                }
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
