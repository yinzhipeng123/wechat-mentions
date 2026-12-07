using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class HistoryForm : Form
    {
        private const string WebsiteUrl = "https://teambotgo.com/?utm_source=wechat_mentions&utm_medium=desktop_app&utm_campaign=app_footer";
        private static readonly Color Ink = WechatTheme.PrimaryText;
        private static readonly Color Muted = WechatTheme.MutedText;
        private static readonly Color Green = WechatTheme.Primary;
        private readonly Label statusHeadline;
        private readonly Label statusDetail;
        private readonly Label versionValue;
        private readonly Label coverageValue;
        private readonly Label lastSuccessValue;
        private readonly Label stateCaption;
        private readonly RoundedPanel statusCard;
        private readonly TableLayoutPanel rootLayout;
        private readonly TableLayoutPanel cardLayout;
        private readonly FlowLayoutPanel readingActions;
        private readonly Button refreshButton;
        private readonly Button cancelButton;
        private readonly Button readingDetailsToggle;
        private readonly TextBox readDetailsText;
        private readonly ComboBox accounts;
        private readonly ComboBox groups;
        private readonly ComboBox replyFilter;
        private readonly DateTimePicker start;
        private readonly DateTimePicker end;
        private readonly CheckBox everyone;
        private readonly DataGridView grid;
        private readonly TextBox selectedBody;
        private readonly Label replyDetail;
        private readonly Button markReplyButton;
        private readonly Button undoReplyButton;
        private readonly Label resultCaption;
        private readonly Label pageCaption;
        private readonly Button previousButton;
        private readonly Button nextButton;
        private readonly Font titleFont;
        private readonly Font headingFont;
        private readonly Font smallFont;
        private readonly Font bodyFont;

        public event EventHandler RefreshRequested;
        public event EventHandler CancelRequested;
        public event EventHandler AccountSelectionChanged;
        public event EventHandler BackupRequested;
        public event EventHandler CommunicationRequested;
        public event EventHandler UpdateRequested;
        public event EventHandler<ReplyMarkEventArgs> ReplyMarkRequested;
        public int SelectionGeneration { get; set; }
        public bool AllowClose { get; set; }
        public string SelectedAccountId
        {
            get { AccountOption selected = accounts.SelectedItem as AccountOption; return selected == null ? null : selected.Id; }
        }
        private const int PageSize = 100;
        private HistoryResult current;
        private List<HistoryRecord> filtered = new List<HistoryRecord>();
        private int page;
        private bool updatingFilters;
        private bool isReading;
        private bool updatingAccounts;
        private bool accountsConfigured;
        private bool detailsExpanded;
        private bool retainsPreviousResult;
        private bool arrangingStatus;
        private bool layoutReady;
        private int minimumPageWidth;

        private sealed class GroupItem
        {
            internal string Id;
            internal string Name;
            public override string ToString() { return Name; }
        }

        public HistoryForm() : this(OpenWebsite)
        { }

        internal HistoryForm(Action<ProcessStartInfo> openWebsite)
        {
            if (openWebsite == null) throw new ArgumentNullException("openWebsite");
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            titleFont = WechatTheme.TitleFont();
            headingFont = WechatTheme.HeadingFont();
            smallFont = WechatTheme.SmallFont();
            bodyFont = WechatTheme.BodyFont();
            Font = bodyFont;
            Text = "@我的历史消息";
            AccessibleName = "@我的历史消息面板";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1220, 800);
            MinimumSize = new Size(1050, 730);
            BackColor = WechatTheme.Page;
            ForeColor = Ink;
            KeyPreview = true;

            TableLayoutPanel root = rootLayout = new TableLayoutPanel();
            root.Dock = DockStyle.Fill;
            root.Padding = new Padding(24, 16, 24, 12);
            root.ColumnCount = 1;
            root.RowCount = 6;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 148));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 67));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            TableLayoutPanel header = new TableLayoutPanel { Dock = DockStyle.Fill, Margin = Padding.Empty, ColumnCount = 2, RowCount = 1 };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 60));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
            Panel heading = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            Label title = new Label { Text = "@我的历史消息", Font = titleFont, ForeColor = Ink, Margin = Padding.Empty };
            title.Dock = DockStyle.Top;
            title.Height = 33;
            Label subtitle = MakeLabel("个人微信 · 本机处理 · 默认仅显示直接 @我", bodyFont, Muted);
            subtitle.Dock = DockStyle.Fill;
            heading.Controls.Add(subtitle);
            heading.Controls.Add(title);
            Panel accountPanel = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, Padding = new Padding(15, 0, 0, 4) };
            Label accountCaption = MakeLabel("微信账号（分别显示历史）", smallFont, Muted);
            accountCaption.Dock = DockStyle.Top;
            accountCaption.Height = 23;
            accounts = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false, AccessibleName = "选择微信账号" };
            accounts.SelectedIndexChanged += delegate {
                if (updatingAccounts) return;
                ResetAccountView();
                EventHandler handler = AccountSelectionChanged;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            accountPanel.Controls.Add(accounts);
            accountPanel.Controls.Add(accountCaption);
            header.Controls.Add(heading, 0, 0);
            header.Controls.Add(accountPanel, 1, 0);
            root.Controls.Add(header, 0, 0);

            statusCard = new RoundedPanel
            {
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 0, 10),
                Padding = new Padding(16, 12, 16, 10),
                BackColor = WechatTheme.Card
            };
            cardLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Margin = Padding.Empty };
            cardLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            cardLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124));
            cardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 21));
            cardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            cardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 58));
            cardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            cardLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 0));
            stateCaption = MakeLabel("数据状态 · 尚未读取", smallFont, Muted);
            stateCaption.Dock = DockStyle.Fill;
            statusHeadline = MakeLabel("准备读取历史提及", headingFont, Ink);
            statusHeadline.Dock = DockStyle.Fill;
            statusDetail = MakeLabel("点击读取历史，查看当前可验证范围内的提及消息。未读取不等于没有消息。", bodyFont, Muted);
            statusDetail.Dock = DockStyle.Fill;
            statusDetail.AutoEllipsis = false;
            refreshButton = new RoundedButton
            {
                Text = "读取历史",
                Width = 112,
                Height = 38,
                Anchor = AnchorStyles.Top | AnchorStyles.Left,
                Primary = true,
                BackColor = Green,
                ForeColor = Color.White,
                Cursor = Cursors.Hand,
                Margin = new Padding(0, 0, 0, 6),
                AccessibleName = "读取或刷新历史提及"
            };
            refreshButton.FlatAppearance.BorderSize = 0;
            refreshButton.Click += delegate { EventHandler handler = RefreshRequested; if (handler != null) handler(this, EventArgs.Empty); };
            cardLayout.Controls.Add(stateCaption, 0, 0);
            cardLayout.Controls.Add(statusHeadline, 0, 1);
            cardLayout.Controls.Add(statusDetail, 0, 2);
            readingActions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                WrapContents = false, Margin = Padding.Empty, Padding = new Padding(12, 6, 0, 0) };
            cancelButton = MakeButton("取消读取");
            cancelButton.Width = 112;
            cancelButton.Height = 38;
            cancelButton.Margin = new Padding(0, 0, 0, 6);
            cancelButton.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            cancelButton.AccessibleName = "取消读取";
            cancelButton.Visible = false;
            cancelButton.Click += delegate {
                cancelButton.Enabled = false;
                cancelButton.Text = "正在取消…";
                EventHandler handler = CancelRequested;
                if (handler != null) handler(this, EventArgs.Empty);
            };
            readingActions.Controls.Add(refreshButton);
            readingActions.Controls.Add(cancelButton);
            cardLayout.Controls.Add(readingActions, 1, 0);
            cardLayout.SetRowSpan(readingActions, 4);
            readingDetailsToggle = MakeButton("查看读取详情");
            readingDetailsToggle.AccessibleName = "查看读取详情";
            readingDetailsToggle.AccessibleDescription = "展开或收起当前读取说明与结果计数；按 Enter 或空格操作。";
            readingDetailsToggle.Size = new Size(130, 28);
            readingDetailsToggle.Margin = new Padding(0, 3, 0, 0);
            readingDetailsToggle.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            readingDetailsToggle.Click += delegate { SetReadingDetailsExpanded(!detailsExpanded); };
            readDetailsText = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, WordWrap = true, BorderStyle = BorderStyle.FixedSingle,
                BackColor = WechatTheme.Input, ForeColor = Ink, Font = bodyFont, Visible = false,
                Margin = new Padding(0, 6, 0, 0), AccessibleName = "读取详情", ShortcutsEnabled = true,
                Text = "尚未读取历史。仅覆盖当前电脑保存且可读取的历史。" };
            cardLayout.Controls.Add(readingDetailsToggle, 0, 3);
            cardLayout.Controls.Add(readDetailsText, 0, 4);
            cardLayout.SetColumnSpan(readDetailsText, 2);
            statusCard.Controls.Add(cardLayout);
            root.Controls.Add(statusCard, 0, 1);

            TableLayoutPanel facts = new RoundedTableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = new Padding(0, 0, 0, 8), BackColor = WechatTheme.Card, Padding = new Padding(14, 6, 12, 5) };
            facts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 21));
            facts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            facts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 29));
            facts.Controls.Add(MakeFact("微信版本", "检测中", out versionValue), 0, 0);
            facts.Controls.Add(MakeFact("已确认的历史覆盖", "未验证", out coverageValue), 1, 0);
            facts.Controls.Add(MakeFact("最近成功读取", "尚无", out lastSuccessValue), 2, 0);
            root.Controls.Add(facts, 0, 2);

            TableLayoutPanel filters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 2, Margin = new Padding(0, 0, 0, 8) };
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 24));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 19));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 22));
            filters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 13));
            filters.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
            filters.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            filters.Controls.Add(MakeLabel("群聊", smallFont, Muted), 0, 0);
            filters.Controls.Add(MakeLabel("开始日期（勾选启用，本机时区）", smallFont, Muted), 1, 0);
            filters.Controls.Add(MakeLabel("结束日期（含当天）", smallFont, Muted), 2, 0);
            filters.Controls.Add(MakeLabel("回复状态", smallFont, Muted), 3, 0);
            foreach (Label caption in filters.Controls.OfType<Label>()) caption.Dock = DockStyle.Fill;
            groups = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false, Margin = new Padding(0, 0, 12, 0), AccessibleName = "按群聊筛选" };
            groups.Items.Add(new GroupItem { Id = null, Name = "全部已读取群聊" });
            groups.SelectedIndex = 0;
            start = new DateTimePicker { Dock = DockStyle.Top, Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", ShowCheckBox = true, Checked = false, Enabled = false, Margin = new Padding(0, 0, 12, 0), AccessibleName = "开始日期，勾选后启用" };
            end = new DateTimePicker { Dock = DockStyle.Top, Format = DateTimePickerFormat.Custom, CustomFormat = "yyyy-MM-dd", ShowCheckBox = true, Checked = false, Enabled = false, Margin = new Padding(0, 0, 12, 0), AccessibleName = "结束日期，勾选后启用且包括当天" };
            everyone = new CheckBox { Text = "含 @所有人", Enabled = false, AutoSize = true, Margin = new Padding(0, 4, 0, 0), AccessibleName = "包括所有人提及" };
            replyFilter = new ComboBox { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Enabled = false,
                Margin = new Padding(0, 0, 12, 0), AccessibleName = "按回复状态筛选" };
            replyFilter.Items.AddRange(new object[] { "全部回复状态", "未见群内回复", "自动已回复", "手动已回复" });
            replyFilter.SelectedIndex = 0;
            replyFilter.SelectedIndexChanged += delegate { ApplyFilters(); };
            groups.SelectedIndexChanged += delegate { ApplyFilters(); };
            start.ValueChanged += delegate { ApplyFilters(); };
            end.ValueChanged += delegate { ApplyFilters(); };
            everyone.CheckedChanged += delegate { ApplyFilters(); };
            filters.Controls.Add(groups, 0, 1);
            filters.Controls.Add(start, 1, 1);
            filters.Controls.Add(end, 2, 1);
            filters.Controls.Add(replyFilter, 3, 1);
            filters.Controls.Add(everyone, 4, 1);
            root.Controls.Add(filters, 0, 3);

            TableLayoutPanel results = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = new Padding(0, 0, 0, 8), BackColor = WechatTheme.Card };
            results.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
            results.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            results.RowStyles.Add(new RowStyle(SizeType.Absolute, 145));
            TableLayoutPanel paging = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty, Padding = new Padding(8, 2, 5, 2) };
            paging.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            paging.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
            paging.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
            paging.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 78));
            resultCaption = MakeLabel("尚未读取历史，不能据此判断是否有人 @ 过你", bodyFont, Muted);
            resultCaption.Dock = DockStyle.Fill;
            resultCaption.TextAlign = ContentAlignment.MiddleLeft;
            resultCaption.AutoEllipsis = true;
            pageCaption = MakeLabel("", smallFont, Muted);
            pageCaption.Dock = DockStyle.Fill;
            pageCaption.TextAlign = ContentAlignment.MiddleRight;
            previousButton = MakeButton("上一页");
            nextButton = MakeButton("下一页");
            previousButton.Dock = nextButton.Dock = DockStyle.Fill;
            previousButton.Enabled = nextButton.Enabled = false;
            previousButton.Click += delegate { if (page > 0) { page--; RenderPage(); } };
            nextButton.Click += delegate { if ((page + 1) * PageSize < filtered.Count) { page++; RenderPage(); } };
            paging.Controls.Add(resultCaption, 0, 0);
            paging.Controls.Add(pageCaption, 1, 0);
            paging.Controls.Add(previousButton, 2, 0);
            paging.Controls.Add(nextButton, 3, 0);
            results.Controls.Add(paging, 0, 0);
            grid = new DataGridView {
                Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, RowHeadersVisible = false, MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoGenerateColumns = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None, CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal,
                ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None,
                GridColor = WechatTheme.GridLine, EnableHeadersVisualStyles = false,
                Margin = Padding.Empty, AccessibleName = "历史提及消息列表",
                ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText
            };
            WechatTheme.ApplyGrid(grid, smallFont, bodyFont);
            grid.ColumnHeadersHeight = 30;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            grid.DefaultCellStyle = new DataGridViewCellStyle { BackColor = WechatTheme.Card, ForeColor = Ink, SelectionBackColor = WechatTheme.Selection, SelectionForeColor = Ink, Font = bodyFont, Padding = new Padding(5, 2, 5, 2) };
            grid.RowTemplate.Height = 32;
            AddColumn("group", "群聊", 21, 90);
            AddColumn("sender", "发送人", 15, 70);
            AddColumn("time", "时间（本机）", 19, 130);
            AddColumn("type", "提及类型", 13, 95);
            AddColumn("body", "消息摘要", 32, 150);
            AddColumn("reply", "回复状态", 23, 160);
            grid.SelectionChanged += delegate { ShowSelectedBody(); };
            UiCopy.AttachGrid(grid, "复制完整正文", delegate(DataGridViewRow row) {
                HistoryRecord record = row.Tag as HistoryRecord;
                return record == null ? null : record.Body;
            });
            results.Controls.Add(grid, 0, 1);
            Panel detail = new Panel { Dock = DockStyle.Fill, Padding = new Padding(9, 4, 9, 5), Margin = Padding.Empty };
            Label detailLabel = MakeLabel("选中一条消息查看完整正文（可复制）", smallFont, Muted);
            detailLabel.Dock = DockStyle.Top;
            detailLabel.Height = 20;
            replyDetail = MakeLabel("", smallFont, Muted);
            replyDetail.Dock = DockStyle.Top;
            replyDetail.Height = 38;
            replyDetail.AccessibleName = "回复判定依据";
            FlowLayoutPanel replyActions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 34, FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false, Margin = Padding.Empty };
            markReplyButton = MakeButton("手动标记，我已回复");
            markReplyButton.Width = 195;
            markReplyButton.Height = 29;
            markReplyButton.Enabled = false;
            markReplyButton.AccessibleName = "手动标记，我已回复";
            undoReplyButton = MakeButton("撤销手动标记");
            undoReplyButton.Width = 145;
            undoReplyButton.Height = 29;
            undoReplyButton.Enabled = false;
            undoReplyButton.AccessibleName = "撤销手动标记";
            markReplyButton.Click += delegate { RequestReplyMark(true); };
            undoReplyButton.Click += delegate { RequestReplyMark(false); };
            replyActions.Controls.Add(markReplyButton);
            replyActions.Controls.Add(undoReplyButton);
            selectedBody = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = WechatTheme.Input, ForeColor = Ink, Font = bodyFont, AccessibleName = "选中消息的完整正文" };
            detail.Controls.Add(selectedBody);
            detail.Controls.Add(replyDetail);
            detail.Controls.Add(detailLabel);
            detail.Controls.Add(replyActions);
            results.Controls.Add(detail, 0, 2);
            root.Controls.Add(results, 0, 4);

            // Keep the website in the primary footer row so its height is reserved
            // together with the action buttons, including when Windows scales text.
            TableLayoutPanel footerPanel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty,
                Padding = new Padding(0, 8, 0, 0), ColumnCount = 2, RowCount = 1 };
            footerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footerPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            footerPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            FlowLayoutPanel footerActions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = Padding.Empty, TabIndex = 1 };
            Button backupButton = MakeButton("文件与照片备份");
            backupButton.AutoSize = true;
            backupButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            backupButton.Padding = new Padding(12, 5, 12, 5);
            backupButton.Margin = new Padding(6, 3, 0, 3);
            backupButton.AccessibleName = "文件与照片备份";
            backupButton.TabIndex = 0;
            backupButton.Click += delegate { EventHandler handler = BackupRequested; if (handler != null) handler(this, EventArgs.Empty); };
            Button communicationButton = MakeButton("沟通助手");
            communicationButton.AutoSize = true;
            communicationButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            communicationButton.Padding = new Padding(12, 5, 12, 5);
            communicationButton.Margin = new Padding(6, 3, 0, 3);
            communicationButton.AccessibleName = "沟通助手";
            communicationButton.TabIndex = 1;
            communicationButton.Click += delegate { EventHandler handler = CommunicationRequested; if (handler != null) handler(this, EventArgs.Empty); };
            Button updateButton = MakeButton("检查更新");
            updateButton.AutoSize = true;
            updateButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            updateButton.Padding = new Padding(12, 5, 12, 5);
            updateButton.Margin = new Padding(6, 3, 0, 3);
            updateButton.AccessibleName = "检查更新";
            updateButton.TabIndex = 2;
            updateButton.Click += delegate { EventHandler handler = UpdateRequested; if (handler != null) handler(this, EventArgs.Empty); };
            footerActions.Controls.Add(backupButton);
            footerActions.Controls.Add(communicationButton);
            footerActions.Controls.Add(updateButton);
            footerPanel.Controls.Add(footerActions, 1, 0);
            root.Controls.Add(footerPanel, 0, 5);
            UiCopy.AttachTextControls(this);
            // Keep the native link's keyboard and double-click behavior separate
            // from ordinary labels' text-selection helper.
            LinkLabel website = new LinkLabel {
                Text = "AI工作空间 · teambotgo.com",
                AutoSize = true, Font = smallFont, BackColor = Color.Transparent,
                LinkColor = SystemInformation.HighContrast ? SystemColors.HotTrack : Green,
                ActiveLinkColor = SystemInformation.HighContrast ? SystemColors.HotTrack : WechatTheme.PrimaryHover,
                VisitedLinkColor = SystemInformation.HighContrast ? SystemColors.HotTrack : Green,
                LinkBehavior = LinkBehavior.AlwaysUnderline, TabStop = true, TabIndex = 0,
                Margin = new Padding(0, 3, 12, 3), Anchor = AnchorStyles.Left,
                AccessibleName = "访问 AI工作空间官网",
                AccessibleDescription = "在系统默认浏览器打开 https://teambotgo.com；按 Enter 访问。",
                AccessibleRole = AccessibleRole.Link
            };
            website.LinkClicked += delegate {
                try { openWebsite(new ProcessStartInfo { FileName = WebsiteUrl, UseShellExecute = true, Verb = "open" }); }
                catch (Win32Exception) { ShowWebsiteOpenError(); }
                catch (InvalidOperationException) { ShowWebsiteOpenError(); }
                catch (System.Security.SecurityException) { ShowWebsiteOpenError(); }
            };
            footerPanel.Controls.Add(website, 0, 0);
            Load += delegate {
                int minimumContentWidth = MinimumSize.Width - (Width - ClientSize.Width);
                FitWorkingArea();
                FitGridTypography();
                minimumPageWidth = minimumContentWidth;
                layoutReady = true;
                ArrangeStatusCard();
            };
            cardLayout.SizeChanged += delegate { ArrangeStatusCard(); };
            ClientSizeChanged += delegate { ArrangeStatusCard(); };
            ResumeLayout(true);
        }

        private static void OpenWebsite(ProcessStartInfo start)
        { using (Process process = Process.Start(start)) { } }

        private void ShowWebsiteOpenError()
        {
            MessageBox.Show(this, "无法打开系统默认浏览器。请手动访问 https://teambotgo.com。",
                "访问 AI工作空间官网", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void SetReadingDetailsExpanded(bool expanded)
        {
            detailsExpanded = expanded;
            readingDetailsToggle.Text = expanded ? "收起读取详情" : "查看读取详情";
            readDetailsText.Visible = expanded;
            ArrangeStatusCard();
        }

        private void ArrangeStatusCard()
        {
            if (!layoutReady || arrangingStatus || IsDisposed || cardLayout.ClientSize.Width <= 0) return;
            arrangingStatus = true;
            try
            {
                int buttonWidth = Math.Max(refreshButton.Width, cancelButton.Width);
                int buttonHeight = Math.Max(refreshButton.Height, cancelButton.Height);
                foreach (string label in new[] { "读取历史", "刷新历史", "读取中…", "取消读取", "正在取消…" })
                {
                    Size text = TextRenderer.MeasureText(label, refreshButton.Font, Size.Empty,
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
                    buttonWidth = Math.Max(buttonWidth, text.Width + refreshButton.Padding.Horizontal);
                    buttonHeight = Math.Max(buttonHeight, text.Height + refreshButton.Padding.Vertical);
                }
                refreshButton.Size = cancelButton.Size = new Size(buttonWidth, buttonHeight);
                cancelButton.Margin = refreshButton.Margin;
                int actionsWidth = buttonWidth + readingActions.Padding.Horizontal;
                cardLayout.ColumnStyles[1].Width = actionsWidth;
                int textWidth = Math.Max(1, cardLayout.ClientSize.Width - actionsWidth);
                int captionHeight = TextRenderer.MeasureText(stateCaption.Text, stateCaption.Font,
                    new Size(textWidth, Int32.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                int headlineHeight = TextRenderer.MeasureText(statusHeadline.Text, statusHeadline.Font,
                    new Size(textWidth, Int32.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                int detailHeight = TextRenderer.MeasureText(statusDetail.Text, statusDetail.Font,
                    new Size(textWidth, Int32.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
                int lineGap = Math.Max(3, statusDetail.Font.Height / 6);
                readingDetailsToggle.Size = new Size(
                    TextRenderer.MeasureText("查看读取详情", readingDetailsToggle.Font).Width + readingDetailsToggle.Padding.Horizontal,
                    readingDetailsToggle.Font.Height + readingDetailsToggle.Padding.Vertical + lineGap);
                cardLayout.RowStyles[0].Height = captionHeight + lineGap;
                cardLayout.RowStyles[1].Height = headlineHeight + lineGap;
                cardLayout.RowStyles[2].Height = detailHeight + lineGap;
                cardLayout.RowStyles[3].Height = readingDetailsToggle.Height + readingDetailsToggle.Margin.Vertical;
                cardLayout.RowStyles[4].Height = detailsExpanded ? readDetailsText.Font.Height * 6 + readDetailsText.Margin.Vertical + 8 : 0;
                int actionsHeight = readingActions.Padding.Vertical + 2 * (buttonHeight + refreshButton.Margin.Vertical);
                int summaryHeight = (int)cardLayout.RowStyles.Cast<RowStyle>().Take(4).Sum(row => row.Height);
                if (summaryHeight < actionsHeight) cardLayout.RowStyles[2].Height += actionsHeight - summaryHeight;
                rootLayout.RowStyles[1].Height = cardLayout.RowStyles.Cast<RowStyle>().Sum(row => row.Height)
                    + statusCard.Padding.Vertical + statusCard.Margin.Vertical;
                rootLayout.PerformLayout();
                FitMinimumLayout(rootLayout, minimumPageWidth);
            }
            finally { arrangingStatus = false; }
        }

        private void FitWorkingArea()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }

        private void FitGridTypography()
        {
            float scale = CurrentAutoScaleDimensions.Height / 96F;
            grid.ColumnHeadersHeight = Math.Max(grid.ColumnHeadersHeight,
                grid.ColumnHeadersDefaultCellStyle.Font.Height + (int)Math.Ceiling(10 * scale));
            grid.RowTemplate.Height = Math.Max(grid.RowTemplate.Height,
                grid.DefaultCellStyle.Font.Height + (int)Math.Ceiling(8 * scale));
            foreach (DataGridViewRow row in grid.Rows) row.Height = Math.Max(row.Height, grid.RowTemplate.Height);
        }

        private void FitMinimumLayout(TableLayoutPanel root, int minimumContentWidth)
        {
            PerformLayout();
            int gridHeight = grid.ColumnHeadersHeight + 3 * grid.RowTemplate.Height + 2;
            TableLayoutPanel results = (TableLayoutPanel)grid.Parent;
            int[] outerRows = root.GetRowHeights(), resultRows = results.GetRowHeights();
            int contentHeight = root.Padding.Vertical + outerRows.Sum() - outerRows[4]
                + results.Margin.Vertical + results.Padding.Vertical + resultRows.Sum() - resultRows[1]
                + grid.Margin.Vertical + gridHeight;
            int windowHeight = contentHeight + Height - ClientSize.Height;
            Rectangle area = Screen.FromControl(this).WorkingArea;
            // Expanded details can use page scrolling on a short display. Do not
            // permanently raise the minimum window height after collapsing them.
            if (!detailsExpanded)
                MinimumSize = new Size(MinimumSize.Width, Math.Min(area.Height, windowHeight));
            bool needsScroll = ClientSize.Height < contentHeight || ClientSize.Width < minimumContentWidth;
            if (!needsScroll)
            {
                root.MinimumSize = Size.Empty;
                root.Dock = DockStyle.Fill;
                AutoScroll = false;
                return;
            }

            // On a smaller display, preserve readable controls and allow the page
            // to scroll instead of compressing the message list or details away.
            AutoScroll = true;
            root.Dock = DockStyle.Top;
            root.MinimumSize = new Size(Math.Max(0, minimumContentWidth), contentHeight);
            root.Height = Math.Max(ClientSize.Height, contentHeight);
        }

        public void SetAccounts(List<AccountOption> options, string preferredId)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<List<AccountOption>, string>(SetAccounts), options, preferredId); return; }
            string oldId = SelectedAccountId;
            accountsConfigured = true;
            updatingAccounts = true;
            try
            {
                accounts.Items.Clear();
                HashSet<string> known = new HashSet<string>(StringComparer.Ordinal);
                foreach (AccountOption option in options ?? new List<AccountOption>())
                {
                    if (option == null || String.IsNullOrWhiteSpace(option.Id) || !known.Add(option.Id)) continue;
                    accounts.Items.Add(new AccountOption { Id = option.Id, Folder = option.Folder, Label = AccountLabel(option.Id, option.Label) });
                }
                int selectedIndex = FindAccountIndex(preferredId);
                if (selectedIndex < 0) selectedIndex = FindAccountIndex(oldId);
                if (selectedIndex < 0 && accounts.Items.Count > 0) selectedIndex = 0;
                accounts.SelectedIndex = selectedIndex;
                accounts.Enabled = accounts.Items.Count > 0;
                ResizeAccountDropDown();
            }
            finally { updatingAccounts = false; }
            if (!String.Equals(oldId, SelectedAccountId, StringComparison.Ordinal) ||
                (current != null && !String.Equals(current.AccountId, SelectedAccountId, StringComparison.Ordinal))) ResetAccountView();
            else UpdateWindowTitle();
        }

        public void SetSelectedAccountLabel(string id, string name)
        {
            if (IsDisposed || String.IsNullOrWhiteSpace(id)) return;
            if (InvokeRequired) { BeginInvoke(new Action<string, string>(SetSelectedAccountLabel), id, name); return; }
            int index = FindAccountIndex(id);
            if (index < 0) return;
            int selected = accounts.SelectedIndex;
            AccountOption old = (AccountOption)accounts.Items[index];
            updatingAccounts = true;
            try
            {
                accounts.Items[index] = new AccountOption { Id = old.Id, Folder = old.Folder, Label = AccountLabel(id, name) };
                accounts.SelectedIndex = selected;
                ResizeAccountDropDown();
            }
            finally { updatingAccounts = false; }
            UpdateWindowTitle();
        }

        private void ResetAccountView()
        {
            bool hasAccount = !String.IsNullOrEmpty(SelectedAccountId);
            ClearHistory(hasAccount ? "已切换微信账号，等待读取此账号的历史。" : "未找到可选微信账号，历史结果已清空。");
            SetStatus(new SourceStatus {
                State = hasAccount ? "idle" : "unavailable", Headline = hasAccount ? "等待读取所选账号" : "未找到可选微信账号",
                Detail = hasAccount ? "每个账号的历史分别读取和显示，切换账号会清空之前的列表与筛选。" : "请先登录微信并确认本机数据目录。",
                ClientVersion = versionValue.Text, Coverage = "尚未验证", LastSuccess = "尚无"
            });
        }

        private int FindAccountIndex(string id)
        {
            if (String.IsNullOrEmpty(id)) return -1;
            for (int i = 0; i < accounts.Items.Count; i++)
                if (String.Equals(((AccountOption)accounts.Items[i]).Id, id, StringComparison.Ordinal)) return i;
            return -1;
        }

        private static string AccountLabel(string id, string name)
        {
            string label = String.IsNullOrWhiteSpace(name) ? id : name.Trim();
            return label.IndexOf(id, StringComparison.Ordinal) >= 0 ? label : label + "（" + id + "）";
        }

        private void ResizeAccountDropDown()
        {
            int desired = Math.Max(accounts.Width, 320);
            foreach (AccountOption option in accounts.Items)
                desired = Math.Max(desired, TextRenderer.MeasureText(option.Label, accounts.Font).Width + 32);
            accounts.DropDownWidth = Math.Min(780, desired);
        }

        private void UpdateWindowTitle()
        {
            string title = "@我的历史消息";
            AccountOption selected = accounts.SelectedItem as AccountOption;
            if (selected != null) title += " · " + selected.Label;
            if (current != null)
            {
                int confirmedDirect = current.DirectCount > 0 ? current.DirectCount :
                    (current.Records ?? new List<HistoryRecord>()).Count(r => r.MentionType == "direct" || r.MentionType == "direct+all");
                title += " · 已确认 " + confirmedDirect + " 条直接提及";
            }
            Text = title;
        }

        public void SetStatus(SourceStatus status)
        {
            if (status == null || IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action<SourceStatus>(SetStatus), status);
                return;
            }
            isReading = status.IsRefreshing;
            retainsPreviousResult = current != null && (isReading || status.RetainsPreviousResult);
            statusHeadline.Text = String.IsNullOrWhiteSpace(status.Headline) ? "历史读取状态未知" : status.Headline;
            statusDetail.Text = status.Detail ?? "当前无法确认历史消息的数据来源。";
            if (retainsPreviousResult && statusDetail.Text.IndexOf("上次", StringComparison.Ordinal) < 0)
                statusDetail.Text += "\n列表保留上次结果；结果时间与计数未更新。";
            versionValue.Text = String.IsNullOrWhiteSpace(status.ClientVersion) ? "未检测到" : status.ClientVersion;
            coverageValue.Text = retainsPreviousResult ? current.Coverage : !String.IsNullOrWhiteSpace(status.Coverage) ? status.Coverage : (current == null ? "尚未验证" : current.Coverage);
            lastSuccessValue.Text = retainsPreviousResult ? current.LastSuccess : !String.IsNullOrWhiteSpace(status.LastSuccess) ? status.LastSuccess : (current == null ? "尚无" : current.LastSuccess);
            string state = status.State ?? "unavailable";
            stateCaption.Text = "数据状态 · " + (status.IsCancelling ? "正在取消读取" : isReading ? "正在读取"
                : state == "ready" ? "本次读取完成" : state == "partial" ? "部分消息读取失败"
                : state == "auxiliary" ? "读取完成，部分信息获取失败" : state == "limit" ? "已达到本次读取上限"
                : state == "cancelled" ? "本次读取已取消" : state == "idle" ? "尚未读取" : "本次未能读取");
            refreshButton.Text = isReading ? "读取中…" : current == null ? "读取历史" : "刷新历史";
            refreshButton.Enabled = !isReading;
            cancelButton.Visible = isReading;
            cancelButton.Text = status.IsCancelling ? "正在取消…" : "取消读取";
            cancelButton.Enabled = !status.IsCancelling;
            bool warning = !isReading && (state == "partial" || state == "auxiliary" || state == "limit" || state == "unavailable");
            statusCard.BackColor = warning ? WechatTheme.Warning : isReading || state == "ready" ? WechatTheme.CardSoft : WechatTheme.Card;
            stateCaption.ForeColor = warning ? WechatTheme.WarningText : state == "ready" || isReading ? Green : Muted;
            readDetailsText.Text = !String.IsNullOrWhiteSpace(status.ReadDetails) ? status.ReadDetails
                : (current != null && !String.IsNullOrWhiteSpace(current.ReadDetails) ? current.ReadDetails + "\r\n\r\n" : "")
                    + stateCaption.Text + "\r\n" + statusDetail.Text + "\r\n仅覆盖当前电脑保存且可读取的历史。";
            if (retainsPreviousResult && !String.IsNullOrWhiteSpace(current.ReadDetails)
                && readDetailsText.Text.IndexOf(current.ReadDetails, StringComparison.Ordinal) < 0)
                readDetailsText.AppendText("\r\n\r\n列表保留上次结果 · " + current.LastSuccess + "\r\n" + current.ReadDetails);
            if (current == null)
                resultCaption.Text = isReading ? "正在读取，暂无可展示结果" : state == "cancelled" ? "本次读取已取消，暂无可展示结果"
                    : state == "idle" ? "尚未读取历史，不能据此判断是否有人 @ 过你" : "本次未能读取，暂无可展示结果";
            UpdateResultCaption();
            ArrangeStatusCard();
        }

        public void SetHistory(HistoryResult result)
        {
            if (result == null || IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<HistoryResult>(SetHistory), result); return; }
            if (accountsConfigured && (String.IsNullOrEmpty(SelectedAccountId) ||
                !String.Equals(SelectedAccountId, result.AccountId, StringComparison.Ordinal))) return;
            bool accountChanged = current != null && !String.Equals(current.AccountId, result.AccountId, StringComparison.Ordinal);
            GroupItem oldGroup = groups.SelectedItem as GroupItem;
            string oldId = accountChanged || oldGroup == null ? null : oldGroup.Id;
            current = result;
            retainsPreviousResult = false;
            readDetailsText.Text = result.ReadDetails ?? "当前结果未提供详细读取统计。仅覆盖当前电脑保存且可读取的历史。";
            UpdateWindowTitle();
            updatingFilters = true;
            try
            {
                groups.Items.Clear();
                groups.Items.Add(new GroupItem { Id = null, Name = "全部已读取群聊" });
                foreach (IGrouping<string, HistoryRecord> group in (result.Records ?? new List<HistoryRecord>()).GroupBy(r => r.GroupId).OrderBy(g => g.First().GroupName, StringComparer.CurrentCulture))
                {
                    string name = group.Select(r => r.GroupName).FirstOrDefault(n => !String.IsNullOrWhiteSpace(n));
                    groups.Items.Add(new GroupItem { Id = group.Key, Name = String.IsNullOrWhiteSpace(name) ? "群名不可取得" : name });
                }
                groups.SelectedIndex = 0;
                if (oldId != null)
                    for (int i = 1; i < groups.Items.Count; i++)
                        if (String.Equals(((GroupItem)groups.Items[i]).Id, oldId, StringComparison.Ordinal)) { groups.SelectedIndex = i; break; }
                if (accountChanged) { start.Checked = false; end.Checked = false; everyone.Checked = false; replyFilter.SelectedIndex = 0; }
                groups.Enabled = start.Enabled = end.Enabled = everyone.Enabled = replyFilter.Enabled = true;
            }
            finally { updatingFilters = false; }
            coverageValue.Text = String.IsNullOrWhiteSpace(result.Coverage) ? "范围未知，不代表全部历史" : result.Coverage;
            lastSuccessValue.Text = String.IsNullOrWhiteSpace(result.LastSuccess) ? "尚无" : result.LastSuccess;
            ApplyFilters();
        }

        public void ClearHistory(string reason)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { BeginInvoke(new Action<string>(ClearHistory), reason); return; }
            current = null;
            retainsPreviousResult = false;
            readDetailsText.Text = reason ?? "尚未读取历史。";
            SetReadingDetailsExpanded(false);
            UpdateWindowTitle();
            filtered.Clear();
            page = 0;
            grid.Rows.Clear();
            selectedBody.Clear();
            replyDetail.Text = "";
            markReplyButton.Enabled = undoReplyButton.Enabled = false;
            updatingFilters = true;
            groups.Items.Clear();
            groups.Items.Add(new GroupItem { Id = null, Name = "全部已读取群聊" });
            groups.SelectedIndex = 0;
            start.Checked = false;
            end.Checked = false;
            everyone.Checked = false;
            replyFilter.SelectedIndex = 0;
            groups.Enabled = start.Enabled = end.Enabled = everyone.Enabled = replyFilter.Enabled = false;
            updatingFilters = false;
            previousButton.Enabled = nextButton.Enabled = false;
            pageCaption.Text = "";
            resultCaption.Text = String.IsNullOrWhiteSpace(reason) ? "尚未读取历史，不能据此判断是否有人 @ 过你" : reason;
            coverageValue.Text = "尚未验证";
            lastSuccessValue.Text = "尚无";
        }

        private void ApplyFilters()
        {
            RefreshFiltered(true);
        }

        public void RefreshReplyStates()
        {
            RefreshFiltered(false);
        }

        private void RefreshFiltered(bool resetPage)
        {
            if (updatingFilters || current == null) return;
            HistoryRecord selected = grid.CurrentRow == null ? null : grid.CurrentRow.Tag as HistoryRecord;
            string selectedId = selected == null ? null : selected.Id;
            if (start.Checked && end.Checked && start.Value.Date > end.Value.Date)
            {
                filtered.Clear();
                page = 0;
                RenderPage();
                resultCaption.Text = "开始日期不能晚于结束日期，请调整日期筛选。";
                return;
            }
            GroupItem group = groups.SelectedItem as GroupItem;
            filtered = HistoryFilter.Filter(current.Records ?? new List<HistoryRecord>(), group == null ? null : group.Id,
                start.Checked ? (DateTime?)start.Value.Date : null,
                end.Checked ? (DateTime?)end.Value.Date : null, everyone.Checked,
                new[] { "all", "unseen", "automatic", "manual" }[Math.Max(0, replyFilter.SelectedIndex)]);
            page = resetPage ? 0 : Math.Min(page, Math.Max(0, (filtered.Count - 1) / PageSize));
            RenderPage();
            if (!resetPage && selectedId != null)
                foreach (DataGridViewRow row in grid.Rows)
                    if (((HistoryRecord)row.Tag).Id == selectedId)
                    { grid.CurrentCell = row.Cells[0]; row.Selected = true; ShowSelectedBody(); break; }
        }

        private void RenderPage()
        {
            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();
                selectedBody.Clear();
                foreach (HistoryRecord record in filtered.Skip(page * PageSize).Take(PageSize))
                {
                    string body = String.IsNullOrEmpty(record.Body) ? "正文不可取得" : record.Body;
                    string snippet = body.Replace("\r", " ").Replace("\n", " ");
                    if (snippet.Length > 180) snippet = snippet.Substring(0, 180) + "…";
                    int row = grid.Rows.Add(String.IsNullOrWhiteSpace(record.GroupName) ? "群名不可取得" : record.GroupName,
                        String.IsNullOrWhiteSpace(record.SenderName) ? "发送人不可取得" : record.SenderName,
                        DateTimeOffset.FromUnixTimeSeconds(record.Timestamp).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss"), MentionLabel(record.MentionType), snippet, record.ReplyLabel);
                    grid.Rows[row].Tag = record;
                }
                if (grid.Rows.Count > 0) { grid.CurrentCell = grid.Rows[0].Cells[0]; grid.Rows[0].Selected = true; }
            }
            finally { grid.ResumeLayout(); }
            ShowSelectedBody();
            int pages = Math.Max(1, (filtered.Count + PageSize - 1) / PageSize);
            pageCaption.Text = String.Format("第 {0} / {1} 页", page + 1, pages);
            previousButton.Enabled = page > 0;
            nextButton.Enabled = (page + 1) * PageSize < filtered.Count;
            UpdateResultCaption();
        }

        private void UpdateResultCaption()
        {
            if (current == null) return;
            if (start.Checked && end.Checked && start.Value.Date > end.Value.Date)
                resultCaption.Text = "开始日期不能晚于结束日期，请调整日期筛选。";
            else if (filtered.Count == 0)
            {
                bool hasTypeMatches = (current.Records ?? new List<HistoryRecord>()).Any(record =>
                    record.MentionType == "direct" || record.MentionType == "direct+all" || (everyone.Checked && record.MentionType == "all"));
                resultCaption.Text = hasTypeMatches ? "当前筛选下没有匹配记录"
                    : everyone.Checked ? "本次未找到可确认的提及消息" : "本次未找到可确认的直接 @我消息";
            }
            else resultCaption.Text = String.Format("本机已读取结果 · 筛选 {0} 条 · 每页 {1} 条", filtered.Count, PageSize);
            if (retainsPreviousResult) resultCaption.Text = "列表保留上次结果 · " + resultCaption.Text;
        }

        private void ShowSelectedBody()
        {
            if (selectedBody == null) return;
            HistoryRecord record = grid.CurrentRow == null ? null : grid.CurrentRow.Tag as HistoryRecord;
            selectedBody.Text = record == null ? "" : String.IsNullOrEmpty(record.Body) ? "正文不可取得" : record.Body;
            if (replyDetail == null) return;
            markReplyButton.Enabled = record != null && !record.ManuallyReplied && ReplyStateStore.CanPersist(record);
            undoReplyButton.Enabled = record != null && record.ManuallyReplied && ReplyStateStore.CanPersist(record);
            if (record == null) { replyDetail.Text = ""; return; }
            string evidence = record.ReplyTime.HasValue && record.ReplyTime.Value > record.Timestamp
                && record.ReplyEvidence == "subsequent-self-message"
                ? "依据：本人于 " + DateTimeOffset.FromUnixTimeSeconds(record.ReplyTime.Value).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") + " 在本群后续发言。"
                : record.ReplyEvidence == "same-second-uncertain" ? "存在同秒本人发言，先后无法确认；未见群内回复不等于没有回复。"
                : record.ReplyEvidence == "identity-conflict" ? "这条消息的来源身份有冲突，暂不能判断后续回复或保存手动标记。"
                : "当前可读范围未找到可信后续发言；未见群内回复不等于没有回复。";
            replyDetail.Text = (record.ManuallyReplied ? "手动标记，我已回复。" : "") + evidence
                + (current != null && !String.IsNullOrEmpty(current.ReplyCoverage) ? " " + current.ReplyCoverage : "");
        }

        private void RequestReplyMark(bool marked)
        {
            HistoryRecord record = grid.CurrentRow == null ? null : grid.CurrentRow.Tag as HistoryRecord;
            if (current == null || record == null || !ReplyStateStore.CanPersist(record)) return;
            EventHandler<ReplyMarkEventArgs> handler = ReplyMarkRequested;
            if (handler != null) handler(this, new ReplyMarkEventArgs { AccountId = current.AccountId,
                Record = record, Generation = SelectionGeneration, Marked = marked });
        }

        private static string MentionLabel(string type)
        {
            if (type == "direct") return "直接 @我";
            if (type == "all") return "@所有人";
            if (type == "direct+all") return "@我 / @所有人";
            return "提及类型未知";
        }

        private void AddColumn(string name, string heading, float weight, int minimumWidth)
        {
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = heading, FillWeight = weight, MinimumWidth = minimumWidth, SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        private Button MakeButton(string text)
        {
            Button button = new RoundedButton { Text = text, BackColor = WechatTheme.Card, ForeColor = Green, Margin = new Padding(3), AutoSize = false };
            WechatTheme.ApplyButton(button, false);
            return button;
        }

        private static Label MakeLabel(string text, Font font, Color color)
        {
            return new Label { Text = text, Font = font, ForeColor = color, BackColor = Color.Transparent, Margin = Padding.Empty, AutoSize = false };
        }

        private Control MakeFact(string title, string value, out Label valueLabel)
        {
            Panel panel = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
            Label caption = MakeLabel(title, smallFont, Muted);
            caption.Dock = DockStyle.Top;
            caption.Height = 21;
            valueLabel = MakeLabel(value, bodyFont, Ink);
            valueLabel.Dock = DockStyle.Fill;
            valueLabel.AutoEllipsis = true;
            panel.Controls.Add(valueLabel);
            panel.Controls.Add(caption);
            return panel;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                Hide();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
            base.OnKeyDown(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!AllowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                titleFont.Dispose();
                headingFont.Dispose();
                smallFont.Dispose();
                bodyFont.Dispose();
            }
        }
    }
}
