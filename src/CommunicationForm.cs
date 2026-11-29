using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WechatMentions
{
    internal sealed class CommunicationForm : Form
    {
        private const int PageSize = 100;
        private readonly Func<ICommunicationWorker> workerFactory;
        private readonly Func<DateTimeOffset> clock;
        private readonly ComboBox accounts;
        private readonly TextBox search;
        private readonly ComboBox stateFilter;
        private readonly Button refresh;
        private readonly Button cancel;
        private readonly Label status;
        private readonly Label coverage;
        private readonly Label readTime;
        private readonly Label pages;
        private readonly Label detail;
        private readonly Button previous;
        private readonly Button next;
        private readonly DataGridView grid;
        private readonly SplitContainer split;
        private readonly TableLayoutPanel controlLayout;
        private readonly System.Windows.Forms.Timer elapsedTimer;
        private readonly Font titleFont;
        private readonly List<ICommunicationWorker> workers = new List<ICommunicationWorker>();
        private readonly List<Task> operationTasks = new List<Task>();
        private ICommunicationWorker activeWorker;
        private CommunicationResult current;
        private List<CommunicationRecord> filtered = new List<CommunicationRecord>();
        private int page;
        private int generation;
        private bool updating;
        private bool reading;
        private bool closing;
        private bool fitting;
        private bool initialLayout;

        public bool AllowClose { get; set; }
        public bool IsReading { get { return reading; } }
        public event EventHandler ReadRequested;
        public string SelectedAccountId
        { get { AccountOption item = accounts.SelectedItem as AccountOption; return item == null ? null : item.Id; } }

        public CommunicationForm() : this(delegate { return new CommunicationWorker(); }, delegate { return DateTimeOffset.Now; }) { }

        internal CommunicationForm(Func<ICommunicationWorker> factory, Func<DateTimeOffset> timeProvider)
        {
            if (factory == null || timeProvider == null) throw new ArgumentNullException();
            SuspendLayout();
            workerFactory = factory;
            clock = timeProvider;
            Text = "沟通助手";
            AccessibleName = "沟通助手面板";
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = WechatTheme.BodyFont();
            titleFont = WechatTheme.TitleFont();
            BackColor = WechatTheme.Page;
            ForeColor = WechatTheme.PrimaryText;
            ClientSize = new Size(1160, 740);
            MinimumSize = new Size(780, 490);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 2 };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            Controls.Add(root);
            root.Controls.Add(new CatTitleLabel { Text = "沟通助手", AutoSize = true, Font = titleFont, Margin = new Padding(0, 0, 0, 8) }, 0, 0);

            split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Size = new Size(1100, 650),
                FixedPanel = FixedPanel.Panel1, SplitterWidth = 8, SplitterDistance = 210, Panel1MinSize = 64, Panel2MinSize = 80,
                BackColor = WechatTheme.Border, Margin = Padding.Empty, AccessibleName = "统计信息与联系人列表分隔条" };
            split.Panel1.BackColor = split.Panel2.BackColor = BackColor;
            root.Controls.Add(split, 0, 1);
            var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true, AccessibleName = "沟通统计设置，可滚动查看" };
            split.Panel1.Controls.Add(viewport);
            controlLayout = new RoundedTableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 1, RowCount = 6, Padding = new Padding(10, 8, 10, 8), Margin = Padding.Empty };
            controlLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int index = 0; index < 6; index++) controlLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            viewport.Controls.Add(controlLayout);
            var accountLine = Flow();
            accountLine.Controls.Add(Caption("微信账号"));
            accounts = new ComboBox { Width = 450, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "沟通助手微信账号", Margin = new Padding(3, 2, 8, 6) };
            accounts.SelectedIndexChanged += delegate { if (!updating) ChangeAccount(); };
            accountLine.Controls.Add(accounts);
            controlLayout.Controls.Add(accountLine, 0, 0);

            var filters = Flow();
            filters.Controls.Add(Caption("联系人"));
            search = new TextBox { Width = 240, AccessibleName = "搜索沟通联系人", Margin = new Padding(3, 2, 8, 6) };
            search.TextChanged += delegate { if (!updating) ApplyFilters(true); };
            filters.Controls.Add(search);
            stateFilter = new ComboBox { Width = 160, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "沟通统计状态", Margin = new Padding(3, 2, 8, 6) };
            stateFilter.Items.AddRange(new object[] { "待回复 TOP", "需核实" });
            stateFilter.SelectedIndex = 0;
            stateFilter.SelectedIndexChanged += delegate { if (!updating) ApplyFilters(true); };
            filters.Controls.Add(stateFilter);
            refresh = MakeButton("读取统计", "读取或刷新沟通统计", 105);
            ((RoundedButton)refresh).Primary = true;
            refresh.Click += delegate { TrackRead(); };
            cancel = MakeButton("取消读取", "取消沟通统计读取", 100);
            cancel.Enabled = false;
            cancel.Click += delegate { CancelCurrent("本次读取已取消，可再次读取。", true); };
            filters.Controls.Add(refresh);
            filters.Controls.Add(cancel);
            controlLayout.Controls.Add(filters, 0, 1);
            status = TextLabel("尚未读取。点击“读取统计”查看本机私聊中尚未见回复的联系人。", "沟通读取状态");
            coverage = TextLabel(CommunicationText.Coverage(null), "沟通来源覆盖");
            readTime = TextLabel("最近成功统计：尚无（本机时区）", "沟通最近成功统计时间");
            controlLayout.Controls.Add(status, 0, 2);
            controlLayout.Controls.Add(coverage, 0, 3);
            controlLayout.Controls.Add(readTime, 0, 4);
            controlLayout.Controls.Add(TextLabel("仅统计个人私聊；从本轮第一条来信开始计时，追问不重置。时长每分钟更新，消息变化需点击刷新。", "沟通统计规则"), 0, 5);

            var results = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            results.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            results.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            results.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            split.Panel2.Controls.Add(results);
            grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, AllowUserToResizeColumns = true, RowHeadersVisible = false, MultiSelect = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect, AutoGenerateColumns = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, BackgroundColor = Color.White,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize,
                AccessibleName = "私聊待回复联系人列表", Margin = new Padding(3, 4, 3, 3),
                ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableAlwaysIncludeHeaderText };
            WechatTheme.ApplyGrid(grid, Font, Font);
            grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            grid.BorderStyle = BorderStyle.None;
            grid.RowTemplate.Height = 28;
            string[] titles = { "排名", "联系人", "本轮等待开始（本机）", "对方最近来信（本机）", "未回复时长" };
            float[] weights = { 7, 23, 23, 23, 24 };
            int[] minimums = { 52, 140, 185, 185, 175 };
            for (int index = 0; index < titles.Length; index++)
                grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = titles[index], Name = "communication" + index,
                    FillWeight = weights[index], MinimumWidth = minimums[index], SortMode = DataGridViewColumnSortMode.NotSortable });
            grid.SelectionChanged += delegate { UpdateDetail(clock()); };
            results.Controls.Add(grid, 0, 0);
            var paging = Flow();
            previous = MakeButton("上一页", "沟通列表上一页", 85);
            next = MakeButton("下一页", "沟通列表下一页", 85);
            pages = new Label { AutoSize = true, AccessibleName = "沟通列表分页", Margin = new Padding(10, 9, 3, 5) };
            previous.Click += delegate { if (page > 0) { page--; RenderPage(clock(), null); } };
            next.Click += delegate { if ((page + 1) * PageSize < filtered.Count) { page++; RenderPage(clock(), null); } };
            paging.Controls.Add(previous); paging.Controls.Add(next); paging.Controls.Add(pages);
            results.Controls.Add(paging, 0, 1);
            detail = TextLabel(CommunicationText.Reason(null, clock()), "沟通联系人统计依据");
            results.Controls.Add(detail, 0, 2);
            elapsedTimer = new System.Windows.Forms.Timer { Interval = 60000 };
            elapsedTimer.Tick += delegate { RefreshElapsed(); };
            SystemEvents.PowerModeChanged += HandlePowerModeChanged;
            VisibleChanged += delegate {
                if (closing) return;
                if (Visible) { RefreshElapsed(); elapsedTimer.Start(); }
                else { elapsedTimer.Stop(); CancelCurrent("窗口已收起，当前读取已取消；重新打开后可刷新。", true); }
            };
            Activated += delegate { if (!closing) RefreshElapsed(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (!AllowClose) { e.Cancel = true; Hide(); } };
            KeyDown += delegate(object sender, KeyEventArgs e) {
                if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; }
                else if (e.Control && e.KeyCode == Keys.F) { search.Focus(); search.SelectAll(); e.SuppressKeyPress = true; }
                else if (e.KeyCode == Keys.F5) { if (refresh.Enabled) TrackRead(); e.SuppressKeyPress = true; }
            };
            Load += delegate { FitWorkingArea(); };
            Shown += delegate { FitInitialLayout(); };
            split.SizeChanged += delegate { FitSplit(); };
            UiCopy.AttachGrid(grid, "复制联系人名称", delegate(DataGridViewRow row) {
                CommunicationRecord record = row.Tag as CommunicationRecord;
                return record == null ? "" : CommunicationText.Name(record);
            });
            UiCopy.AttachTextControls(this);
            ResumeLayout(true);
            ClearResult();
            SetReading(false);
        }

        private static FlowLayoutPanel Flow()
        { return new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty }; }
        private static Label Caption(string text)
        { return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 6, 0) }; }
        private static Label TextLabel(string text, string accessible)
        { return new Label { Text = text, AutoSize = true, Dock = DockStyle.Fill, AccessibleName = accessible, Margin = new Padding(3, 3, 3, 4) }; }
        private static Button MakeButton(string text, string accessible, int width)
        { return new RoundedButton { Text = text, AccessibleName = accessible, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            MinimumSize = new Size(width, 34), Padding = new Padding(10, 4, 10, 4), Margin = new Padding(3, 2, 7, 4), FlatStyle = FlatStyle.Flat }; }

        public void SetLocalAccounts(IEnumerable<AccountOption> values)
        {
            if (closing || IsDisposed) return;
            AccountOption old = accounts.SelectedItem as AccountOption;
            updating = true;
            try
            {
                accounts.Items.Clear();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (AccountOption value in values ?? Enumerable.Empty<AccountOption>())
                    if (value != null && !String.IsNullOrWhiteSpace(value.Id) && seen.Add(value.Id))
                        accounts.Items.Add(new AccountOption { Id = value.Id, Label = value.Label, Folder = value.Folder });
                int preferred = FindAccount(old == null ? null : old.Id);
                accounts.SelectedIndex = preferred >= 0 ? preferred : accounts.Items.Count > 0 ? 0 : -1;
                accounts.Enabled = accounts.Items.Count > 0;
                int desired = Math.Max(accounts.Width, 320);
                foreach (AccountOption item in accounts.Items) desired = Math.Max(desired, TextRenderer.MeasureText(item.ToString(), accounts.Font).Width + 30);
                accounts.DropDownWidth = Math.Min(900, desired);
            }
            finally { updating = false; }
            AccountOption selected = accounts.SelectedItem as AccountOption;
            if (old == null || selected == null || old.Id != selected.Id || old.Folder != selected.Folder) ChangeAccount();
            else SetReading(reading);
        }

        private int FindAccount(string accountId)
        {
            for (int index = 0; index < accounts.Items.Count; index++)
                if (((AccountOption)accounts.Items[index]).Id == accountId) return index;
            return -1;
        }

        public void OpenFor(string accountId)
        {
            if (closing || IsDisposed) return;
            int desired = FindAccount(accountId);
            if (desired >= 0 && accounts.SelectedIndex != desired) accounts.SelectedIndex = desired;
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            FitWorkingArea();
            RefreshElapsed();
            Activate();
        }

        private void ChangeAccount()
        {
            CancelCurrent(null, false);
            updating = true;
            try { search.Clear(); stateFilter.SelectedIndex = 0; }
            finally { updating = false; }
            ClearResult();
            status.Text = String.IsNullOrEmpty(SelectedAccountId) ? "尚无可选账号。请从托盘重新检测本机账号。" : "尚未读取此账号。点击“读取统计”查看本机私聊中尚未见回复的联系人。";
            SetReading(false);
        }

        private void ClearResult()
        {
            current = null;
            filtered.Clear();
            page = 0;
            grid.Rows.Clear();
            coverage.Text = CommunicationText.Coverage(null);
            readTime.Text = "最近成功统计：尚无（本机时区）";
            detail.Text = CommunicationText.Reason(null, clock());
            pages.Text = "尚未读取";
            previous.Enabled = next.Enabled = false;
        }

        private void SetReading(bool value)
        {
            reading = value;
            refresh.Enabled = !closing && !value && !String.IsNullOrEmpty(SelectedAccountId);
            refresh.Text = value ? "读取中…" : current == null ? "读取统计" : "刷新统计";
            cancel.Enabled = !closing && value;
        }

        private void CancelCurrent(string message, bool preserveResult)
        {
            generation++;
            ICommunicationWorker active = activeWorker;
            activeWorker = null;
            if (active != null) active.Cancel();
            SetReading(false);
            if (message != null && (active != null || current != null))
                status.Text = message + (preserveResult && current != null ? " 下方保留上次统计，时间见“最近成功统计”。" : "");
        }

        private bool IsCurrent(int requestGeneration, string accountId, ICommunicationWorker worker)
        { return !closing && !IsDisposed && Visible && generation == requestGeneration && SelectedAccountId == accountId && activeWorker == worker; }

        private async void TrackRead()
        {
            if (closing || reading || !Visible || String.IsNullOrEmpty(SelectedAccountId)) return;
            Task operation = ReadSelection();
            operationTasks.Add(operation);
            try { await operation; }
            finally { operationTasks.Remove(operation); }
        }

        private async Task ReadSelection()
        {
            AccountOption selected = accounts.SelectedItem as AccountOption;
            if (selected == null) return;
            int requestGeneration = ++generation;
            ICommunicationWorker worker = null;
            SetReading(true);
            status.Text = "正在读取本机私聊并计算等待轮次，可取消。" + (current == null ? "" : " 下方保留上次统计，本次尚未完成。");
            try
            {
                EventHandler requested = ReadRequested;
                if (requested != null) requested(this, EventArgs.Empty);
                worker = workerFactory();
                if (worker == null) throw new ReaderException("READ_FAILED");
                activeWorker = worker;
                workers.Add(worker);
                CommunicationResult result = await worker.ReadAsync(selected, delegate(string message) {
                    if (IsDisposed || !IsHandleCreated) return;
                    try { BeginInvoke(new Action(delegate {
                        if (IsCurrent(requestGeneration, selected.Id, worker))
                            status.Text = message + (current == null ? "" : " 下方仍为上次统计结果。");
                    })); } catch (InvalidOperationException) { }
                });
                if (!IsCurrent(requestGeneration, selected.Id, worker)) return;
                if (result != null && result.accountId != selected.Id) throw new ReaderException("ACCOUNT_CHANGED");
                if (result == null || result.records == null || result.coverage == null)
                    throw new ReaderException("INVALID_RESULT");
                current = result;
                page = 0;
                coverage.Text = CommunicationText.Coverage(result);
                readTime.Text = "最近成功统计：" + CommunicationText.Time(result.readAt) + "（本机时区；时长自动增长不表示消息已刷新）";
                status.Text = "本次统计完成。";
                ApplyFilters(true);
            }
            catch (Exception error)
            {
                if (!IsCurrent(requestGeneration, selected.Id, worker)) return;
                ReaderException known = error as ReaderException;
                if (known != null && InvalidatesIdentity(known.Code)) ClearResult();
                string message = known != null && known.Code == "CANCELLED" ? "本次统计已取消。" :
                    "本次统计失败。" + HistoryWorker.ErrorText(known == null ? "READ_FAILED" : known.Code);
                status.Text = message + (current == null ? " 尚未取得此账号的统计结果。" : " 保留上次结果，时间见“最近成功统计”。");
            }
            finally
            {
                if (worker != null) { workers.Remove(worker); worker.Dispose(); }
                if (generation == requestGeneration && SelectedAccountId == selected.Id && !closing && !IsDisposed)
                {
                    activeWorker = null;
                    SetReading(false);
                }
            }
        }

        private static bool InvalidatesIdentity(string code)
        {
            return code == "ACCOUNT_CHANGED" || code == "ACCOUNT_UNKNOWN" || code == "ACCOUNT_SOURCE_AMBIGUOUS"
                || code == "UNSUPPORTED_VERSION" || code == "WECHAT_NOT_RUNNING" || code == "PROCESS_UNAVAILABLE";
        }

        private void ApplyFilters(bool resetPage)
        {
            if (closing || updating || current == null) return;
            DateTimeOffset now = clock();
            GridViewState saved = resetPage ? null : CaptureGridView();
            filtered = CommunicationText.Filter(current.records, search.Text, stateFilter.SelectedIndex == 1 ? "needs_review" : "pending", now);
            page = resetPage ? 0 : Math.Min(page, Math.Max(0, (filtered.Count - 1) / PageSize));
            if (!resetPage && VisibleRowsMatch())
            {
                // A clock tick changes elapsed text, not the user's cell selection or viewport.
                foreach (DataGridViewRow row in grid.Rows)
                {
                    CommunicationRecord record = (CommunicationRecord)row.Tag;
                    bool pending = CommunicationText.State(record, now) == "pending";
                    string rank = pending ? (page * PageSize + row.Index + 1).ToString() : "—";
                    if (!String.Equals(row.Cells[0].Value as string, rank, StringComparison.Ordinal)) row.Cells[0].Value = rank;
                    string duration = pending ? CommunicationText.Duration(record.pendingSince, now) : "需核实";
                    if (!String.Equals(row.Cells[4].Value as string, duration, StringComparison.Ordinal)) row.Cells[4].Value = duration;
                    row.Cells[4].ToolTipText = CommunicationText.Reason(record, now);
                }
                UpdatePaging(now);
            }
            else RenderPage(now, saved);
        }

        private CommunicationRecord SelectedRecord()
        { return grid.CurrentRow == null ? null : grid.CurrentRow.Tag as CommunicationRecord; }

        private sealed class GridViewState
        {
            public string SelectedConversation;
            public int RowIndex;
            public int ColumnIndex;
            public bool Selected;
            public string FirstConversation;
            public int FirstIndex;
            public int HorizontalOffset;
        }

        private GridViewState CaptureGridView()
        {
            CommunicationRecord selected = SelectedRecord();
            int first = grid.FirstDisplayedScrollingRowIndex;
            CommunicationRecord firstRecord = first >= 0 ? grid.Rows[first].Tag as CommunicationRecord : null;
            return new GridViewState { SelectedConversation = selected == null ? null : selected.conversationId,
                RowIndex = grid.CurrentCell == null ? -1 : grid.CurrentCell.RowIndex,
                ColumnIndex = grid.CurrentCell == null ? 0 : grid.CurrentCell.ColumnIndex,
                Selected = grid.CurrentRow != null && grid.CurrentRow.Selected,
                FirstConversation = firstRecord == null ? null : firstRecord.conversationId,
                FirstIndex = first, HorizontalOffset = grid.HorizontalScrollingOffset };
        }

        private bool VisibleRowsMatch()
        {
            int offset = page * PageSize;
            int count = Math.Min(PageSize, filtered.Count - offset);
            if (grid.Rows.Count != count) return false;
            for (int index = 0; index < count; index++)
                if (!Object.ReferenceEquals(grid.Rows[index].Tag, filtered[offset + index])) return false;
            return true;
        }

        private int FindVisibleConversation(string conversation)
        {
            if (conversation == null) return -1;
            foreach (DataGridViewRow row in grid.Rows)
                if (((CommunicationRecord)row.Tag).conversationId == conversation) return row.Index;
            return -1;
        }

        private void RestoreGridView(GridViewState saved)
        {
            if (saved == null || grid.Rows.Count == 0) return;
            if (saved.RowIndex >= 0)
            {
                int selected = FindVisibleConversation(saved.SelectedConversation);
                if (selected < 0) selected = Math.Min(saved.RowIndex, grid.Rows.Count - 1);
                grid.CurrentCell = grid.Rows[selected].Cells[Math.Min(saved.ColumnIndex, grid.Columns.Count - 1)];
                grid.CurrentRow.Selected = saved.Selected;
            }
            else { grid.CurrentCell = null; grid.ClearSelection(); }
            if (saved.FirstIndex >= 0)
            {
                int first = FindVisibleConversation(saved.FirstConversation);
                grid.FirstDisplayedScrollingRowIndex = first >= 0 ? first : Math.Min(saved.FirstIndex, grid.Rows.Count - 1);
            }
            grid.HorizontalScrollingOffset = saved.HorizontalOffset;
        }

        private void RenderPage(DateTimeOffset now, GridViewState saved)
        {
            grid.SuspendLayout();
            try
            {
                grid.Rows.Clear();
                int offset = page * PageSize;
                for (int index = offset; index < Math.Min(offset + PageSize, filtered.Count); index++)
                {
                    CommunicationRecord record = filtered[index];
                    bool pending = CommunicationText.State(record, now) == "pending";
                    int row = grid.Rows.Add(pending ? (index + 1).ToString() : "—", CommunicationText.Name(record),
                        CommunicationText.Time(record.pendingSince), CommunicationText.Time(record.lastIncomingAt),
                        pending ? CommunicationText.Duration(record.pendingSince, now) : "需核实");
                    grid.Rows[row].Tag = record;
                    grid.Rows[row].Cells[4].ToolTipText = CommunicationText.Reason(record, now);
                }
                RestoreGridView(saved);
            }
            finally { grid.ResumeLayout(); }
            UpdatePaging(now);
        }

        private void UpdatePaging(DateTimeOffset now)
        {
            int count = Math.Max(1, (filtered.Count + PageSize - 1) / PageSize);
            pages.Text = "第 " + (page + 1) + " / " + count + " 页 · " + filtered.Count.ToString("N0") + " 位联系人";
            if (filtered.Count == 0)
                pages.Text += search.Text.Trim().Length > 0 ? " · 没有匹配联系人" :
                    stateFilter.SelectedIndex == 1 ? " · 本次未发现需核实项" : " · 本次可读范围未发现待回复联系人";
            previous.Enabled = page > 0;
            next.Enabled = (page + 1) * PageSize < filtered.Count;
            UpdateDetail(now);
        }

        private void UpdateDetail(DateTimeOffset now)
        { if (detail != null) detail.Text = CommunicationText.Reason(SelectedRecord(), now); }

        internal void RefreshElapsed()
        { if (!closing && Visible && current != null) ApplyFilters(false); }

        private void HandlePowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume || closing || IsDisposed || !IsHandleCreated) return;
            try { BeginInvoke(new Action(RefreshElapsed)); }
            catch (InvalidOperationException) { }
        }

        private void FitWorkingArea()
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(Math.Max(area.Left, Math.Min(Left, area.Right - Width)), Math.Max(area.Top, Math.Min(Top, area.Bottom - Height)));
        }

        private void FitSplit()
        {
            if (fitting || split == null) return;
            fitting = true;
            try
            {
                int available = split.ClientSize.Height - split.SplitterWidth;
                if (available < 2) return;
                float scale = CurrentAutoScaleDimensions.Height / 96F;
                int upper = (int)Math.Ceiling(75 * scale), lower = (int)Math.Ceiling(150 * scale);
                if (available < upper + lower) { upper = Math.Min(upper, available / 2); lower = available - upper; }
                split.Panel1MinSize = upper;
                split.Panel2MinSize = lower;
                split.SplitterDistance = Math.Max(upper, Math.Min(split.SplitterDistance, available - lower));
            }
            finally { fitting = false; }
        }

        private void FitInitialLayout()
        {
            if (initialLayout) return;
            initialLayout = true;
            FitSplit();
            int desired = controlLayout.Height + 8;
            int maximum = split.ClientSize.Height - split.SplitterWidth - split.Panel2MinSize;
            split.SplitterDistance = Math.Max(split.Panel1MinSize, Math.Min(desired, maximum));
            float scale = CurrentAutoScaleDimensions.Height / 96F;
            foreach (DataGridViewColumn column in grid.Columns)
                column.MinimumWidth = Math.Max(column.MinimumWidth, TextRenderer.MeasureText(column.HeaderText, grid.Font).Width + (int)Math.Ceiling(24 * scale));
            grid.RowTemplate.Height = Math.Max(grid.RowTemplate.Height, grid.Font.Height + (int)Math.Ceiling(8 * scale));
        }

        public async Task StopAsync()
        {
            if (!closing)
            {
                closing = true;
                generation++;
                elapsedTimer.Stop();
                activeWorker = null;
                SetReading(false);
                foreach (ICommunicationWorker worker in workers.ToArray()) worker.Cancel();
            }
            await Task.WhenAll(operationTasks.ToArray());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                closing = true;
                generation++;
                elapsedTimer.Stop();
                foreach (ICommunicationWorker worker in workers.ToArray()) worker.Cancel();
                elapsedTimer.Dispose();
                SystemEvents.PowerModeChanged -= HandlePowerModeChanged;
                titleFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
