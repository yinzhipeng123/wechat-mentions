using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WechatMentions
{
    // Compile with src/app.manifest. Every account, message and status is synthetic.
    internal static class HistoryLayoutTests
    {
        private static int assertions;
        private const string Account = "synthetic-history-layout";
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize { public int Width; public int Height; }
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr parameter, ref NativeSize size);

        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static IEnumerable<Control> Descendants(Control root)
        {
            foreach (Control child in root.Controls)
            { yield return child; foreach (Control nested in Descendants(child)) yield return nested; }
        }

        private static T Named<T>(Control root, string name) where T : Control
        { return Descendants(root).OfType<T>().Single(control => control.AccessibleName == name); }

        private static T Field<T>(HistoryForm form, string name)
        { return (T)typeof(HistoryForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form); }

        private static void Drain()
        { for (int index = 0; index < 5; index++) Application.DoEvents(); }

        private static HistoryResult Sample()
        {
            return new HistoryResult { AccountId = Account, AccountName = "合成布局账号", Complete = false,
                Coverage = "本机可读取范围：2 个消息分库；部分旧消息尚未同步，不代表全部历史。",
                LastSuccess = "2026-11-28 21:30:00", DirectCount = 120, ScannedCount = 4800,
                ReplyCoverage = "部分来源尚不可读；未见群内回复不等于没有回复。",
                Records = Enumerable.Range(1, 120).Select(index => new HistoryRecord {
                    Id = index.ToString("x64"), IdentityType = "server", IdentityScope = new string('a', 64),
                    IdentityFingerprint = new string('b', 64), GroupId = "synthetic-layout-room",
                    GroupName = "合成工作群 · 字号与布局验证", SenderId = "synthetic-layout-sender",
                    SenderName = "合成发送人", MentionType = "direct", Timestamp = 1795872000 - index,
                    ReplyEvidence = "same-second-uncertain",
                    Body = "@合成布局账号 这是一条仅用于检查主窗口字号与中文显示的合成消息。\r\n"
                        + "放大字体后，状态、筛选、表格与正文应保持清晰；此处可选择文字并复制。\r\n"
                        + "第三行用于验证正文滚动，不包含真实聊天内容。"
                }).ToList() };
        }

        private static SourceStatus Status(bool reading)
        {
            return new SourceStatus { State = reading ? "reading" : "partial", IsRefreshing = reading,
                Headline = reading ? "正在刷新历史提及" : "历史提及已读取，部分来源需核实",
                Detail = "本次已取得的提及可以继续查看。部分消息分库或发送状态尚未验证，显示结果仅代表本机当前可读范围，请结合完整正文和回复依据核实。",
                ClientVersion = "4.2.0.53", Coverage = Sample().Coverage, LastSuccess = "2026-11-28 21:30:00" };
        }

        private static void Reach(Control control)
        {
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
            {
                ScrollableControl scroll = parent as ScrollableControl;
                if (scroll != null && scroll.AutoScroll) scroll.ScrollControlIntoView(control);
            }
            Drain();
        }

        private static void FullControl(Control control, string context)
        {
            Reach(control);
            Rectangle actual = control.RectangleToScreen(control.ClientRectangle);
            Rectangle visible = actual;
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
                visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
            Check(control.Visible && actual.Width > 0 && actual.Height > 0
                && visible.Width >= actual.Width - 1 && visible.Height >= actual.Height - 1,
                context + " clipped control: " + (control.AccessibleName ?? control.Text)
                + "; actual=" + actual.Size + ", visible=" + visible.Size);
        }

        private static void LabelFits(Label label, string context)
        {
            FullControl(label, context);
            Size text = TextRenderer.MeasureText(label.Text, label.Font,
                new Size(Math.Max(1, label.ClientSize.Width - label.Padding.Horizontal), Int32.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            Check(label.ClientSize.Height >= text.Height + label.Padding.Vertical,
                context + " clipped label text: " + label.Text + "; height=" + label.ClientSize.Height
                + ", needed=" + (text.Height + label.Padding.Vertical));
        }

        private static void Typography(HistoryForm history, CommunicationForm communication)
        {
            using (Graphics graphics = history.CreateGraphics())
            {
                float baseline = communication.Font.GetHeight(graphics);
                Check(history.Font.Unit == GraphicsUnit.Point, "main form uses scalable point font");
                Check(history.Font.FontFamily.Name == communication.Font.FontFamily.Name
                    && Math.Abs(history.Font.GetHeight(graphics) - baseline) < 1,
                    "main form normal font matches communication form effective size");
                foreach (Control control in Descendants(history).Where(value => value is Label || value is Button
                    || value is ComboBox || value is TextBox || value is DateTimePicker || value is CheckBox))
                    Check(control.Font.GetHeight(graphics) >= baseline - 1,
                        "normal interface text is not smaller than communication form: " + (control.AccessibleName ?? control.Text));
                DataGridView grid = Named<DataGridView>(history, "历史提及消息列表");
                Check(grid.DefaultCellStyle.Font.GetHeight(graphics) >= baseline - 1, "grid body font matches normal text");
                Check(grid.ColumnHeadersDefaultCellStyle.Font.GetHeight(graphics) >= baseline - 1, "grid header font matches normal text");
                Console.WriteLine("History layout DPI: " + graphics.DpiX + " x " + graphics.DpiY
                    + "; normal font height=" + history.Font.GetHeight(graphics) + "; communication=" + baseline);
            }
        }

        private static void Layout(HistoryForm form, string context)
        {
            Rectangle area = Screen.FromControl(form).WorkingArea;
            Rectangle client = form.RectangleToScreen(form.ClientRectangle);
            Check(form.WindowState == FormWindowState.Maximized ? area.Contains(client)
                : form.Width <= area.Width && form.Height <= area.Height,
                context + " window content fits display work area");
            FooterLayout(form, context);
            foreach (Button button in Descendants(form).OfType<Button>().Where(value => value.Visible))
            {
                FullControl(button, context);
                Size text = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty,
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                Check(button.ClientSize.Width >= text.Width && button.ClientSize.Height >= text.Height,
                    context + " truncated button: " + button.Text + "; text=" + text + ", client=" + button.ClientSize);
            }
            foreach (string name in new[] { "statusHeadline", "statusDetail", "stateCaption", "replyDetail", "pageCaption" })
                LabelFits(Field<Label>(form, name), context);
            LabelFits(Named<LinkLabel>(form, "访问 AI工作空间官网"), context + " website");
            foreach (Label label in Descendants(form).OfType<Label>().Where(value =>
                value.Text == "群聊" || value.Text.StartsWith("开始日期") || value.Text.StartsWith("结束日期")
                || value.Text == "回复状态")) LabelFits(label, context + " filter caption");
            foreach (ComboBox combo in Descendants(form).OfType<ComboBox>())
            {
                FullControl(combo, context + " selection");
                Check(combo.Height >= combo.PreferredHeight, context + " selector line height fits font");
            }
            foreach (DateTimePicker date in Descendants(form).OfType<DateTimePicker>())
            {
                FullControl(date, context + " date");
                NativeSize ideal = new NativeSize();
                Check(SendMessage(date.Handle, 0x100F, IntPtr.Zero, ref ideal) != IntPtr.Zero && ideal.Width > 0,
                    "native date ideal size is available");
                Check(date.Width >= ideal.Width && date.Height >= ideal.Height,
                    context + " date/checkbox fits enlarged font: actual=" + date.Size + ", ideal=" + ideal.Width + "x" + ideal.Height);
            }
            TextBox body = Named<TextBox>(form, "选中消息的完整正文");
            FullControl(body, context + " body");
            Check(body.Multiline && body.ReadOnly && body.ScrollBars != ScrollBars.None,
                context + " long message remains selectable and scrollable");
            Check(body.ClientSize.Height >= body.Font.Height * 2, context + " message body shows at least two lines");
            DataGridView grid = Named<DataGridView>(form, "历史提及消息列表");
            FullControl(grid, context + " grid");
            int headerText = TextRenderer.MeasureText("回复状态", grid.ColumnHeadersDefaultCellStyle.Font).Height;
            Check(grid.ColumnHeadersHeight >= headerText + grid.ColumnHeadersDefaultCellStyle.Padding.Vertical,
                context + " grid header height fits enlarged font");
            Check(grid.Rows.Count == 100, context + " layout preserves paged synthetic messages");
            Check(grid.Rows[0].Height >= grid.DefaultCellStyle.Font.Height + grid.DefaultCellStyle.Padding.Vertical,
                context + " grid row height fits enlarged font");
            Check(grid.DisplayedRowCount(false) >= 3, context + " list retains at least three complete rows: rows="
                + grid.DisplayedRowCount(false) + ", grid=" + grid.ClientSize + ", rowHeight=" + grid.Rows[0].Height
                + ", headerHeight=" + grid.ColumnHeadersHeight);
        }

        private static void FooterLayout(HistoryForm form, string context)
        {
            LinkLabel website = Named<LinkLabel>(form, "访问 AI工作空间官网");
            Control[] footerControls = new Control[] { website, Named<Button>(form, "文件与照片备份"),
                Named<Button>(form, "沟通助手"), Named<Button>(form, "检查更新") };
            foreach (Control control in footerControls)
            {
                // Do not scroll the form to repair the layout before asserting:
                // the promotion and actions must be visible as soon as it opens.
                Rectangle actual = control.RectangleToScreen(control.ClientRectangle);
                Rectangle visible = actual;
                for (Control parent = control.Parent; parent != null; parent = parent.Parent)
                    visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
                Check(control.Visible && actual.Width > 0 && actual.Height > 0 && actual == visible,
                    context + " footer is immediately visible in full: " + control.AccessibleName);
                if (control != website)
                    Check(!actual.IntersectsWith(website.RectangleToScreen(website.ClientRectangle)),
                        context + " website and footer action do not overlap: " + control.AccessibleName);
            }
            Size websiteText = TextRenderer.MeasureText(website.Text, website.Font, Size.Empty,
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
            Check(website.ClientSize.Width >= websiteText.Width && website.ClientSize.Height >= websiteText.Height,
                context + " full product name and website fit on one line");
            Check(!Descendants(form).Any(control => control.Text.Contains("宠物") || control.Text.Contains("小猫")
                || control.GetType().Name == "CatTitleLabel"), context + " main window contains no pet text or title badge");
        }

        private static void ReadingButtons(HistoryForm form, string context)
        {
            Button refresh = Field<Button>(form, "refreshButton");
            Button cancel = Field<Button>(form, "cancelButton");
            Rectangle restingBounds = refresh.RectangleToScreen(refresh.ClientRectangle);
            form.SetStatus(Status(true)); Drain();
            Rectangle readingBounds = refresh.RectangleToScreen(refresh.ClientRectangle);
            Rectangle cancelBounds = cancel.RectangleToScreen(cancel.ClientRectangle);
            Check(refresh.Size == cancel.Size && readingBounds.Left == cancelBounds.Left
                && readingBounds.Right == cancelBounds.Right, context + " reading and cancel buttons have equal size and aligned edges");
            Check(cancelBounds.Top > readingBounds.Bottom, context + " reading buttons have a positive vertical gap");
            Check(restingBounds.Left == readingBounds.Left && restingBounds.Size == readingBounds.Size,
                context + " revealing cancel preserves the main button horizontal position and size");
            Check(!refresh.Enabled && cancel.Enabled, context + " reading disables duplicate reads and permits cancellation");
            Check(refresh.TextAlign == ContentAlignment.MiddleCenter && cancel.TextAlign == ContentAlignment.MiddleCenter,
                context + " action text is centered");
            FullControl(refresh, context + " reading main button");
            FullControl(cancel, context + " reading cancel button");
            cancel.PerformClick(); Drain();
            Rectangle cancellingBounds = cancel.RectangleToScreen(cancel.ClientRectangle);
            Check(!cancel.Enabled && cancel.Text == "正在取消…", context + " cancellation prevents duplicate clicks");
            Check(cancel.Size == refresh.Size && cancellingBounds.Left == readingBounds.Left,
                context + " cancelling text preserves button alignment");
            form.SetStatus(Status(false)); Drain();
            Rectangle restoredBounds = refresh.RectangleToScreen(refresh.ClientRectangle);
            Check(!cancel.Visible && refresh.Enabled && restoredBounds.Left == restingBounds.Left
                && restoredBounds.Size == restingBounds.Size, context + " completion restores the same main button geometry");
        }

        private static void WebsiteEntry(HistoryForm form, List<ProcessStartInfo> launches)
        {
            LinkLabel website = Named<LinkLabel>(form, "访问 AI工作空间官网");
            Check(launches.Count == 0, "constructing, showing and resizing the main window never opens the website");
            Check(website.Text == "AI工作空间 · teambotgo.com",
                "website entry identifies the product and its destination");
            Check(website.AccessibleRole == AccessibleRole.Link
                && website.AccessibleDescription.Contains("https://teambotgo.com"), "website exposes an accessible destination");
            Reach(website);
            Check(website.TabStop && website.CanSelect && website.Focus(), "website link can receive keyboard focus");
            Check(form.SelectNextControl(website, true, true, true, false)
                && Named<Button>(form, "文件与照片备份").Focused, "Tab moves from the website to the footer actions");
            Check(form.SelectNextControl(Named<Button>(form, "文件与照片备份"), false, true, true, false)
                && website.Focused, "Shift+Tab reaches the website from the footer actions");
            typeof(LinkLabel).GetMethod("OnKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(website, new object[] { new KeyEventArgs(Keys.Enter) });
            Check(launches.Count == 1, "Enter activates the focused native website link once");
            typeof(LinkLabel).GetMethod("OnLinkClicked", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(website, new object[] { new LinkLabelLinkClickedEventArgs(website.Links[0]) });
            Check(launches.Count == 2, "pointer link activation opens the website once");
            foreach (ProcessStartInfo launch in launches)
                Check(launch.FileName == "https://teambotgo.com/?utm_source=wechat_mentions&utm_medium=desktop_app&utm_campaign=app_footer"
                    && launch.UseShellExecute && launch.Verb == "open" && String.IsNullOrEmpty(launch.Arguments),
                    "website opens the HTTPS homepage with only the fixed app UTM parameters in the system browser");
            Check(Field<Label>(form, "statusDetail").ContextMenuStrip != null
                && Named<TextBox>(form, "选中消息的完整正文").ContextMenuStrip != null,
                "existing status and message text copy actions are preserved");

            int backupRequests = 0, communicationRequests = 0, updateRequests = 0;
            form.BackupRequested += delegate { backupRequests++; };
            form.CommunicationRequested += delegate { communicationRequests++; };
            form.UpdateRequested += delegate { updateRequests++; };
            Named<Button>(form, "文件与照片备份").PerformClick();
            Named<Button>(form, "沟通助手").PerformClick();
            Named<Button>(form, "检查更新").PerformClick();
            Check(backupRequests == 1 && communicationRequests == 1 && updateRequests == 1,
                "footer preserves backup, communication and update actions");
        }

        private static void Screenshot(Form form, string suffix)
        {
            foreach (ScrollableControl scroll in Descendants(form).OfType<ScrollableControl>().Where(value => value.AutoScroll))
                scroll.AutoScrollPosition = Point.Empty;
            Drain();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "history-layout-" + suffix + ".png");
            using (var bitmap = new Bitmap(form.Width, form.Height))
            { form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size)); bitmap.Save(path, ImageFormat.Png); }
            Console.WriteLine("Screenshot: " + path);
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var websiteLaunches = new List<ProcessStartInfo>();
                using (var comparison = new CommunicationForm(delegate { throw new InvalidOperationException("Layout test must not read a source."); },
                    delegate { return new DateTimeOffset(2026, 11, 28, 21, 30, 0, TimeSpan.FromHours(8)); }))
                using (var form = new HistoryForm(websiteLaunches.Add))
                {
                    comparison.AllowClose = true; comparison.ShowInTaskbar = false; comparison.Opacity = 0;
                    comparison.Show();
                    form.AllowClose = true; form.ShowInTaskbar = false; form.Opacity = 0;
                    form.SetAccounts(new List<AccountOption> { new AccountOption { Id = Account, Label = "合成布局账号" } }, Account);
                    form.SetHistory(Sample());
                    form.SetStatus(Status(false));
                    form.Show(); Drain();
                    Size initialSize = form.Size;
                    Typography(form, comparison);
                    Layout(form, "default");
                    ReadingButtons(form, "default");
                    if (args.Contains("--screenshots")) Screenshot(form, "default");
                    form.Size = form.MinimumSize; Drain();
                    if (args.Contains("--screenshots")) Screenshot(form, "minimum");
                    Layout(form, "minimum");
                    ReadingButtons(form, "minimum");
                    form.SetStatus(Status(true)); Drain();
                    FullControl(Field<Button>(form, "cancelButton"), "minimum refreshing");
                    LabelFits(Field<Label>(form, "statusDetail"), "minimum refreshing long status");
                    WebsiteEntry(form, websiteLaunches);
                    form.SetStatus(Status(false));
                    form.Size = initialSize; Drain();
                    Layout(form, "restored after minimum");
                    form.WindowState = FormWindowState.Maximized; Drain();
                    Layout(form, "maximized");
                    ReadingButtons(form, "maximized");
                    form.WindowState = FormWindowState.Normal; Drain();
                    form.Close(); comparison.Close();
                }
                Console.WriteLine("History layout tests passed: " + assertions + " assertions; synthetic data only.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
