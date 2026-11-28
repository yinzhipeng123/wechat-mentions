using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WechatMentions
{
    // Every copy operation uses an injected sink. This suite never reads or writes
    // the Windows clipboard and never starts a WeChat process or production reader.
    internal static class UiCopyTests
    {
        private static int assertions;

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wparam, IntPtr lparam);

        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static void Equal<T>(T expected, T actual, string message)
        { Check(EqualityComparer<T>.Default.Equals(expected, actual), message + " (expected " + expected + ", got " + actual + ")"); }

        private static void Drain()
        { for (int index = 0; index < 4; index++) Application.DoEvents(); }

        private static void Raise(object target, Type declaringType, string name, EventArgs arguments)
        {
            MethodInfo method = declaringType.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Check(method != null, "test event exists: " + name);
            method.Invoke(target, new object[] { arguments });
            Drain();
        }

        private static KeyEventArgs Key(Control target, Keys keys)
        {
            var arguments = new KeyEventArgs(keys);
            Raise(target, typeof(Control), "OnKeyDown", arguments);
            return arguments;
        }

        private static void RightClick(DataGridView grid, int column, int row)
        {
            Rectangle bounds = grid.GetCellDisplayRectangle(column, row, false);
            Check(bounds.Width > 0 && bounds.Height > 0, "right-click fixture target is displayed");
            Raise(grid, typeof(Control), "OnMouseDown",
                new MouseEventArgs(MouseButtons.Right, 1, bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2, 0));
        }

        private static bool Open(Control source)
        {
            Check(source.ContextMenuStrip != null, "copy menu attached");
            source.ContextMenuStrip.Show(source, new Point(10, 10));
            Drain();
            return source.ContextMenuStrip.Visible;
        }

        private static ToolStripItem Item(Control source, string name)
        {
            ToolStripItem result = source.ContextMenuStrip.Items[name];
            Check(result != null, "menu item exists: " + name);
            return result;
        }

        private static void CloseMenu(Control source)
        { if (source.ContextMenuStrip != null) source.ContextMenuStrip.Close(); Drain(); }

        private static IEnumerable<Control> Descendants(Control root)
        {
            foreach (Control child in root.Controls)
            { yield return child; foreach (Control nested in Descendants(child)) yield return nested; }
        }

        private static T Named<T>(Control root, string name) where T : Control
        { return Descendants(root).OfType<T>().Single(value => value.Name == name); }

        private sealed class DisplayCapture
        {
            internal Control Owner;
            internal string Caption;
            internal string Text;
        }

        private sealed class CopyCapture
        {
            internal readonly List<string> Writes = new List<string>();
            internal readonly List<DisplayCapture> Views = new List<DisplayCapture>();
            internal readonly List<string> Errors = new List<string>();
            internal void Write(string text) { Writes.Add(text); }
            internal void View(Control owner, string caption, string text)
            { Views.Add(new DisplayCapture { Owner = owner, Caption = caption, Text = text }); }
            internal void Error(Control owner, string message)
            { Check(owner != null, "copy error retains an owner"); Errors.Add(message); }
        }

        private sealed class CommandProbeGrid : DataGridView
        {
            internal bool Preprocess(Keys keys)
            {
                Message message = Message.Create(Handle, 0x100, new IntPtr((int)(keys & Keys.KeyCode)), IntPtr.Zero);
                return base.ProcessCmdKey(ref message, keys);
            }
        }

        private sealed class GridFixture : IDisposable
        {
            internal readonly Form Form = new Form();
            internal readonly CommandProbeGrid Grid = new CommandProbeGrid();
            internal readonly TextBox Other = new TextBox();
            internal readonly CopyCapture Capture = new CopyCapture();
            private readonly Font gridFont = new Font("Segoe UI", 13F);

            internal GridFixture(bool names = true, Func<DataGridViewCell, string> provider = null)
            {
                Form.ShowInTaskbar = false; Form.Opacity = 0; Form.ClientSize = new Size(740, 360);
                Grid.Dock = DockStyle.Fill; Grid.AllowUserToAddRows = false; Grid.AllowUserToDeleteRows = false;
                Grid.Font = gridFont;
                Grid.AutoGenerateColumns = false; Grid.ReadOnly = true; Grid.MultiSelect = true;
                Grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                for (int index = 0; index < 4; index++)
                    Grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "column" + index, HeaderText = "列 " + index, Width = 145 });
                Grid.Columns[3].Visible = false;
                Grid.Rows.Add("Old-A", "Old-B", "Old-C", "HIDDEN-OLD");
                Grid.Rows.Add("Target-A", "Target-B", "Target-C", "HIDDEN-TARGET");
                Grid.Rows[0].Tag = "旧联系人"; Grid.Rows[1].Tag = "新联系人";
                Other.Dock = DockStyle.Bottom; Other.Text = "独立输入框";
                Form.Controls.Add(Grid); Form.Controls.Add(Other);
                UiCopy.AttachGrid(Grid, names ? "复制联系人名称" : null,
                    names ? (Func<DataGridViewRow, string>)(row => (string)row.Tag) : null,
                    provider, Capture.Write, Capture.View, Capture.Error);
                Form.Show(); Drain(); Grid.CurrentCell = Grid.Rows[0].Cells[0]; Grid.Focus(); Drain();
            }

            public void Dispose()
            { CloseMenu(Grid); Form.Close(); Form.Dispose(); gridFont.Dispose(); Drain(); }
        }

        private static void GridMouseTargetsAndSnapshots()
        {
            using (var fixture = new GridFixture())
            {
                DataGridView grid = fixture.Grid;
                Equal(grid.Font, grid.ContextMenuStrip.Font, "grid menu follows the control font");
                grid.Rows[0].Selected = true;
                RightClick(grid, 1, 1);
                Equal(1, grid.CurrentCell.RowIndex, "right click targets clicked row instead of stale selected row");
                Equal(1, grid.CurrentCell.ColumnIndex, "right click targets clicked column");
                Check(Open(grid), "target cell menu opens");
                Item(grid, "copyCell").PerformClick();
                Equal("Target-B", fixture.Capture.Writes.Single(), "cell copy uses clicked cell");
                CloseMenu(grid);

                string longName = "合成联系人 😀 / " + new String('长', 10000) + " · 完整名称";
                grid.Rows[1].Tag = longName;
                RightClick(grid, 0, 1); Check(Open(grid), "name menu opens");
                grid.CurrentCell = grid.Rows[0].Cells[0]; grid.Rows[1].Tag = "刷新后的其他名称";
                Item(grid, "copyName").PerformClick();
                Equal(longName, fixture.Capture.Writes.Last(), "name copy retains complete Unicode opening snapshot");
                CloseMenu(grid);

                RightClick(grid, 2, 1); Check(Open(grid), "cell snapshot menu opens");
                grid.CurrentCell = grid.Rows[0].Cells[1]; grid.Rows[1].Cells[2].Value = "刷新后的其他值";
                Item(grid, "copyCell").PerformClick();
                Equal("Target-C", fixture.Capture.Writes.Last(), "cell copy retains opening value after refresh or selection changes");
                CloseMenu(grid);

                RightClick(grid, 0, 1); Check(Open(grid), "selectable text menu opens");
                grid.CurrentCell = grid.Rows[0].Cells[0];
                Item(grid, "selectText").PerformClick();
                Equal(1, fixture.Capture.Views.Count, "select text action invokes one viewer");
                Equal("Target-A", fixture.Capture.Views[0].Text, "viewer receives complete clicked cell text");
                Check(fixture.Capture.Views[0].Owner == grid, "viewer is owned by grid");
                Check(!String.IsNullOrWhiteSpace(fixture.Capture.Views[0].Caption), "viewer has a useful caption");
                Equal(0, fixture.Capture.Errors.Count, "normal grid copies do not show errors");
            }
        }

        private static void GridRowsAndFormatting()
        {
            using (var fixture = new GridFixture(false))
            {
                DataGridView grid = fixture.Grid;
                Check(grid.ContextMenuStrip.Items["copyName"] == null, "generic grid omits name action");
                grid.Rows[1].Cells[0].Value = "col\tA";
                grid.Rows[1].Cells[1].Value = "B";
                grid.Rows[1].Cells[2].Value = "line1\r\n\"line2\"";
                grid.Columns[2].DisplayIndex = 0;
                grid.Columns[0].DisplayIndex = 1;
                grid.Columns[1].DisplayIndex = 2;
                string expected = "\"line1\r\n\"\"line2\"\"\"\t\"col\tA\"\tB";
                RightClick(grid, 1, 1); Check(Open(grid), "row menu opens after column reorder");
                grid.CurrentCell = grid.Rows[0].Cells[0]; grid.Rows[1].Cells[1].Value = "changed";
                Item(grid, "copyRow").PerformClick();
                Equal(expected, fixture.Capture.Writes.Single(), "row snapshot follows visible display order and quotes tab/newline/quote values");
                Check(!fixture.Capture.Writes[0].Contains("HIDDEN"), "hidden columns cannot leak into copied row");
                Check(!fixture.Capture.Writes[0].Contains("列"), "row action does not prepend headers");
            }
            using (var fixture = new GridFixture(false, cell => "expanded:" + Convert.ToString(cell.Value)))
            {
                RightClick(fixture.Grid, 1, 1); Check(Open(fixture.Grid), "custom provider cell menu opens");
                Item(fixture.Grid, "copyCell").PerformClick();
                Equal("expanded:Target-B", fixture.Capture.Writes.Last(), "custom cell provider supplies full text");
                CloseMenu(fixture.Grid); Check(Open(fixture.Grid), "custom provider row menu opens");
                Item(fixture.Grid, "copyRow").PerformClick();
                Equal("expanded:Target-A\texpanded:Target-B\texpanded:Target-C", fixture.Capture.Writes.Last(), "row action uses custom provider for each visible column");
            }
        }

        private static void GridKeyboardAndInvalidTargets()
        {
            using (var fixture = new GridFixture())
            {
                DataGridView grid = fixture.Grid;
                grid.CurrentCell = grid.Rows[1].Cells[2]; grid.Focus(); Drain();
                Check(grid.ContainsFocus, "grid has focus for keyboard copy");
                Check(!fixture.Grid.Preprocess(Keys.Control | Keys.C), "DataGridView command preprocessing does not swallow Ctrl+C before KeyDown");
                KeyEventArgs copy = Key(grid, Keys.Control | Keys.C);
                Check(copy.Handled && copy.SuppressKeyPress, "Ctrl+C handled without native clipboard fallback");
                Equal("Target-C", fixture.Capture.Writes.Last(), "Ctrl+C copies current focused cell");
                Check(!fixture.Grid.Preprocess(Keys.Control | Keys.Shift | Keys.C), "command preprocessing does not swallow Ctrl+Shift+C before KeyDown");
                KeyEventArgs row = Key(grid, Keys.Control | Keys.Shift | Keys.C);
                Check(row.Handled && row.SuppressKeyPress, "Ctrl+Shift+C handled without native clipboard fallback");
                Equal("Target-A\tTarget-B\tTarget-C", fixture.Capture.Writes.Last(), "Ctrl+Shift+C copies visible current row");
                int before = fixture.Capture.Writes.Count;
                fixture.Other.Focus(); Drain(); Key(fixture.Other, Keys.Control | Keys.C);
                Equal(before, fixture.Capture.Writes.Count, "separate editable field does not trigger grid copy");

                foreach (Keys keys in new[] { Keys.Apps, Keys.Shift | Keys.F10 })
                {
                    grid.Focus(); grid.CurrentCell = grid.Rows[0].Cells[1]; Drain();
                    KeyEventArgs opened = Key(grid, keys);
                    Check(opened.Handled, "keyboard context menu command is handled");
                    Check(grid.ContextMenuStrip.Visible, "keyboard context menu opens for current cell");
                    Item(grid, "copyCell").PerformClick();
                    Equal("Old-B", fixture.Capture.Writes.Last(), "keyboard context menu snapshots current cell");
                    CloseMenu(grid);
                }

                RightClick(grid, 0, -1);
                Check(!Open(grid), "column-header right click cancels data menu");
                Equal(0, fixture.Capture.Errors.Count, "header click is not a clipboard failure");
                Raise(grid, typeof(Control), "OnMouseDown", new MouseEventArgs(MouseButtons.Right, 1, grid.Width - 6, grid.Height - 6, 0));
                Check(!Open(grid), "blank-area right click cancels data menu despite stale CurrentCell");
                grid.Rows.Clear(); grid.CurrentCell = null; grid.Focus(); Drain();
                Check(!Open(grid), "empty grid cannot open copy menu");
                before = fixture.Capture.Writes.Count; Key(grid, Keys.Control | Keys.C); Key(grid, Keys.Control | Keys.Shift | Keys.C);
                Equal(before, fixture.Capture.Writes.Count, "empty grid shortcuts do not reuse old text");
            }
        }

        private static void DoubleClicksAndRemovedRows()
        {
            using (var fixture = new GridFixture())
            {
                DataGridView grid = fixture.Grid;
                foreach (MouseButtons button in new[] { MouseButtons.Right, MouseButtons.Middle })
                {
                    Raise(grid, typeof(DataGridView), "OnCellMouseDoubleClick", new DataGridViewCellMouseEventArgs(2, 1, 3, 3,
                        new MouseEventArgs(button, 2, 3, 3, 0)));
                    Equal(0, fixture.Capture.Views.Count, "non-left double-click never opens text viewer");
                }
                Raise(grid, typeof(DataGridView), "OnCellMouseDoubleClick", new DataGridViewCellMouseEventArgs(2, 1, 3, 3,
                    new MouseEventArgs(MouseButtons.Left, 2, 3, 3, 0)));
                Equal("Target-C", fixture.Capture.Views.Single().Text, "left double-click views event cell even when current cell is elsewhere");
                Raise(grid, typeof(DataGridView), "OnCellMouseDoubleClick", new DataGridViewCellMouseEventArgs(2, -1, 3, 3,
                    new MouseEventArgs(MouseButtons.Left, 2, 3, 3, 0)));
                Equal(1, fixture.Capture.Views.Count, "header double-click does not view stale cell");
                RightClick(grid, 0, 1); Check(Open(grid), "menu opens before row removal");
                grid.Rows.RemoveAt(1); Drain();
                Check(!grid.ContextMenuStrip.Visible, "row removal closes pending copy menu");
                Item(grid, "copyCell").PerformClick();
                Equal(0, fixture.Capture.Writes.Count, "row removal clears stale copy snapshot");
            }
        }

        private static void RepeatedAttachmentAndDisposal()
        {
            var fixture = new GridFixture();
            ContextMenuStrip original = fixture.Grid.ContextMenuStrip;
            int count = original.Items.Count;
            UiCopy.AttachGrid(fixture.Grid, "复制联系人名称", row => (string)row.Tag, null,
                fixture.Capture.Write, fixture.Capture.View, fixture.Capture.Error);
            Check(original == fixture.Grid.ContextMenuStrip, "repeated grid attachment reuses menu");
            Equal(count, original.Items.Count, "repeated attachment adds no duplicate menu items");
            fixture.Grid.CurrentCell = fixture.Grid.Rows[1].Cells[0]; fixture.Grid.Focus(); Drain();
            Key(fixture.Grid, Keys.Control | Keys.C);
            Equal(1, fixture.Capture.Writes.Count, "repeated attachment adds no duplicate key handlers");
            fixture.Dispose();
            Check(original.IsDisposed, "disposing grid releases its helper menu");
        }

        private static void TextControlMenusAndNativeEditing()
        {
            using (var form = new Form())
            using (var nativeMenu = new ContextMenuStrip())
            {
                form.ShowInTaskbar = false; form.Opacity = 0; form.ClientSize = new Size(600, 300);
                var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown };
                var label = new Label { Text = "  合成标签完整文字 😀\r\n第二行  ", Width = 400, Height = 50 };
                var list = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 400 };
                list.Items.AddRange(new object[] { "首个合成账号", "第二个很长的合成账号 " + new String('名', 2000) });
                list.SelectedIndex = 1;
                var editable = new TextBox { Width = 300, Text = "正常编辑字段" };
                editable.ContextMenuStrip = nativeMenu;
                var readOnly = new TextBox { Width = 400, Multiline = true, ReadOnly = true, Text = "首段 合成片段 末段" };
                panel.Controls.Add(label); panel.Controls.Add(list); panel.Controls.Add(editable); panel.Controls.Add(readOnly);
                form.Controls.Add(panel);
                var capture = new CopyCapture();
                UiCopy.AttachTextControls(form, capture.Write, capture.View, capture.Error);
                form.Show(); Drain();
                Check(editable.ContextMenuStrip == nativeMenu, "editable TextBox retains native or existing menu");
                Equal(label.Font, label.ContextMenuStrip.Font, "label menu follows control font");
                Equal(list.Font, list.ContextMenuStrip.Font, "DropDownList menu follows control font");
                Check(Open(label), "label full-text menu opens");
                label.Text = "刷新后的标签";
                Item(label, "copyText").PerformClick();
                Equal("  合成标签完整文字 😀\r\n第二行  ", capture.Writes.Single(), "label snapshot preserves all whitespace and Unicode");
                CloseMenu(label);
                Check(Open(list), "DropDownList context menu opens");
                string selected = list.Text; list.SelectedIndex = 0;
                Item(list, "copyText").PerformClick();
                Equal(selected, capture.Writes.Last(), "DropDownList copies opening selected display value");
                CloseMenu(list); Check(Open(label), "label select-text menu opens");
                Item(label, "selectText").PerformClick();
                Equal("刷新后的标签", capture.Views.Single().Text, "label viewer gets full current label snapshot");
                CloseMenu(label);
                foreach (MouseButtons button in new[] { MouseButtons.Right, MouseButtons.Middle })
                {
                    Raise(label, typeof(Control), "OnMouseDoubleClick", new MouseEventArgs(button, 2, 3, 3, 0));
                    Equal(1, capture.Views.Count, "label non-left double-click does not open viewer");
                }
                Raise(label, typeof(Control), "OnMouseDoubleClick", new MouseEventArgs(MouseButtons.Left, 2, 3, 3, 0));
                Equal(2, capture.Views.Count, "label left double-click opens viewer once");
                Equal(label.Text, capture.Views.Last().Text, "label double-click uses current full text");
                ContextMenuStrip previous = label.ContextMenuStrip;
                UiCopy.AttachTextControls(form, capture.Write, capture.View, capture.Error);
                Check(previous == label.ContextMenuStrip, "repeated recursive attachment reuses label menu");
                Equal(2, label.ContextMenuStrip.Items.Count, "label has one copy and one selection action");

                int before = capture.Writes.Count;
                editable.Focus(); editable.Select(0, 2); Drain(); Key(editable, Keys.Control | Keys.C);
                Equal(before, capture.Writes.Count, "editable text copy has no injected helper handler");
                readOnly.Focus(); readOnly.Select(3, 4); Drain();
                string substring = readOnly.SelectedText;
                KeyEventArgs copied = Key(readOnly, Keys.Control | Keys.C);
                Check(copied.Handled && copied.SuppressKeyPress, "read-only shortcut is routed to injected clipboard sink");
                Equal(substring, capture.Writes.Last(), "read-only Ctrl+C copies selected substring only");
                Key(readOnly, Keys.Control | Keys.A);
                Equal(readOnly.Text, readOnly.SelectedText, "read-only Ctrl+A selects complete text");
                readOnly.Select(0, 0); before = capture.Writes.Count; Key(readOnly, Keys.Control | Keys.C);
                Equal(before, capture.Writes.Count, "no read-only selection produces no copy");

                ContextMenuStrip labelMenu = label.ContextMenuStrip, listMenu = list.ContextMenuStrip;
                form.Close();
                Check(labelMenu.IsDisposed && listMenu.IsDisposed, "text-control menus are disposed with their controls");
            }
        }

        private static void FilterEditorKeepsItsKeyboardBehavior()
        {
            using (var form = new Form())
            using (var grid = new BackupColumnFilterGrid())
            {
                form.ShowInTaskbar = false; form.Opacity = 0; form.ClientSize = new Size(600, 300);
                grid.Dock = DockStyle.Fill; grid.AllowUserToAddRows = false; grid.ReadOnly = true;
                grid.Columns.Add("first", "姓名"); grid.Columns.Add("second", "会话");
                grid.Rows.Add("合成姓名", "合成会话");
                grid.InitializeFilters(new[] { "first", "second" });
                form.Controls.Add(grid);
                var capture = new CopyCapture();
                UiCopy.AttachGrid(grid, null, null, null, capture.Write, capture.View, capture.Error);
                UiCopy.AttachTextControls(form, capture.Write, capture.View, capture.Error);
                int applied = 0;
                grid.ApplyFiltersRequested += delegate { applied++; };
                form.Show(); Drain();
                TextBox editor = Descendants(grid).OfType<TextBox>().First();
                editor.Text = " 合成筛选文字 "; editor.Focus(); Drain();
                Check(grid.ContainsFocus && !grid.Focused && editor.Focused, "real filter editor owns focus inside backup grid");
                Check(editor.ContextMenuStrip == null, "editable filter keeps its native context menu");
                KeyEventArgs gridKey = Key(grid, Keys.Control | Keys.C);
                Equal(0, capture.Writes.Count, "grid handler cannot copy row while child filter editor is focused");
                Check(!gridKey.Handled && !gridKey.SuppressKeyPress, "grid leaves child editor copy key unhandled");
                Key(editor, Keys.Control | Keys.C);
                Equal(0, capture.Writes.Count, "native filter copy is not replaced by helper sink");
                Key(editor, Keys.Enter);
                Equal(1, applied, "filter Enter still applies filters");
                Equal("合成筛选文字", grid.GetColumnFilters()["first"], "filter content and existing trimming are unchanged");
                form.Close();
            }
        }

        private static void CheckedListRightClickDoesNotToggleBackupSelection()
        {
            using (var form = new Form())
            using (var list = new CheckedListBox())
            {
                form.ShowInTaskbar = false; form.Opacity = 0; form.ClientSize = new Size(420, 250);
                list.Dock = DockStyle.Fill; list.CheckOnClick = true;
                list.Items.Add("合成备份账号 A", true); list.Items.Add("合成备份账号 B", false);
                list.SelectedIndex = 0; form.Controls.Add(list);
                var capture = new CopyCapture();
                UiCopy.AttachTextControls(form, capture.Write, capture.View, capture.Error);
                form.Show(); Drain();
                Rectangle bounds = list.GetItemRectangle(1);
                IntPtr point = new IntPtr(((bounds.Top + bounds.Height / 2) << 16) | (bounds.Left + 40));
                // Local native messages target only this synthetic test control.
                // No global mouse/keyboard input or clipboard API is used.
                SendMessage(list.Handle, 0x204, new IntPtr(2), point);
                SendMessage(list.Handle, 0x205, IntPtr.Zero, point);
                Drain();
                Equal(1, list.SelectedIndex, "right-click selects clicked list item for copying");
                Check(list.GetItemChecked(0) && !list.GetItemChecked(1), "right-click never toggles CheckOnClick backup flags");
                Check(Open(list), "checked account item opens text menu");
                Item(list, "copyText").PerformClick();
                Equal("合成备份账号 B", capture.Writes.Single(), "checked list copies clicked account display text");
                Check(list.GetItemChecked(0) && !list.GetItemChecked(1), "copy action also preserves checked account flags");
                CloseMenu(list);
                Raise(list, typeof(Control), "OnMouseDown", new MouseEventArgs(MouseButtons.Right, 1, 40, list.Height - 10, 0));
                Check(!Open(list), "empty checked-list area cannot copy stale selected account");
                form.Close();
            }
        }

        private static void CopyFailureAndBlankText()
        {
            using (var owner = new Control())
            {
                var capture = new CopyCapture();
                Check(!UiCopy.TryCopy(owner, null, capture.Write, capture.Error), "null text is not copied");
                Check(!UiCopy.TryCopy(owner, "", capture.Write, capture.Error), "empty text is not copied");
                Equal(0, capture.Writes.Count, "blank text never invokes clipboard sink");
                Equal(0, capture.Errors.Count, "blank copy is not an error");
                string full = "  合成完整文字 😀\t\r\n末行  ";
                Check(UiCopy.TryCopy(owner, full, capture.Write, capture.Error), "normal copy succeeds");
                Equal(full, capture.Writes.Single(), "normal copy never trims, formats or truncates text");
                bool locked = UiCopy.TryCopy(owner, "test", delegate { throw new ExternalException("synthetic clipboard lock"); }, capture.Error);
                Check(!locked, "clipboard lock returns failure instead of crashing");
                Equal(1, capture.Errors.Count, "clipboard lock shows one controlled error");
                Check(!String.IsNullOrWhiteSpace(capture.Errors[0]), "clipboard lock error has useful feedback");
                bool thread = UiCopy.TryCopy(owner, "test", delegate { throw new ThreadStateException("synthetic apartment mismatch"); }, capture.Error);
                Check(!thread, "clipboard thread exception returns failure instead of crashing");
                Equal(2, capture.Errors.Count, "thread exception shows one additional controlled error");
            }
        }

        private static void SaveDialogScreenshots()
        {
            using (var owner = new Form())
            using (var font = new Font("Microsoft YaHei UI", 9F))
            {
                owner.Font = font; owner.ShowInTaskbar = false; owner.Opacity = 0; owner.Show(); Drain();
                var capture = new CopyCapture();
                string text = "合成联系人：四川省产品服务协作团队 · 张女士 😀\r\n\r\n" +
                    "这是一段可自由选择、复制的完整文字。可以复制其中几个字，也可以复制全部。\r\n" +
                    "等待时间：7天10个小时未回复\r\n最近来信：2026-11-28 10:30:00\r\n\r\n" +
                    "用于检查长行的完整姓名：" + new String('长', 120) + "\r\n\r\n以上均为合成演示数据。";
                using (Form dialog = UiCopy.CreateTextDialog(owner, "完整文字（合成演示）", text, capture.Write, capture.Error))
                using (var timer = new System.Windows.Forms.Timer { Interval = 50 })
                {
                    dialog.Opacity = 0;
                    Exception failure = null;
                    timer.Tick += delegate {
                        timer.Stop();
                        try
                        {
                            TextBox box = Named<TextBox>(dialog, "selectableText");
                            box.Select(6, 17);
                            foreach (string mode in new[] { "default", "minimum" })
                            {
                                if (mode == "minimum") dialog.Size = dialog.MinimumSize;
                                Drain();
                                Check(box.ClientSize.Height > 35 && box.ClientSize.Width > 80, "text area remains useful at " + mode + " width");
                                foreach (Button button in Descendants(dialog).OfType<Button>())
                                    Check(button.Visible && button.Width >= button.PreferredSize.Width && button.Height >= button.PreferredSize.Height,
                                        "copy dialog button remains readable at " + mode + " width: " + button.Name);
                                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-copy-dialog-" + mode + ".png");
                                using (var bitmap = new Bitmap(dialog.Width, dialog.Height))
                                { dialog.DrawToBitmap(bitmap, new Rectangle(Point.Empty, dialog.Size)); bitmap.Save(path, ImageFormat.Png); }
                                using (Graphics graphics = dialog.CreateGraphics())
                                    Console.WriteLine("UiCopy screenshot: " + path + "; display DPI=" + graphics.DpiX + "x" + graphics.DpiY + "; size=" + dialog.Width + "x" + dialog.Height);
                            }
                            dialog.Close();
                        }
                        catch (Exception error) { failure = error; dialog.Close(); }
                    };
                    timer.Start(); dialog.ShowDialog(owner);
                    if (failure != null) throw failure;
                    Equal(0, capture.Writes.Count, "screenshot checks never copy to clipboard");
                }
                owner.Close();
            }
        }

        private static void SelectableDialog()
        {
            using (var owner = new Form())
            {
                owner.ShowInTaskbar = false; owner.Opacity = 0; owner.Show(); Drain();
                var capture = new CopyCapture();
                string text = "首行\r\n选择这里 😀\r\n" + new String('文', 40000) + "\r\n尾行";
                using (Form dialog = UiCopy.CreateTextDialog(owner, "完整文字", text, capture.Write, capture.Error))
                using (var timer = new System.Windows.Forms.Timer { Interval = 40 })
                {
                    dialog.ShowInTaskbar = false; dialog.Opacity = 0;
                    Exception failure = null;
                    timer.Tick += delegate {
                        timer.Stop();
                        try
                        {
                            TextBox box = Named<TextBox>(dialog, "selectableText");
                            Check(box.ReadOnly && box.Multiline, "viewer provides read-only multiline selection");
                            Equal(text, box.Text, "viewer retains text beyond native default input limit");
                            Check(dialog.Text.Contains("完整文字"), "viewer uses supplied caption");
                            box.Select(4, 4); string selected = box.SelectedText;
                            Named<Button>(dialog, "copySelection").PerformClick();
                            Equal(selected, capture.Writes.Single(), "selection button copies only selected substring");
                            Named<Button>(dialog, "copyAll").PerformClick();
                            Equal(text, capture.Writes.Last(), "copy all copies complete long text");
                            int before = capture.Writes.Count;
                            box.Select(0, 0); Named<Button>(dialog, "copySelection").PerformClick();
                            Equal(before, capture.Writes.Count, "empty selection does not overwrite clipboard");
                            box.Focus(); Drain(); Key(box, Keys.Control | Keys.A);
                            Equal(text, box.SelectedText, "viewer Ctrl+A selects long multiline text");
                            Key(box, Keys.Control | Keys.C);
                            Equal(text, capture.Writes.Last(), "viewer Ctrl+C uses selected text through injected sink");
                            Named<Button>(dialog, "close").PerformClick();
                        }
                        catch (Exception error) { failure = error; dialog.Close(); }
                    };
                    timer.Start();
                    DialogResult result = dialog.ShowDialog(owner);
                    if (failure != null) throw failure;
                    Equal(DialogResult.Cancel, result, "close action ends modal selection dialog");
                    Check(!dialog.Visible, "close action closes text viewer");
                    Equal(0, capture.Errors.Count, "normal viewer interactions show no errors");
                }
                owner.Close();
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                GridMouseTargetsAndSnapshots();
                GridRowsAndFormatting();
                GridKeyboardAndInvalidTargets();
                DoubleClicksAndRemovedRows();
                RepeatedAttachmentAndDisposal();
                TextControlMenusAndNativeEditing();
                FilterEditorKeepsItsKeyboardBehavior();
                CheckedListRightClickDoesNotToggleBackupSelection();
                CopyFailureAndBlankText();
                SelectableDialog();
                if (args.Contains("--screenshots")) SaveDialogScreenshots();
                Console.WriteLine("UiCopy tests passed: " + assertions + " assertions; injected clipboard only.");
                return 0;
            }
            catch (Exception error)
            { Console.Error.WriteLine(error); return 1; }
        }
    }
}
