using System;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace WechatMentions
{
    // Keep copying separate from row actions and data loading. All text stays read-only.
    internal static class UiCopy
    {
        private sealed class CopyMenu : ContextMenuStrip { }

        internal static void AttachGrid(DataGridView grid, string nameAction = null,
            Func<DataGridViewRow, string> nameProvider = null)
        { AttachGrid(grid, nameAction, nameProvider, null, WriteClipboard, ShowText, ReportError); }

        internal static void AttachGrid(DataGridView grid, string nameAction,
            Func<DataGridViewRow, string> nameProvider, Func<DataGridViewCell, string> textProvider,
            Action<string> writer, Action<Control, string, string> viewer, Action<Control, string> reportError)
        {
            if (grid.ContextMenuStrip != null) return;
            var menu = new CopyMenu { Font = grid.Font };
            grid.ContextMenuStrip = menu;
            // The KeyDown handler below deliberately copies one cell, even with FullRowSelect.
            grid.ClipboardCopyMode = DataGridViewClipboardCopyMode.Disable;
            Func<DataGridViewCell, string> value = textProvider ?? CellText;
            string nameText = null, cellText = null, rowText = null, caption = null;
            bool invalidMouseTarget = false;
            ToolStripMenuItem copyName = null;
            if (nameProvider != null && !String.IsNullOrEmpty(nameAction))
            {
                copyName = Item(menu, "copyName", nameAction, delegate { TryCopy(grid, nameText, writer, reportError); });
                menu.Items.Add(new ToolStripSeparator());
            }
            var copyCell = Item(menu, "copyCell", "复制当前单元格", delegate { TryCopy(grid, cellText, writer, reportError); });
            copyCell.ShortcutKeyDisplayString = "Ctrl+C";
            Item(menu, "copyRow", "复制整行", delegate { TryCopy(grid, rowText, writer, reportError); }).ShortcutKeyDisplayString = "Ctrl+Shift+C";
            Item(menu, "selectText", "选择文字…", delegate { if (!String.IsNullOrEmpty(cellText)) viewer(grid, caption, cellText); });
            menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                DataGridViewCell cell = grid.CurrentCell;
                if (invalidMouseTarget || !ValidCell(cell)) { e.Cancel = true; return; }
                // Freeze the requested values while the menu is open, including during timer ticks.
                cellText = value(cell);
                rowText = RowText(cell.OwningRow, value);
                caption = cell.OwningColumn.HeaderText;
                nameText = nameProvider == null ? null : nameProvider(cell.OwningRow);
                if (copyName != null) copyName.Enabled = !String.IsNullOrEmpty(nameText);
                copyCell.Enabled = !String.IsNullOrEmpty(cellText);
                menu.Items["selectText"].Enabled = copyCell.Enabled;
            };
            grid.MouseDown += delegate(object sender, MouseEventArgs e) {
                if (e.Button != MouseButtons.Right) { invalidMouseTarget = false; return; }
                DataGridView.HitTestInfo hit = grid.HitTest(e.X, e.Y);
                invalidMouseTarget = hit.Type != DataGridViewHitTestType.Cell || hit.RowIndex < 0 || hit.ColumnIndex < 0;
                if (invalidMouseTarget) return;
                grid.Focus();
                grid.CurrentCell = grid.Rows[hit.RowIndex].Cells[hit.ColumnIndex];
                grid.ClearSelection();
                if (grid.SelectionMode == DataGridViewSelectionMode.FullRowSelect) grid.CurrentRow.Selected = true;
                else grid.CurrentCell.Selected = true;
            };
            grid.KeyDown += delegate(object sender, KeyEventArgs e) {
                // Backup column filters are child editors; their normal shortcuts must win.
                if (!grid.Focused) return;
                bool contextKey = e.KeyData == Keys.Apps || e.KeyData == (Keys.Shift | Keys.F10);
                bool copyKey = e.Control && !e.Alt && e.KeyCode == Keys.C;
                if (!contextKey && !copyKey) return;
                e.SuppressKeyPress = true;
                e.Handled = true;
                invalidMouseTarget = false;
                if (!ValidCell(grid.CurrentCell)) return;
                if (copyKey)
                    TryCopy(grid, e.Shift ? RowText(grid.CurrentRow, value) : value(grid.CurrentCell), writer, reportError);
                else
                {
                    Rectangle bounds = grid.GetCellDisplayRectangle(grid.CurrentCell.ColumnIndex, grid.CurrentCell.RowIndex, false);
                    menu.Show(grid, new Point(Math.Max(0, bounds.Left), Math.Max(0, Math.Min(bounds.Bottom, grid.ClientSize.Height))));
                }
            };
            grid.CellMouseDoubleClick += delegate(object sender, DataGridViewCellMouseEventArgs e) {
                if (e.Button != MouseButtons.Left || e.RowIndex < 0 || e.ColumnIndex < 0) return;
                DataGridViewCell cell = grid.Rows[e.RowIndex].Cells[e.ColumnIndex];
                string text = value(cell);
                if (!String.IsNullOrEmpty(text)) viewer(grid, cell.OwningColumn.HeaderText, text);
            };
            grid.RowsRemoved += delegate {
                menu.Close();
                nameText = cellText = rowText = caption = null;
            };
            grid.VisibleChanged += delegate { if (!grid.Visible) menu.Close(); };
            grid.Disposed += delegate { menu.Dispose(); };
            grid.AccessibleDescription = "右键复制当前单元格或整行；双击选择文字；Ctrl+C 复制当前单元格，Ctrl+Shift+C 复制整行。";
        }

        private static bool ValidCell(DataGridViewCell cell)
        { return cell != null && cell.RowIndex >= 0 && cell.ColumnIndex >= 0 && cell.Visible && !cell.OwningRow.IsNewRow; }

        internal static string CellText(DataGridViewCell cell)
        { return cell == null ? "" : Convert.ToString(cell.FormattedValue, CultureInfo.CurrentCulture); }

        private static string RowText(DataGridViewRow row, Func<DataGridViewCell, string> value)
        {
            return String.Join("\t", row.Cells.Cast<DataGridViewCell>().Where(cell => cell.OwningColumn.Visible)
                .OrderBy(cell => cell.OwningColumn.DisplayIndex).Select(cell => QuoteField(value(cell))));
        }

        private static string QuoteField(string text)
        {
            text = text ?? "";
            return text.IndexOfAny(new[] { '\t', '\r', '\n', '"' }) < 0 ? text : "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        internal static void AttachTextControls(Control root)
        { AttachTextControls(root, WriteClipboard, ShowText, ReportError); }

        internal static void AttachTextControls(Control root, Action<string> writer,
            Action<Control, string, string> viewer, Action<Control, string> reportError)
        {
            var textBox = root as TextBoxBase;
            var combo = root as ComboBox;
            var label = root as Label;
            var list = root as ListBox;
            if (textBox != null && textBox.ReadOnly && textBox.ContextMenuStrip == null)
                AttachReadOnlyText(textBox, writer, reportError);
            else if (root.ContextMenuStrip == null && (label != null ||
                (combo != null && combo.DropDownStyle == ComboBoxStyle.DropDownList) || list != null))
            {
                var menu = new CopyMenu { Font = root.Font };
                root.ContextMenuStrip = menu;
                string snapshot = null;
                bool validItem = true;
                Func<string> text = delegate { return list == null ? root.Text : list.SelectedIndex < 0 ? "" : list.GetItemText(list.SelectedItem); };
                string caption = String.IsNullOrEmpty(root.AccessibleName) ? "界面文字" : root.AccessibleName;
                Item(menu, "copyText", "复制文字", delegate { TryCopy(root, snapshot, writer, reportError); });
                Item(menu, "selectText", "选择文字…", delegate { if (!String.IsNullOrEmpty(snapshot)) viewer(root, caption, snapshot); });
                menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                    snapshot = text();
                    if (!validItem || String.IsNullOrEmpty(snapshot)) e.Cancel = true;
                };
                if (label != null)
                    label.MouseDoubleClick += delegate(object sender, MouseEventArgs e) {
                        string current = text();
                        if (e.Button == MouseButtons.Left && !String.IsNullOrEmpty(current)) viewer(root, caption, current);
                    };
                if (list != null)
                {
                    list.MouseDown += delegate(object sender, MouseEventArgs e) {
                        if (e.Button != MouseButtons.Right) { validItem = true; return; }
                        int index = list.IndexFromPoint(e.Location);
                        validItem = index >= 0;
                        if (validItem) list.SelectedIndex = index;
                    };
                    list.KeyDown += delegate { validItem = true; };
                }
                root.VisibleChanged += delegate { if (!root.Visible) menu.Close(); };
                root.Disposed += delegate { menu.Dispose(); };
                root.AccessibleDescription = "右键复制文字或打开文字选择窗口。";
            }
            foreach (Control child in root.Controls) AttachTextControls(child, writer, viewer, reportError);
        }

        private static void AttachReadOnlyText(TextBoxBase box, Action<string> writer, Action<Control, string> reportError)
        {
            var menu = new CopyMenu { Font = box.Font };
            box.ContextMenuStrip = menu;
            var selected = Item(menu, "copySelection", "复制所选文字", delegate { TryCopy(box, box.SelectedText, writer, reportError); });
            selected.ShortcutKeyDisplayString = "Ctrl+C";
            Item(menu, "copyAll", "复制全部文字", delegate { TryCopy(box, box.Text, writer, reportError); });
            Item(menu, "selectAll", "全选", delegate { box.Focus(); box.SelectAll(); }).ShortcutKeyDisplayString = "Ctrl+A";
            menu.Opening += delegate { selected.Enabled = box.SelectionLength > 0; menu.Items["copyAll"].Enabled = box.TextLength > 0; };
            box.KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.Control && !e.Alt && e.KeyCode == Keys.A) { box.SelectAll(); e.SuppressKeyPress = true; }
                else if ((e.Control && !e.Alt && e.KeyCode == Keys.C) || e.KeyData == (Keys.Control | Keys.Insert))
                { TryCopy(box, box.SelectedText, writer, reportError); e.SuppressKeyPress = true; }
            };
            box.Disposed += delegate { menu.Dispose(); };
        }

        private static ToolStripMenuItem Item(ContextMenuStrip menu, string name, string caption, Action action)
        {
            var item = new ToolStripMenuItem(caption) { Name = name };
            item.Click += delegate { action(); };
            menu.Items.Add(item);
            return item;
        }

        private static void WriteClipboard(string text)
        {
            var data = new DataObject();
            data.SetData(DataFormats.UnicodeText, true, text);
            Clipboard.SetDataObject(data, true, 3, 40);
        }

        internal static bool TryCopy(Control owner, string text, Action<string> writer, Action<Control, string> reportError)
        {
            if (String.IsNullOrEmpty(text) || owner == null || owner.IsDisposed) return false;
            try { writer(text); return true; }
            catch (ExternalException) { reportError(owner, "剪贴板暂时不可用，请稍后重试复制。"); return false; }
            catch (ThreadStateException) { reportError(owner, "当前无法访问剪贴板，请稍后重试复制。"); return false; }
        }

        private static void ReportError(Control owner, string message)
        { MessageBox.Show(owner, message, "复制文字", MessageBoxButtons.OK, MessageBoxIcon.Information); }

        private static void ShowText(Control owner, string caption, string text)
        { using (Form dialog = CreateTextDialog(owner, caption, text, WriteClipboard, ReportError)) dialog.ShowDialog(owner); }

        internal static Form CreateTextDialog(Control owner, string caption, string text, Action<string> writer,
            Action<Control, string> reportError)
        {
            var dialog = new Form();
            dialog.SuspendLayout();
            dialog.Text = "选择文字 · " + caption;
            dialog.AccessibleName = "只读文字选择窗口";
            dialog.AutoScaleDimensions = new SizeF(96, 96);
            dialog.AutoScaleMode = AutoScaleMode.Dpi;
            dialog.Font = owner.Font;
            WechatTheme.ApplyForm(dialog);
            dialog.ClientSize = new Size(680, 360);
            dialog.MinimumSize = new Size(360, 240);
            dialog.StartPosition = FormStartPosition.CenterParent;
            dialog.ShowInTaskbar = false;
            dialog.MinimizeBox = false;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.Controls.Add(new Label { Text = "拖动选择需要的文字，按 Ctrl+C 复制；Ctrl+A 全选。", AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(3, 0, 3, 8) }, 0, 0);
            var box = new TextBox { Name = "selectableText", AccessibleName = "可选择的完整文字", ReadOnly = true,
                Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Both, Dock = DockStyle.Fill,
                Text = text ?? "", HideSelection = false, BackColor = WechatTheme.Card, ForeColor = WechatTheme.PrimaryText };
            AttachReadOnlyText(box, writer, reportError);
            layout.Controls.Add(box, 0, 1);
            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = true, Margin = new Padding(0, 6, 0, 0) };
            var copySelection = new RoundedButton { Name = "copySelection", Text = "复制所选", AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
            copySelection.Click += delegate { TryCopy(dialog, box.SelectedText, writer, reportError); };
            var copyAll = new RoundedButton { Name = "copyAll", Text = "复制全部", AutoSize = true, Padding = new Padding(8, 4, 8, 4), Primary = true };
            copyAll.Click += delegate { TryCopy(dialog, box.Text, writer, reportError); };
            var close = new RoundedButton { Name = "close", Text = "关闭", AutoSize = true, Padding = new Padding(8, 4, 8, 4), DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(copySelection); buttons.Controls.Add(copyAll); buttons.Controls.Add(close);
            layout.Controls.Add(buttons, 0, 2);
            dialog.Controls.Add(layout);
            dialog.CancelButton = close;
            dialog.Shown += delegate { box.Focus(); box.SelectAll(); };
            dialog.Load += delegate {
                Rectangle area = Screen.FromControl(owner).WorkingArea;
                dialog.MinimumSize = new Size(Math.Min(dialog.MinimumSize.Width, area.Width), Math.Min(dialog.MinimumSize.Height, area.Height));
                dialog.Size = new Size(Math.Min(dialog.Width, area.Width), Math.Min(dialog.Height, area.Height));
            };
            dialog.ResumeLayout(true);
            return dialog;
        }
    }
}
