using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class BackupConversation
    {
        public string conversation_id { get; set; }
        public string conversation_name { get; set; }
        public string account_id { get; set; }
        public string id { get { return conversation_id; } set { conversation_id = value; } }
        public string name { get { return conversation_name; } set { conversation_name = value; } }
        public override string ToString() { return String.IsNullOrEmpty(id) ? "全部会话" : BackupText.Name(name, id); }
    }

    internal sealed class BackupForm : Form
    {
        private readonly TextBox rootPath;
        private readonly NumericUpDown interval;
        private readonly CheckedListBox selectedAccounts;
        private readonly Label runningState;
        private readonly TextBox accountStates;
        private readonly ComboBox accountFilter;
        private readonly ComboBox conversationFilter;
        private readonly ComboBox direction;
        private readonly ComboBox kind;
        private readonly ComboBox status;
        private readonly DateTimePicker from;
        private readonly DateTimePicker to;
        private readonly BackupColumnFilterGrid grid;
        private readonly Timer columnFilterDelay = new Timer { Interval = 400 };
        private readonly TextBox detail;
        private readonly Label pages;
        private readonly Button previous;
        private readonly Button next;
        private readonly Button toggle;
        private readonly Button applySettings;
        private readonly Button export;
        private readonly Button verify;
        private readonly Button openDirectory;
        private readonly SplitContainer controlSplit;
        private readonly SplitContainer detailSplit;
        private readonly TableLayoutPanel controlLayout;
        private readonly Font titleFont;
        private readonly Func<Dictionary<string, object>, Task<BackupResponse>> offlineOverride;
        private BackupSettings settings;
        private List<AccountOption> localAccounts = new List<AccountOption>();
        private readonly List<BackupWorker> operations = new List<BackupWorker>();
        private readonly List<Task> operationTasks = new List<Task>();
        private int generation;
        private int catalogGeneration;
        private int configurationGeneration;
        private int page = 1;
        private bool updating;
        private bool catalogLoading;
        private bool closing;
        private bool adjustingSplits;
        public bool AllowClose { get; set; }
        public event Action<BackupSettings> SettingsRequested;
        public event Action<string> CheckRequested;
        public event Action CancelBackupRequested;

        private sealed class Choice
        {
            public string Value;
            public string Label;
            public override string ToString() { return Label; }
        }

        public BackupForm(BackupSettings initial) : this(initial, null) { }
        internal BackupForm(BackupSettings initial, Func<Dictionary<string, object>, Task<BackupResponse>> offline)
        {
            // Build the whole 96-DPI control tree before the first autoscale pass.
            SuspendLayout();
            offlineOverride = offline;
            settings = initial.Copy();
            Text = "文件与照片备份";
            AccessibleName = "文件与照片备份面板";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = WechatTheme.BodyFont();
            titleFont = WechatTheme.TitleFont();
            BackColor = WechatTheme.Page;
            ForeColor = WechatTheme.PrimaryText;
            ClientSize = new Size(1280, 850);
            MinimumSize = new Size(960, 600);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 2 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(layout);
            layout.Controls.Add(new CatTitleLabel { Text = "文件与照片备份", Font = titleFont, AutoSize = true, Margin = new Padding(0, 0, 0, 8) }, 0, 0);

            controlSplit = Split("控制区与清单分隔条，上下拖动调整高度", new Size(1200, 720), 340);
            controlSplit.FixedPanel = FixedPanel.Panel1;
            layout.Controls.Add(controlSplit, 0, 1);
            var controlsViewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, AccessibleName = "备份设置与操作，可滚动查看" };
            controlSplit.Panel1.Controls.Add(controlsViewport);
            controlLayout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 4, Margin = Padding.Empty, Padding = new Padding(0, 0, 6, 6) };
            controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int index = 0; index < 4; index++) controlLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            controlsViewport.Controls.Add(controlLayout);

            var configuration = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            configuration.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var fields = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int index = 0; index < 3; index++) fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var rootLine = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
            rootLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rootLine.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            rootLine.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            rootLine.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            rootLine.Controls.Add(Caption("备份目录"), 0, 0);
            rootPath = new TextBox { Dock = DockStyle.Fill, MinimumSize = new Size(140, 0), Text = settings.Root, AccessibleName = "备份根目录" };
            rootLine.Controls.Add(rootPath, 1, 0);
            Button browse = Button("选择…", "选择备份目录", 74);
            browse.Click += delegate {
                using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "选择独立备份目录", SelectedPath = rootPath.Text })
                    if (dialog.ShowDialog(this) == DialogResult.OK) rootPath.Text = dialog.SelectedPath;
            };
            rootLine.Controls.Add(browse, 2, 0);
            fields.Controls.Add(rootLine, 0, 0);
            var period = Flow();
            period.Controls.Add(Caption("检查间隔"));
            interval = new NumericUpDown { Minimum = 10, Maximum = 86400, Value = settings.IntervalSeconds, Width = 88, AccessibleName = "备份检查间隔秒" };
            period.Controls.Add(interval);
            period.Controls.Add(Caption("秒（每轮结束后计时）"));
            applySettings = Button("保存设置", "保存备份设置", 100);
            ((RoundedButton)applySettings).Primary = true;
            applySettings.Click += delegate { Track(SaveConfiguration(false)); };
            period.Controls.Add(applySettings);
            fields.Controls.Add(period, 0, 1);
            fields.Controls.Add(new Label { Text = "收发都备份，含私聊和群聊；仅在本工具运行且启用时持续处理。", Dock = DockStyle.Fill,
                AutoSize = true, Margin = new Padding(3, 4, 3, 4), ForeColor = WechatTheme.MutedText }, 0, 2);
            configuration.Controls.Add(fields, 0, 0);
            var accountPanel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2,
                Padding = new Padding(8, 0, 0, 0), Margin = Padding.Empty };
            accountPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            accountPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            accountPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            selectedAccounts = new CheckedListBox { Dock = DockStyle.Fill, MinimumSize = new Size(0, 72), Height = 72,
                CheckOnClick = true, AccessibleName = "选择持续备份账号", IntegralHeight = false, HorizontalScrollbar = true };
            accountPanel.Controls.Add(new Label { Text = "持续备份的账号（勾选后保存）", Dock = DockStyle.Fill, AutoSize = true }, 0, 0);
            accountPanel.Controls.Add(selectedAccounts, 0, 1);
            configuration.Controls.Add(accountPanel, 1, 0);
            controlLayout.Controls.Add(configuration, 0, 0);

            var statePanel = new RoundedTableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 6, 0, 6), Padding = new Padding(10, 8, 10, 8), BackColor = WechatTheme.CardSoft };
            statePanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            statePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            statePanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            runningState = new Label { Dock = DockStyle.Fill, AutoSize = true, Text = initial.LoadError ?? "备份尚未启用。选择账号后点击“启用备份”。" };
            accountStates = new TextBox { Dock = DockStyle.Fill, Height = 56, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = WechatTheme.CardSoft, AccessibleName = "各账号备份进度" };
            statePanel.Controls.Add(runningState, 0, 0);
            statePanel.Controls.Add(accountStates, 0, 1);
            controlLayout.Controls.Add(statePanel, 0, 1);

            var filters = Flow();
            accountFilter = Combo("按备份账号筛选", 220);
            conversationFilter = Combo("按备份会话筛选", 210);
            direction = Combo("按收发方向筛选", 100);
            kind = Combo("按附件类别筛选", 90);
            status = Combo("按备份状态筛选", 155);
            Fill(direction, new[] { "", "sent", "received", "unknown" }, new[] { "全部收发", "发送", "接收", "方向未知" });
            Fill(kind, new[] { "", "file", "photo" }, new[] { "文件和照片", "文件", "照片" });
            string[] states = { "", "backed_up", "pending", "missing", "preview_only", "unsupported", "ambiguous", "failed", "target_missing", "target_modified", "cancelled", "discovered", "copying" };
            Fill(status, states, states.Select(value => value.Length == 0 ? "全部状态" : BackupText.Status(value)).ToArray());
            filters.Controls.Add(Caption("清单"));
            foreach (Control control in new Control[] { accountFilter, conversationFilter, direction, kind, status }) filters.Controls.Add(control);
            from = Date("备份消息开始日期");
            to = Date("备份消息结束日期");
            filters.Controls.Add(Caption("日期")); filters.Controls.Add(from); filters.Controls.Add(Caption("至")); filters.Controls.Add(to);
            Button filterButton = Button("应用筛选", "应用备份筛选", 100);
            filterButton.Click += delegate { page = 1; Track(LoadPage()); };
            filters.Controls.Add(filterButton);
            controlLayout.Controls.Add(filters, 0, 2);
            accountFilter.SelectedIndexChanged += delegate { if (!updating) { page = 1; Track(LoadCatalog(false)); } };

            var actions = Flow();
            toggle = Button(settings.Enabled ? "暂停备份" : "启用备份", "暂停或继续备份", 115);
            toggle.Click += delegate { Track(SaveConfiguration(true)); };
            Button check = Button("立即检查 / 重试", "立即检查和重试附件", 150);
            check.Click += delegate { if (CheckRequested != null) CheckRequested(SelectedAccount()); };
            Button refresh = Button("刷新清单", "刷新备份清单", 110);
            refresh.Click += delegate { Track(LoadCatalog(false)); };
            verify = Button("复查备份", "复查当前筛选的备份", 110);
            verify.Click += delegate { Track(Operate("backup_verify")); };
            export = Button("导出 CSV", "导出当前筛选CSV", 110);
            export.Click += delegate { Track(Operate("backup_export")); };
            openDirectory = Button("打开所在目录", "打开选中备份所在目录", 140);
            openDirectory.Click += delegate { Track(Operate("backup_directory")); };
            Button retry = Button("重试选中项", "重试选中的附件", 110);
            retry.Click += delegate { Track(Operate("backup_retry")); };
            Button cancel = Button("取消操作", "取消当前清单与备份操作", 100);
            cancel.Click += delegate { CancelOperations(); if (CancelBackupRequested != null) CancelBackupRequested(); };
            foreach (Control control in new Control[] { toggle, check, refresh, verify, export, openDirectory, retry, cancel }) actions.Controls.Add(control);
            controlLayout.Controls.Add(actions, 0, 3);

            detailSplit = Split("清单与详情分隔条，上下拖动调整高度", new Size(1200, 400), 240);
            detailSplit.FixedPanel = FixedPanel.Panel2;
            controlSplit.Panel2.Controls.Add(detailSplit);
            var results = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
            results.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            results.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            detailSplit.Panel1.Controls.Add(results);

            grid = new BackupColumnFilterGrid { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, AllowUserToResizeColumns = true, MultiSelect = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White, BorderStyle = BorderStyle.None, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
                AccessibleName = "文件与照片收发清单", AutoGenerateColumns = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                ShowCellToolTips = true };
            WechatTheme.ApplyGrid(grid, Font, Font);
            grid.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            grid.RowTemplate.Height = 32;
            string[] columns = { "账号", "会话", "发送人", "接收人或群", "方向", "消息时间", "原始名称", "类别", "副本质量", "备份状态" };
            int[] widths = { 100, 120, 100, 110, 60, 150, 160, 55, 110, 130 };
            for (int index = 0; index < columns.Length; index++)
                grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "column" + index, HeaderText = columns[index], Width = widths[index], FillWeight = widths[index],
                    Resizable = DataGridViewTriState.True, SortMode = DataGridViewColumnSortMode.NotSortable });
            grid.InitializeFilters(new[] { "account", "conversation", "sender", "recipient", "direction", "timestamp", "original_name", "kind", "quality", "status" });
            grid.SelectionChanged += delegate { ShowDetail(); };
            UiCopy.AttachGrid(grid);
            results.Controls.Add(grid, 0, 0);
            var footer = Flow();
            previous = Button("上一页", "备份清单上一页", 85); next = Button("下一页", "备份清单下一页", 85);
            pages = new Label { AutoSize = true, Margin = new Padding(8, 7, 3, 4), Text = "尚未加载清单" };
            previous.Click += delegate { page = Math.Max(1, page - 1); Track(LoadPage()); };
            next.Click += delegate { page++; Track(LoadPage()); };
            footer.Controls.Add(previous); footer.Controls.Add(next); footer.Controls.Add(pages);
            Button clearColumns = Button("清空列筛选", "清空列筛选", 120);
            clearColumns.Click += delegate { grid.ClearColumnFilters(); ApplyColumnFilters(); };
            footer.Controls.Add(clearColumns);
            footer.Controls.Add(new Label { Text = "列标题下输入文字筛选，多列同时满足", AutoSize = true,
                ForeColor = WechatTheme.MutedText, Margin = new Padding(8, 7, 3, 4) });
            results.Controls.Add(footer, 0, 1);
            var details = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty, Padding = new Padding(0, 4, 0, 0) };
            details.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            details.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            details.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            details.Controls.Add(new Label { Text = "选中记录详情（拖动上方分隔条调整高度）", Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(3, 0, 3, 4) }, 0, 0);
            detail = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AccessibleName = "选中备份详情", BackColor = WechatTheme.Input, ForeColor = WechatTheme.PrimaryText };
            details.Controls.Add(detail, 0, 1);
            detailSplit.Panel2.Controls.Add(details);
            grid.FiltersChanged += delegate {
                if (closing) return;
                columnFilterDelay.Stop();
                generation++;
                page = 1;
                ClearRows();
                pages.Text = "等待输入完成后筛选…";
                columnFilterDelay.Start();
            };
            grid.ApplyFiltersRequested += delegate { ApplyColumnFilters(); };
            columnFilterDelay.Tick += delegate { ApplyColumnFilters(); };
            previous.Enabled = next.Enabled = openDirectory.Enabled = false;
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (!AllowClose) { e.Cancel = true; Hide(); } };
            KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape && !grid.IsComposing) { Hide(); e.Handled = true; } };
            controlSplit.SizeChanged += delegate { KeepSplitsInBounds(); };
            detailSplit.SizeChanged += delegate { KeepSplitsInBounds(); };
            Load += delegate { FitWorkingArea(); };
            Shown += delegate { FitInitialLayout(); };
            UiCopy.AttachTextControls(this);
            ResumeLayout(true);
        }

        private static FlowLayoutPanel Flow()
        { return new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty }; }
        private SplitContainer Split(string accessible, Size size, int distance)
        {
            var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = size,
                SplitterWidth = 8, SplitterDistance = distance, Panel1MinSize = 64, Panel2MinSize = 64,
                AccessibleName = accessible, BackColor = WechatTheme.Border, Margin = Padding.Empty };
            split.Panel1.BackColor = split.Panel2.BackColor = BackColor;
            return split;
        }
        private static void SetSplitDistance(SplitContainer split, int desired)
        {
            int available = split.ClientSize.Height - split.SplitterWidth;
            if (available >= split.Panel1MinSize + split.Panel2MinSize)
                split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(desired, available - split.Panel2MinSize));
        }
        private void FitWorkingArea()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }
        private static void ClampSplit(SplitContainer split, int firstMinimum, int secondMinimum)
        {
            int available = split.ClientSize.Height - split.SplitterWidth;
            if (available < 2) return;
            if (available < firstMinimum + secondMinimum)
            {
                firstMinimum = Math.Min(firstMinimum, Math.Max(1, available / 2));
                secondMinimum = Math.Min(secondMinimum, available - firstMinimum);
            }
            split.Panel1MinSize = firstMinimum;
            split.Panel2MinSize = secondMinimum;
            SetSplitDistance(split, split.SplitterDistance);
        }
        private void KeepSplitsInBounds()
        {
            if (adjustingSplits || controlSplit == null || detailSplit == null) return;
            adjustingSplits = true;
            try
            {
                float scale = CurrentAutoScaleDimensions.Height / 96F;
                ClampSplit(controlSplit, (int)Math.Ceiling(96 * scale), (int)Math.Ceiling(240 * scale));
                ClampSplit(detailSplit, (int)Math.Ceiling(110 * scale), (int)Math.Ceiling(64 * scale));
            }
            finally { adjustingSplits = false; }
        }
        private void FitInitialLayout()
        {
            float scale = CurrentAutoScaleDimensions.Height / 96F;
            // Native WinForms controls can apply extra scaling during handle creation.
            // Normalize these logical dimensions once, after the full tree is visible.
            interval.Margin = new Padding((int)Math.Ceiling(3 * scale), (int)Math.Ceiling(2 * scale),
                (int)Math.Ceiling(6 * scale), (int)Math.Ceiling(5 * scale));
            rootPath.MinimumSize = new Size((int)Math.Ceiling(140 * scale), 0);
            selectedAccounts.MinimumSize = new Size(0, (int)Math.Ceiling(72 * scale));
            selectedAccounts.Height = selectedAccounts.MinimumSize.Height;
            accountStates.Height = Math.Max(accountStates.Font.Height * 2 + 8, (int)Math.Ceiling(56 * scale));
            controlLayout.PerformLayout();
            KeepSplitsInBounds();
            SetSplitDistance(controlSplit, controlLayout.Height + (int)Math.Ceiling(8 * scale));
            SetSplitDistance(detailSplit, detailSplit.ClientSize.Height - detailSplit.SplitterWidth - (int)Math.Ceiling(142 * scale));
            foreach (DataGridViewColumn column in grid.Columns)
                column.MinimumWidth = TextRenderer.MeasureText(column.HeaderText, grid.Font).Width + (int)Math.Ceiling(24 * scale);
        }
        private static Label Caption(string text) { return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 6, 0) }; }
        private static Button Button(string text, string accessible, int width)
        { return new RoundedButton { Text = text, AccessibleName = accessible, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(width, 34), Padding = new Padding(10, 4, 10, 4), FlatStyle = FlatStyle.Flat, Margin = new Padding(3, 2, 7, 4) }; }
        private static ComboBox Combo(string name, int width) { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = name, Width = width, Margin = new Padding(3, 2, 6, 5) }; }
        private static DateTimePicker Date(string name) { return new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", ShowCheckBox = true, Checked = false, AccessibleName = name, Width = 145, Margin = new Padding(3, 2, 6, 5) }; }
        private static void Fill(ComboBox combo, string[] values, string[] labels)
        { for (int index = 0; index < values.Length; index++) combo.Items.Add(new Choice { Value = values[index], Label = labels[index] }); combo.SelectedIndex = 0; }
        private static string Value(ComboBox combo) { Choice choice = combo.SelectedItem as Choice; return choice == null ? "" : choice.Value; }
        private string SelectedAccount() { BackupAccount item = accountFilter.SelectedItem as BackupAccount; return item == null ? "" : item.account_id; }
        private BackupRecord SelectedRecord() { return grid.CurrentRow == null ? null : grid.CurrentRow.Tag as BackupRecord; }

        public void SetLocalAccounts(IEnumerable<AccountOption> values)
        {
            localAccounts = values.ToList();
            selectedAccounts.Items.Clear();
            foreach (AccountOption account in localAccounts)
                selectedAccounts.Items.Add(account, settings.AccountIds.Contains(account.Id));
            foreach (string id in settings.AccountIds.Where(id => !localAccounts.Any(account => account.Id == id)))
                selectedAccounts.Items.Add(new AccountOption { Id = id, Label = id + "（当前不可读）" }, true);
        }

        public void SetSettings(BackupSettings value)
        {
            bool changedRoot = !String.Equals(settings.Root, value.Root, StringComparison.OrdinalIgnoreCase);
            settings = value.Copy();
            rootPath.Text = settings.Root;
            interval.Value = settings.IntervalSeconds;
            toggle.Text = settings.Enabled ? "暂停备份" : "启用备份";
            SetLocalAccounts(localAccounts);
            if (changedRoot)
            {
                CancelOperations();
                ClearRows();
                if (Visible) Track(LoadCatalog(true));
            }
        }

        public void ShowSchedule(IEnumerable<BackupAccountStatus> values, bool running, DateTime? nextCheck)
        {
            if (closing) return;
            runningState.Text = running ? "正在检查和备份，可暂停；切换 @我 面板账号不会改变备份账号。" :
                settings.Enabled ? "持续备份已启用" + (nextCheck.HasValue ? " · 下次检查 " + nextCheck.Value.ToLocalTime().ToString("HH:mm:ss") : " · 准备检查历史") : "持续备份已暂停；已有清单和文件仍可查看。";
            accountStates.Text = String.Join(Environment.NewLine, values.Select(value => BackupText.Name(value.Label, value.AccountId) + "：" + value.Detail
                + (value.LastChecked.HasValue ? "  最近检查 " + value.LastChecked.Value.ToString("MM-dd HH:mm:ss") : "")));
        }

        public void OpenFor(string preferredAccount)
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            Track(LoadCatalog(true, preferredAccount));
        }

        private Dictionary<string, object> Filters()
        {
            var result = new Dictionary<string, object>();
            BackupConversation conversation = conversationFilter.SelectedItem as BackupConversation;
            if (conversation != null && !String.IsNullOrEmpty(conversation.id)) result["conversation_id"] = conversation.id;
            if (Value(direction).Length > 0) result["direction"] = Value(direction);
            if (Value(kind).Length > 0) result["kind"] = Value(kind);
            if (Value(status).Length > 0) result["status"] = Value(status);
            if (from.Checked) result["from_time"] = new DateTimeOffset(from.Value.Date).ToUnixTimeSeconds();
            if (to.Checked) result["to_time"] = new DateTimeOffset(to.Value.Date.AddDays(1)).ToUnixTimeSeconds() - 1;
            Dictionary<string, string> columnValues = grid.GetColumnFilters();
            if (columnValues.Count > 0) result["columns"] = columnValues;
            return result;
        }

        private void ApplyColumnFilters()
        {
            columnFilterDelay.Stop();
            if (closing) return;
            if (grid.IsComposing) { columnFilterDelay.Start(); return; }
            page = 1;
            if (catalogLoading) return;
            Track(LoadPage());
        }

        private Dictionary<string, object> Request(string action)
        {
            return new Dictionary<string, object> { { "action", action }, { "backupRoot", settings.Root },
                { "accountId", SelectedAccount() }, { "filters", Filters() }, { "page", page }, { "pageSize", 100 } };
        }

        private void Track(Task task)
        {
            operationTasks.RemoveAll(item => item.IsCompleted);
            operationTasks.Add(task);
        }

        private async Task<BackupResponse> Execute(Dictionary<string, object> request)
        {
            if (offlineOverride != null) return await offlineOverride(request);
            using (BackupWorker worker = new BackupWorker())
            {
                operations.Add(worker);
                try { return await worker.OfflineAsync(request); }
                finally { operations.Remove(worker); }
            }
        }

        private async Task LoadCatalog(bool selectPreferred, string preferredAccount = null)
        {
            columnFilterDelay.Stop();
            int currentCatalog = ++catalogGeneration;
            generation++;
            catalogLoading = true;
            ClearRows();
            pages.Text = "正在读取所选账号清单…";
            try
            {
                string selected = selectPreferred ? preferredAccount : SelectedAccount();
                BackupResponse response = await Execute(new Dictionary<string, object> { { "action", "backup_catalog" }, { "backupRoot", settings.Root }, { "accountId", selected ?? "" } });
                if (closing || currentCatalog != catalogGeneration) return;
                updating = true;
                accountFilter.Items.Clear();
                accountFilter.Items.Add(new BackupAccount { account_id = "", account_name = "全部已备份账号" });
                var choices = (response.accounts ?? new List<BackupAccount>()).ToList();
                foreach (AccountOption account in localAccounts)
                    if (!choices.Any(item => item.account_id == account.Id)) choices.Add(new BackupAccount { account_id = account.Id, account_name = account.Label });
                foreach (BackupAccount account in choices) accountFilter.Items.Add(account);
                accountFilter.SelectedIndex = 0;
                for (int index = 1; index < accountFilter.Items.Count; index++)
                    if (((BackupAccount)accountFilter.Items[index]).account_id == selected) accountFilter.SelectedIndex = index;
                string oldConversation = (conversationFilter.SelectedItem as BackupConversation ?? new BackupConversation()).id;
                conversationFilter.Items.Clear();
                conversationFilter.Items.Add(new BackupConversation());
                foreach (BackupConversation conversation in response.conversations ?? new List<BackupConversation>()) conversationFilter.Items.Add(conversation);
                conversationFilter.SelectedIndex = 0;
                for (int index = 1; index < conversationFilter.Items.Count; index++)
                    if (((BackupConversation)conversationFilter.Items[index]).id == oldConversation) conversationFilter.SelectedIndex = index;
                updating = false;
                catalogLoading = false;
                await LoadPage();
            }
            catch (Exception error) {
                updating = false;
                if (!closing && currentCatalog == catalogGeneration) {
                    catalogLoading = false;
                    ClearRows();
                    ShowError(error);
                }
            }
        }

        private async Task LoadPage()
        {
            columnFilterDelay.Stop();
            if (catalogLoading || closing) return;
            int current = ++generation;
            Dictionary<string, object> request = Request("backup_query");
            ClearRows();
            pages.Text = "正在读取清单…";
            try
            {
                BackupResponse response = await Execute(request);
                if (closing || current != generation) return;
                PresentPage(response.page);
            }
            catch (Exception error) { if (!closing && current == generation) ShowError(error); }
        }

        internal void PresentPage(BackupPage result)
        {
            if (result == null) throw new ReaderException("INVALID_RESULT");
            page = result.page;
            grid.Rows.Clear();
            foreach (BackupRecord record in result.records ?? new List<BackupRecord>())
            {
                int row = grid.Rows.Add(BackupText.Name(record.account_name, record.account_id), BackupText.Name(record.conversation_name, record.conversation_id),
                    BackupText.Name(record.sender_name, record.sender_id), BackupText.Name(record.recipient_name, record.recipient_id),
                    BackupText.Direction(record.direction), BackupText.Time(record.timestamp), String.IsNullOrEmpty(record.original_name) ? "原名未提供" : record.original_name,
                    BackupText.Kind(record.kind), BackupText.Quality(record.quality), BackupText.Status(record.status));
                grid.Rows[row].Tag = record;
            }
            pages.Text = "第 " + result.page + " / " + result.pages + " 页 · " + result.total.ToString("N0") + " 条记录";
            int filteredColumns = grid.GetColumnFilters().Count;
            if (filteredColumns > 0) pages.Text += " · 已筛选 " + filteredColumns + " 列";
            if (result.failures != null && result.failures.Count > 0) pages.Text += " · 有 " + result.failures.Count + " 个账号清单暂不可读";
            previous.Enabled = result.page > 1;
            next.Enabled = result.page < result.pages;
            ShowDetail();
        }

        private void ClearRows()
        {
            grid.Rows.Clear();
            detail.Clear();
            previous.Enabled = next.Enabled = openDirectory.Enabled = false;
            export.Enabled = verify.Enabled = !closing && !catalogLoading;
        }

        private void ShowDetail()
        {
            if (detail == null) return;
            BackupRecord record = SelectedRecord();
            openDirectory.Enabled = record != null;
            string reason = record == null ? "" : BackupText.AttachmentReason(record.error_code);
            detail.Text = record == null ? "清单保留每次收发记录；同账号相同内容按内容去重，可共用一份备份文件。只有已备份的完整副本才可以脱离微信缓存使用。" :
                "状态：" + BackupText.Status(record.status) + " · " + BackupText.Quality(record.quality) + " · 备份时间：" + BackupText.Time(record.backup_time) + Environment.NewLine +
                (String.IsNullOrEmpty(record.relative_path) && !String.IsNullOrEmpty(record.preview_path) ? "预览位置：" + record.preview_path :
                "保存位置：" + (String.IsNullOrEmpty(record.relative_path) ? "尚无完整副本" : record.relative_path)) +
                (record.size.HasValue ? " · " + record.size.Value.ToString("N0") + " 字节" : "") + Environment.NewLine +
                (!String.IsNullOrEmpty(reason) ? reason : String.IsNullOrEmpty(record.sha256) ? "本机缺失不代表已过期。工具会重试后来下载完成的附件；仅缩略图不算完整备份。" : "SHA-256：" + record.sha256) + Environment.NewLine +
                "同账号相同内容可共用保存位置，每次收发仍单独记录；修改或删除共用文件会影响关联记录。";
        }

        private async Task SaveConfiguration(bool changeEnabled)
        {
            if (closing) return;
            int currentConfiguration = ++configurationGeneration;
            BackupSettings proposal = settings.Copy();
            // Pause uses the last saved configuration even if edit controls contain unfinished changes.
            if (changeEnabled && settings.Enabled)
            {
                proposal.Enabled = false;
                if (SettingsRequested != null) SettingsRequested(proposal);
                return;
            }
            proposal.Root = rootPath.Text.Trim();
            proposal.IntervalSeconds = (int)interval.Value;
            proposal.AccountIds = selectedAccounts.CheckedItems.Cast<AccountOption>().Select(account => account.Id).ToList();
            proposal.AccountsConfigured = true;
            if (changeEnabled) proposal.Enabled = true;
            if (!BackupSettings.ValidRoot(proposal.Root)) { runningState.Text = "请填写有效的本机备份目录。"; return; }
            if (proposal.Enabled && proposal.AccountIds.Count == 0) { runningState.Text = "请至少勾选一个要持续备份的账号。"; return; }
            applySettings.Enabled = toggle.Enabled = false;
            try
            {
                string sourceRoot;
                try { sourceRoot = HistoryWorker.Detect(false).Root; } catch (ReaderException) { sourceRoot = @"D:\xwechat_files"; }
                await Execute(new Dictionary<string, object> { { "action", "backup_validate" }, { "backupRoot", proposal.Root }, { "sourceRoot", sourceRoot } });
                if (!closing && currentConfiguration == configurationGeneration && SettingsRequested != null) SettingsRequested(proposal);
            }
            catch (Exception error) { if (!closing && currentConfiguration == configurationGeneration) ShowError(error); }
            finally { if (!closing && currentConfiguration == configurationGeneration) applySettings.Enabled = toggle.Enabled = true; }
        }

        private async Task Operate(string action)
        {
            if (closing || catalogLoading) return;
            columnFilterDelay.Stop();
            int current = generation;
            var request = Request(action);
            if (action == "backup_directory" || action == "backup_retry")
            {
                BackupRecord record = SelectedRecord();
                if (record == null) return;
                request["accountId"] = record.account_id;
                request["eventId"] = record.event_id;
            }
            export.Enabled = verify.Enabled = openDirectory.Enabled = false;
            try
            {
                BackupResponse result = await Execute(request);
                if (closing || current != generation) return;
                if (action == "backup_export") runningState.Text = "已导出 " + result.exportedCount + " 条：" + result.exportPath;
                else if (action == "backup_retry")
                {
                    if (CheckRequested != null) CheckRequested((string)request["accountId"]);
                    runningState.Text = "已安排重试；已被改动的备份会保留，重新取得内容后另存副本。";
                }
                else if (action == "backup_directory")
                {
                    string destination = result.directory;
                    if (String.IsNullOrEmpty(destination) || !Directory.Exists(destination)) throw new ReaderException("UNSAFE_PATH");
                    Process.Start(new ProcessStartInfo(destination) { UseShellExecute = true, Verb = "open" });
                }
                else if (action == "backup_verify" && result.summary != null)
                    runningState.Text = "复查完成：可用 " + result.summary.available + " 项，缺失 " + result.summary.missing + " 项，已改动 " + result.summary.modified + " 项。";
                if (result.failures != null && result.failures.Count > 0) runningState.Text += " · 有 " + result.failures.Count + " 个账号清单暂不可读";
                if (current == generation) await LoadPage();
            }
            catch (Exception error) { if (!closing && current == generation) ShowError(error); }
            finally { if (!closing && current == generation) { export.Enabled = verify.Enabled = true; openDirectory.Enabled = SelectedRecord() != null; } }
        }

        private void ShowError(Exception error)
        {
            ReaderException known = error as ReaderException;
            runningState.Text = BackupText.Error(known == null ? "BACKUP_FAILED" : known.Code);
        }

        public async Task StopAsync()
        {
            columnFilterDelay.Stop();
            closing = true;
            generation++;
            catalogGeneration++;
            catalogLoading = false;
            configurationGeneration++;
            foreach (BackupWorker worker in operations.ToArray()) worker.Cancel();
            await Task.WhenAll(operationTasks.ToArray());
        }

        public void CancelOperations()
        {
            columnFilterDelay.Stop();
            generation++;
            catalogGeneration++;
            catalogLoading = false;
            configurationGeneration++;
            if (operations.Count > 0) pages.Text = "本次清单操作已取消，可刷新重试";
            foreach (BackupWorker worker in operations.ToArray()) worker.Cancel();
            if (!closing)
            {
                export.Enabled = verify.Enabled = true;
                applySettings.Enabled = toggle.Enabled = true;
                openDirectory.Enabled = SelectedRecord() != null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { columnFilterDelay.Dispose(); titleFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
