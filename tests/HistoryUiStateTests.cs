using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WechatMentions
{
    // Synthetic fixtures only. Browser launches are injected and never executed.
    internal static class HistoryUiStateTests
    {
        private const string AccountA = "synthetic-status-a";
        private const string AccountB = "synthetic-status-b";
        private const string ResultTime = "2026-12-04 09:20:00";
        private static int assertions;
        private static bool screenshots;
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr handle, int message, IntPtr wParam, IntPtr lParam);

        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static T Field<T>(HistoryForm form, string name)
        { return (T)typeof(HistoryForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form); }

        private static IEnumerable<Control> Descendants(Control root)
        {
            foreach (Control child in root.Controls)
            { yield return child; foreach (Control descendant in Descendants(child)) yield return descendant; }
        }

        private static void Drain()
        { for (int i = 0; i < 5; i++) Application.DoEvents(); }

        private static void DateChanged(DateTimePicker picker)
        {
            // The Checked setter does not emit the native user-change notification.
            typeof(DateTimePicker).GetMethod("OnValueChanged", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(picker, new object[] { EventArgs.Empty });
            Drain();
        }

        private static void Screenshot(HistoryForm form, string state)
        {
            if (!screenshots) return;
            foreach (ScrollableControl scroll in new[] { (Control)form }.Concat(Descendants(form))
                .OfType<ScrollableControl>().Where(control => control.AutoScroll))
                scroll.AutoScrollPosition = Point.Empty;
            Drain();
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "history-ui-" + state + ".png");
            using (var image = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
                image.Save(path, ImageFormat.Png);
            }
            Console.WriteLine("Synthetic UI screenshot: " + path);
        }

        private static HistoryRecord Record(int index, string mentionType)
        {
            return new HistoryRecord { Id = "synthetic-record-" + index, GroupId = "synthetic-group",
                GroupName = "虚构项目群", SenderId = "synthetic-sender", SenderName = "虚构联系人",
                Body = "@演示账号 请查看这条虚构消息。", MentionType = mentionType,
                Timestamp = 1796346000 + index, ReplyEvidence = "not-observed" };
        }

        private static HistoryResult Result(int count, string account)
        {
            return new HistoryResult { AccountId = account, AccountName = "虚构账号", ReadState = "ready",
                Complete = true, FilesRead = 1, FilesTotal = 1, DirectCount = count, AllCount = 2,
                UnknownCount = 90, ScannedCount = 286, LastSuccess = ResultTime,
                Coverage = "本机 1/1 个消息分库 · 仅覆盖当前电脑保存且可读取的历史。",
                Summary = "已确认直接 @我 " + count + " 条，@所有人 2 条；扫描 286 条群消息。",
                ReadDetails = "结果时间：" + ResultTime + "\r\n扫描群消息：286 条\r\n直接 @我：" + count
                    + " 条\r\n@所有人：2 条\r\n无法判断：90 条\r\n分库：1/1\r\n"
                    + "这部分可能包含普通群消息，不代表遗漏了同等数量的 @消息；仅凭此数量无法判断实际漏掉多少条。\r\n"
                    + "直接提及与所有人提及可能重叠，同一消息不会重复展示。",
                Records = Enumerable.Range(1, count).Select(i => Record(i, "direct")).ToList() };
        }

        private static SourceStatus Status(string state, HistoryResult result)
        {
            return new SourceStatus { State = state, Headline = "已找到历史提及", ClientVersion = "4.2.0.53",
                Detail = "仅显示已确认的 @消息；部分消息缺少可识别的 @标识，无法判断是否提及你。\r\n仅覆盖当前电脑保存且可读取的历史。",
                Coverage = result.Coverage, LastSuccess = result.LastSuccess, ReadDetails = result.ReadDetails };
        }

        private static HistoryForm Create(List<System.Diagnostics.ProcessStartInfo> launches)
        {
            var form = new HistoryForm(launches.Add) { AllowClose = true, ShowInTaskbar = false, Opacity = 0 };
            form.SetAccounts(new List<AccountOption> { new AccountOption { Id = AccountA, Label = "虚构账号甲" },
                new AccountOption { Id = AccountB, Label = "虚构账号乙" } }, AccountA);
            form.Show(); Drain();
            return form;
        }

        private static void StatusAndDetails()
        {
            var launches = new List<System.Diagnostics.ProcessStartInfo>();
            using (HistoryForm form = Create(launches))
            {
                HistoryResult result = Result(3, AccountA);
                form.SetHistory(result);
                form.SetStatus(Status("ready", result)); Drain();
                Label caption = Field<Label>(form, "stateCaption");
                Panel card = Field<Panel>(form, "statusCard");
                Check(caption.Text == "数据状态 · 本次读取完成", "unknown metadata does not change the completed read caption");
                Check(card.BackColor == WechatTheme.CardSoft, "unknown metadata alone does not produce warning styling");
                Check(!Field<Label>(form, "resultCaption").Text.Contains("不完整"), "list does not use unknown metadata as incomplete-read evidence");
                Screenshot(form, "completed");
                Button toggle = Field<Button>(form, "readingDetailsToggle");
                TextBox details = Field<TextBox>(form, "readDetailsText");
                Check(toggle.AccessibleName == "查看读取详情" && toggle.TabStop, "reading details exposes a stable keyboard accessible action");
                Check(!details.Visible, "reading details starts collapsed");
                toggle.PerformClick(); Drain();
                Check(details.Visible && toggle.Text.Contains("收起"), "details opens and offers collapse");
                Check(details.ReadOnly && details.Multiline && details.ScrollBars != ScrollBars.None
                    && details.AccessibleName == "读取详情", "details is a labelled readonly scrollable text control");
                Check(details.Text.Contains("286") && details.Text.Contains("90") && details.Text.Contains("1/1")
                    && details.Text.Contains(ResultTime) && details.Text.Contains("普通群消息")
                    && details.Text.Contains("不代表遗漏"), "details retains counters, provenance and unknown explanation");
                Screenshot(form, "details-expanded");
                details.SelectAll();
                Check(details.SelectedText == details.Text && details.ContextMenuStrip != null,
                    "details supports selecting all text and an explicit copy menu without modifying user clipboard");
                Check(toggle.Focus(), "details toggle accepts keyboard focus");
                SendMessage(toggle.Handle, 0x100, new IntPtr(0x20), IntPtr.Zero);
                SendMessage(toggle.Handle, 0x101, new IntPtr(0x20), IntPtr.Zero); Drain();
                Check(!details.Visible, "Space activates focused details toggle and collapses details");
                toggle.PerformClick(); Drain();
                string[] states = { "partial", "auxiliary", "limit", "unavailable", "cancelled", "idle" };
                string[] captions = { "数据状态 · 部分消息读取失败", "数据状态 · 读取完成，部分信息获取失败",
                    "数据状态 · 已达到本次读取上限", "数据状态 · 本次未能读取", "数据状态 · 本次读取已取消", "数据状态 · 尚未读取" };
                for (int i = 0; i < states.Length; i++)
                {
                    SourceStatus status = Status(states[i], result);
                    status.Detail = "当前请求的合成状态说明：" + states[i];
                    form.SetStatus(status); Drain();
                    Check(caption.Text == captions[i], states[i] + " has its own accurate execution caption");
                    if (states[i] == "partial" || states[i] == "auxiliary" || states[i] == "limit" || states[i] == "unavailable")
                        Check(card.BackColor == WechatTheme.Warning, states[i] + " remains a visible warning even with confirmed records");
                }
                form.SetStatus(Status("ready", result));
                SourceStatus reading = Status("reading", result);
                reading.IsRefreshing = true; reading.RetainsPreviousResult = true;
                reading.LastSuccess = "2099-01-01 00:00:00"; reading.Coverage = "新请求尚无结果";
                reading.ReadDetails = "本次请求正在读取";
                form.SetStatus(reading); Drain();
                Check(caption.Text == "数据状态 · 正在读取" && Field<Label>(form, "resultCaption").Text.Contains("上次结果"),
                    "refresh explicitly identifies the retained result batch");
                Check(Field<Label>(form, "lastSuccessValue").Text == ResultTime
                    && Field<Label>(form, "coverageValue").Text == result.Coverage,
                    "new request progress cannot overwrite retained batch time or coverage");
                Check(details.Text.Contains(ResultTime) && details.Text.Contains("286"), "refresh retains original detailed batch counters");
                Screenshot(form, "reading");
                SourceStatus cancelled = Status("cancelled", result);
                cancelled.RetainsPreviousResult = true; cancelled.ReadDetails = "本次请求已取消";
                form.SetStatus(cancelled); Drain();
                Check(Field<Label>(form, "resultCaption").Text.Contains("上次结果")
                    && Field<Label>(form, "lastSuccessValue").Text == ResultTime,
                    "cancel retains the old result and its actual time");
                Check(Field<DataGridView>(form, "grid").Rows.Count == 3 && details.Text.Contains("286"),
                    "cancel does not publish or discard the old result counters");
                SourceStatus failed = Status("unavailable", result);
                failed.RetainsPreviousResult = true; failed.ReadDetails = "本次读取失败：合成来源不可用";
                form.SetStatus(failed); Drain();
                Check(details.Text.Contains("合成来源不可用") && details.Text.Contains(ResultTime),
                    "read failure details coexist with retained result provenance");
                Check(launches.Count == 0, "status and details interactions never activate the website");
            }
        }

        private static void EmptyFiltersPagingAndAccounts()
        {
            var launches = new List<System.Diagnostics.ProcessStartInfo>();
            using (HistoryForm form = Create(launches))
            {
                HistoryResult empty = Result(0, AccountA);
                empty.AllCount = 0;
                form.SetHistory(empty); form.SetStatus(Status("ready", empty)); Drain();
                Label caption = Field<Label>(form, "resultCaption");
                Check(caption.Text.Contains("本次未找到可确认的直接 @我消息"), "true empty direct scope has a qualified empty message");
                Field<CheckBox>(form, "everyone").Checked = true; Drain();
                Check(caption.Text.Contains("本次未找到可确认的提及消息"), "true empty including all uses the correct scope");
                Field<CheckBox>(form, "everyone").Checked = false;
                HistoryResult result = Result(120, AccountA);
                form.SetHistory(result); form.SetStatus(Status("ready", result)); Drain();
                DataGridView grid = Field<DataGridView>(form, "grid");
                Check(grid.Rows.Count == 100, "status changes preserve first-page size");
                Field<Button>(form, "nextButton").PerformClick(); Drain();
                Check(grid.Rows.Count == 20 && Field<Label>(form, "pageCaption").Text.Contains("2 / 2"), "paging still shows remaining records");
                string stateBeforeFilter = Field<Label>(form, "stateCaption").Text;
                DateTimePicker start = Field<DateTimePicker>(form, "start");
                start.Value = new DateTime(2030, 1, 1); start.Checked = true; DateChanged(start);
                Check(grid.Rows.Count == 0 && caption.Text.Contains("当前筛选下没有匹配记录"), "filter exclusion differs from a read with zero confirmed mentions");
                Check(Field<Label>(form, "stateCaption").Text == stateBeforeFilter
                    && Field<Label>(form, "lastSuccessValue").Text == ResultTime,
                    "filters do not change execution outcome or result provenance");
                start.Checked = false; DateChanged(start);
                Check(grid.Rows.Count == 100, "clearing a filter restores first page");
                Button details = Field<Button>(form, "readingDetailsToggle");
                details.PerformClick(); Drain();
                Field<ComboBox>(form, "accounts").SelectedIndex = 1; Drain();
                Check(grid.Rows.Count == 0 && Field<TextBox>(form, "selectedBody").Text.Length == 0,
                    "account switch clears previous account messages and body");
                Check(!Field<TextBox>(form, "readDetailsText").Visible
                    && !Field<TextBox>(form, "readDetailsText").Text.Contains(ResultTime), "account switch collapses and clears previous result details");
                form.SetHistory(result); Drain();
                Check(grid.Rows.Count == 0 && !Field<TextBox>(form, "readDetailsText").Text.Contains("286"),
                    "a late result belonging to the previous account cannot restore its messages or details");
                HistoryResult accountB = Result(2, AccountB);
                accountB.LastSuccess = "2026-12-04 10:00:00";
                form.SetHistory(accountB); form.SetStatus(Status("ready", accountB)); Drain();
                Check(grid.Rows.Count == 2 && Field<Label>(form, "lastSuccessValue").Text == accountB.LastSuccess,
                    "selected account accepts its own result after rejecting old-account data");
                Check(launches.Count == 0, "filtering and account changes never activate the website");
            }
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

        private static void VisibleInAncestors(Control control, string context)
        {
            Reach(control);
            Rectangle actual = control.RectangleToScreen(control.ClientRectangle);
            Rectangle visible = actual;
            for (Control parent = control.Parent; parent != null; parent = parent.Parent)
                visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
            Check(control.Visible && actual.Width > 0 && actual.Height > 0
                && visible.Width >= actual.Width - 1 && visible.Height >= actual.Height - 1,
                context + " is reachable without clipping: " + control.AccessibleName + "; actual=" + actual + ", visible=" + visible);
        }

        private static void ControlledScaleLayout()
        {
            // Exercise proportional control/font scaling without changing desktop settings.
            // This supplements the native-DPI tests; it is not a monitor-DPI change test.
            foreach (int targetDpi in new[] { 96, 120, 144, 192 })
            {
                var launches = new List<System.Diagnostics.ProcessStartInfo>();
                var allocatedFonts = new List<Font>();
                try
                {
                    using (HistoryForm form = Create(launches))
                    {
                        HistoryResult result = Result(3, AccountA);
                        form.SetHistory(result);
                        SourceStatus status = Status("reading", result);
                        status.IsRefreshing = true; status.RetainsPreviousResult = true;
                        form.SetStatus(status);
                        Field<Button>(form, "readingDetailsToggle").PerformClick(); Drain();
                        float nativeDpi;
                        using (Graphics graphics = form.CreateGraphics()) nativeDpi = graphics.DpiX;
                        float factor = targetDpi / nativeDpi;
                        List<Control> controls = new[] { (Control)form }.Concat(Descendants(form)).ToList();
                        Dictionary<Control, Font> originalFonts = controls.ToDictionary(control => control, control => control.Font);
                        form.SuspendLayout();
                        typeof(HistoryForm).GetField("layoutReady", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, false);
                        form.AutoScaleMode = AutoScaleMode.None;
                        foreach (Control control in controls)
                        {
                            Font original = originalFonts[control];
                            Font scaled = new Font(original.FontFamily, original.Size * factor, original.Style, original.Unit);
                            allocatedFonts.Add(scaled);
                            control.Font = scaled;
                        }
                        form.Scale(new SizeF(factor, factor));
                        // This is a cached physical-pixel size, not a Control property;
                        // scale it with the simulated initial-DPI coordinate system.
                        FieldInfo minimumWidth = typeof(HistoryForm).GetField("minimumPageWidth", BindingFlags.Instance | BindingFlags.NonPublic);
                        minimumWidth.SetValue(form, (int)Math.Round((int)minimumWidth.GetValue(form) * factor));
                        typeof(HistoryForm).GetField("layoutReady", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, true);
                        form.ResumeLayout(true); Drain();
                        typeof(HistoryForm).GetMethod("ArrangeStatusCard", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
                        Drain();
                        string context = "controlled " + targetDpi + " DPI layout from native " + nativeDpi;
                        Button read = Field<Button>(form, "refreshButton");
                        Button cancel = Field<Button>(form, "cancelButton");
                        Button toggle = Field<Button>(form, "readingDetailsToggle");
                        TextBox details = Field<TextBox>(form, "readDetailsText");
                        foreach (FormWindowState windowState in new[] { FormWindowState.Normal, FormWindowState.Maximized })
                        {
                            form.WindowState = windowState; Drain();
                            if (windowState == FormWindowState.Normal) { form.Size = form.MinimumSize; Drain(); }
                            Rectangle readBounds = read.RectangleToScreen(read.ClientRectangle);
                            Rectangle cancelBounds = cancel.RectangleToScreen(cancel.ClientRectangle);
                            Check(read.Size == cancel.Size && readBounds.Left == cancelBounds.Left
                                && readBounds.Right == cancelBounds.Right && readBounds.Bottom < cancelBounds.Top,
                                context + " " + windowState + " action size/edges/gap remain aligned");
                            foreach (Button button in new[] { read, cancel, toggle })
                            {
                                VisibleInAncestors(button, context);
                                Size text = TextRenderer.MeasureText(button.Text, button.Font, Size.Empty,
                                    TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                                Check(button.ClientSize.Width >= text.Width && button.ClientSize.Height >= text.Height,
                                    context + " button text fits: " + button.Text + "; bounds=" + button.ClientSize + ", text=" + text);
                            }
                            VisibleInAncestors(details, context);
                            Check(details.ReadOnly && details.ClientSize.Height >= details.Font.Height * 2,
                                context + " expanded details keeps multiple readable lines");
                            LinkLabel website = Descendants(form).OfType<LinkLabel>().Single(value => value.AccessibleName == "访问 AI工作空间官网");
                            VisibleInAncestors(website, context);
                            Size websiteText = TextRenderer.MeasureText(website.Text, website.Font, Size.Empty,
                                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                            Check(website.ClientSize.Width >= websiteText.Width && website.ClientSize.Height >= websiteText.Height,
                                context + " complete website name and domain remain readable");
                        }
                        Check(launches.Count == 0, context + " layout never opens the website");
                        Console.WriteLine(context + " passed (control/font scaling simulation; desktop DPI unchanged).");
                    }
                }
                finally { foreach (Font font in allocatedFonts) font.Dispose(); }
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                screenshots = args.Contains("--screenshots");
                StatusAndDetails();
                EmptyFiltersPagingAndAccounts();
                ControlledScaleLayout();
                Console.WriteLine("History UI state tests passed: " + assertions + " assertions; synthetic data only.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
