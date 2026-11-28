using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace WechatMentions
{
    // Keep editors in the header so filtering never becomes a data row or changes selection.
    internal sealed class BackupColumnFilterGrid : DataGridView
    {
        private sealed class FilterTextBox : TextBox
        {
            public bool IsComposing { get; private set; }
            protected override void WndProc(ref Message message)
            {
                if (message.Msg == 0x010D) IsComposing = true; // WM_IME_STARTCOMPOSITION
                if (message.Msg == 0x010E) IsComposing = false; // WM_IME_ENDCOMPOSITION
                base.WndProc(ref message);
            }
        }

        private readonly Panel filterPanel;
        private readonly List<FilterTextBox> editors = new List<FilterTextBox>();
        private readonly ToolTip hints = new ToolTip();
        private string[] filterKeys = new string[0];
        private bool arranging;
        private bool layoutQueued;
        private bool clearing;
        public event EventHandler FiltersChanged;
        public event EventHandler ApplyFiltersRequested;
        public bool IsComposing { get { return editors.Any(editor => editor.IsComposing); } }

        public BackupColumnFilterGrid()
        {
            ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            filterPanel = new Panel { TabStop = false, Visible = false, BackColor = Color.White, AccessibleName = "逐列文字筛选" };
            Controls.Add(filterPanel);
        }

        public void InitializeFilters(string[] keys)
        {
            if (keys.Length != Columns.Count || editors.Count != 0) throw new InvalidOperationException("Invalid filter columns.");
            filterKeys = (string[])keys.Clone();
            for (int index = 0; index < keys.Length; index++)
            {
                var editor = new FilterTextBox { BorderStyle = BorderStyle.FixedSingle, Margin = Padding.Empty,
                    AccessibleName = Columns[index].HeaderText + "列筛选", TabIndex = index,
                    AccessibleDescription = "输入文字筛选此列；多列同时满足，按回车立即应用。" };
                editor.TextChanged += delegate {
                    if (!clearing && FiltersChanged != null) FiltersChanged(this, EventArgs.Empty);
                };
                editor.KeyDown += delegate(object sender, KeyEventArgs e) {
                    if (e.KeyCode == Keys.Enter && !((FilterTextBox)sender).IsComposing)
                    {
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                        if (ApplyFiltersRequested != null) ApplyFiltersRequested(this, EventArgs.Empty);
                    }
                };
                hints.SetToolTip(editor, Columns[index].HeaderText + "包含此文字；留空表示不限。按回车立即筛选。");
                editors.Add(editor);
                filterPanel.Controls.Add(editor);
            }
            QueueFilterLayout();
        }

        public Dictionary<string, string> GetColumnFilters()
        {
            var result = new Dictionary<string, string>();
            for (int index = 0; index < editors.Count; index++)
            {
                string value = editors[index].Text.Trim();
                if (value.Length > 0) result[filterKeys[index]] = value;
            }
            return result;
        }

        public void ClearColumnFilters()
        {
            bool changed = editors.Any(editor => editor.Text.Length > 0);
            clearing = true;
            try { foreach (TextBox editor in editors) editor.Clear(); }
            finally { clearing = false; }
            if (changed && FiltersChanged != null) FiltersChanged(this, EventArgs.Empty);
        }

        private void QueueFilterLayout()
        {
            if (arranging || layoutQueued || !IsHandleCreated || IsDisposed) return;
            layoutQueued = true;
            // Fill-column resizing forbids changing the header height from inside its callbacks.
            BeginInvoke((MethodInvoker)delegate {
                layoutQueued = false;
                if (!IsDisposed && IsHandleCreated) ArrangeFilters();
            });
        }

        private void ArrangeFilters()
        {
            if (arranging || filterPanel == null || editors.Count != Columns.Count || editors.Count == 0 || IsDisposed) return;
            arranging = true;
            try
            {
                int gap = Math.Max(2, (int)Math.Ceiling(DeviceDpi * 3F / 96F));
                int editorHeight = editors[0].PreferredHeight;
                int desiredHeight = TextRenderer.MeasureText("列", Font).Height + editorHeight + gap * 3 + 4;
                if (ColumnHeadersHeight != desiredHeight) ColumnHeadersHeight = desiredHeight;
                ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.TopLeft;
                Padding headerPadding = new Padding(0, gap, 0, editorHeight + gap * 2);
                if (ColumnHeadersDefaultCellStyle.Padding != headerPadding) ColumnHeadersDefaultCellStyle.Padding = headerPadding;
                Rectangle header = GetCellDisplayRectangle(0, -1, false);
                int right = ClientSize.Width;
                foreach (VScrollBar scroll in Controls.OfType<VScrollBar>())
                    if (scroll.Visible) right = Math.Min(right, scroll.Left);
                filterPanel.SetBounds(0, header.Top + ColumnHeadersHeight - editorHeight - gap, Math.Max(0, right), editorHeight);
                filterPanel.Visible = ColumnHeadersVisible;
                for (int index = 0; index < editors.Count; index++)
                {
                    Rectangle column = GetColumnDisplayRectangle(index, false);
                    Rectangle visible = GetColumnDisplayRectangle(index, true);
                    int left = Math.Max(column.Left + gap, visible.Left);
                    int end = Math.Min(column.Right - gap, Math.Min(visible.Right, right));
                    TextBox editor = editors[index];
                    editor.Visible = Columns[index].Visible && end > left;
                    if (editor.Visible) editor.SetBounds(left, 0, end - left, editorHeight);
                }
                filterPanel.BringToFront();
            }
            finally { arranging = false; }
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); layoutQueued = false; QueueFilterLayout(); }
        protected override void OnLayout(LayoutEventArgs e) { base.OnLayout(e); QueueFilterLayout(); }
        protected override void OnScroll(ScrollEventArgs e) { base.OnScroll(e); QueueFilterLayout(); }
        protected override void OnColumnWidthChanged(DataGridViewColumnEventArgs e) { base.OnColumnWidthChanged(e); QueueFilterLayout(); }
        protected override void OnColumnHeadersHeightChanged(EventArgs e) { base.OnColumnHeadersHeightChanged(e); QueueFilterLayout(); }
        protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); QueueFilterLayout(); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) hints.Dispose();
            base.Dispose(disposing);
        }
    }
}
