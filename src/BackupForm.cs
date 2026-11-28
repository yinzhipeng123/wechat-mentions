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
        private readonly DataGridView grid;
        private readonly TextBox detail;
        private readonly Label pages;
        private readonly Button previous;
        private readonly Button next;
        private readonly Button toggle;
        private readonly Button applySettings;
        private readonly Button export;
        private readonly Button verify;
        private readonly Button openDirectory;
        private readonly Font titleFont;
        private readonly Func<Dictionary<string, object>, Task<BackupResponse>> offlineOverride;
        private BackupSettings settings;
        private List<AccountOption> localAccounts = new List<AccountOption>();
        private readonly List<BackupWorker> operations = new List<BackupWorker>();
        private readonly List<Task> operationTasks = new List<Task>();
        private int generation;
        private int configurationGeneration;
        private int page = 1;
        private bool updating;
        private bool closing;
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
            offlineOverride = offline;
            settings = initial.Copy();
            Text = "文件与照片备份";
            AccessibleName = "文件与照片备份面板";
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 10F);
            titleFont = new Font(Font.FontFamily, 18F, FontStyle.Bold);
            BackColor = Color.FromArgb(246, 248, 246);
            ForeColor = Color.FromArgb(27, 43, 39);
            ClientSize = new Size(1280, 850);
            MinimumSize = new Size(1100, 760);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 8 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (float height in new float[] { 44, 116, 84, 76, 42 }) layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
            Controls.Add(layout);
            layout.Controls.Add(new Label { Text = "文件与照片备份", Font = titleFont, AutoSize = true, Margin = new Padding(0, 0, 0, 8) }, 0, 0);

            var configuration = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
            configuration.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
            var fields = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var rootLine = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            rootLine.Controls.Add(Caption("备份目录"));
            rootPath = new TextBox { Width = 430, Text = settings.Root, AccessibleName = "备份根目录" };
            rootLine.Controls.Add(rootPath);
            Button browse = Button("选择…", "选择备份目录", 74);
            browse.Click += delegate {
                using (FolderBrowserDialog dialog = new FolderBrowserDialog { Description = "选择独立备份目录", SelectedPath = rootPath.Text })
                    if (dialog.ShowDialog(this) == DialogResult.OK) rootPath.Text = dialog.SelectedPath;
            };
            rootLine.Controls.Add(browse);
            fields.Controls.Add(rootLine);
            var period = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            period.Controls.Add(Caption("检查间隔"));
            interval = new NumericUpDown { Minimum = 10, Maximum = 86400, Value = settings.IntervalSeconds, Width = 88, AccessibleName = "备份检查间隔秒" };
            period.Controls.Add(interval);
            period.Controls.Add(Caption("秒（每轮结束后计时）"));
            applySettings = Button("保存设置", "保存备份设置", 100);
            applySettings.Click += delegate { Track(SaveConfiguration(false)); };
            period.Controls.Add(applySettings);
            fields.Controls.Add(period);
            fields.Controls.Add(new Label { Text = "收发都备份，含私聊和群聊；仅在本工具运行且启用时持续处理。", AutoSize = true, ForeColor = Color.FromArgb(102, 116, 111) });
            configuration.Controls.Add(fields, 0, 0);
            var accountPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(8, 0, 0, 0) };
            selectedAccounts = new CheckedListBox { Dock = DockStyle.Fill, CheckOnClick = true, AccessibleName = "选择持续备份账号", IntegralHeight = false };
            accountPanel.Controls.Add(selectedAccounts);
            accountPanel.Controls.Add(new Label { Text = "持续备份的账号（勾选后保存）", Dock = DockStyle.Top, Height = 24 });
            configuration.Controls.Add(accountPanel, 1, 0);
            layout.Controls.Add(configuration, 0, 1);

            var statePanel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 6, 0, 6) };
            runningState = new Label { Dock = DockStyle.Top, Height = 26, Text = initial.LoadError ?? "备份尚未启用。选择账号后点击“启用备份”。" };
            accountStates = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, BorderStyle = BorderStyle.None, BackColor = BackColor, AccessibleName = "各账号备份进度" };
            statePanel.Controls.Add(accountStates);
            statePanel.Controls.Add(runningState);
            layout.Controls.Add(statePanel, 0, 2);

            var filters = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true };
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
            layout.Controls.Add(filters, 0, 3);
            accountFilter.SelectedIndexChanged += delegate { if (!updating) { page = 1; Track(LoadCatalog(false)); } };

            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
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
            layout.Controls.Add(actions, 0, 4);

            grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false, MultiSelect = false, RowHeadersVisible = false, SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                BackgroundColor = Color.White, BorderStyle = BorderStyle.None, AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None,
                AccessibleName = "文件与照片收发清单", AutoGenerateColumns = false };
            grid.RowTemplate.Height = 32;
            string[] columns = { "账号", "会话", "发送人", "接收人或群", "方向", "消息时间", "原始名称", "类别", "副本质量", "备份状态" };
            int[] widths = { 100, 120, 100, 110, 60, 150, 160, 55, 110, 130 };
            for (int index = 0; index < columns.Length; index++)
                grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "column" + index, HeaderText = columns[index], Width = widths[index], SortMode = DataGridViewColumnSortMode.NotSortable });
            grid.SelectionChanged += delegate { ShowDetail(); };
            layout.Controls.Add(grid, 0, 5);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            previous = Button("上一页", "备份清单上一页", 85); next = Button("下一页", "备份清单下一页", 85);
            pages = new Label { AutoSize = true, Padding = new Padding(8), Text = "尚未加载清单" };
            previous.Click += delegate { page = Math.Max(1, page - 1); Track(LoadPage()); };
            next.Click += delegate { page++; Track(LoadPage()); };
            footer.Controls.Add(previous); footer.Controls.Add(next); footer.Controls.Add(pages);
            layout.Controls.Add(footer, 0, 6);
            detail = new TextBox { Multiline = true, ReadOnly = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AccessibleName = "选中备份详情" };
            layout.Controls.Add(detail, 0, 7);
            previous.Enabled = next.Enabled = openDirectory.Enabled = false;
            FormClosing += delegate(object sender, FormClosingEventArgs e) { if (!AllowClose) { e.Cancel = true; Hide(); } };
            KeyDown += delegate(object sender, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) { Hide(); e.Handled = true; } };
        }

        private static Label Caption(string text) { return new Label { Text = text, AutoSize = true, Margin = new Padding(3, 7, 6, 0) }; }
        private static Button Button(string text, string accessible, int width)
        { return new Button { Text = text, AccessibleName = accessible, Width = width, Height = 30, FlatStyle = FlatStyle.Flat, Margin = new Padding(3, 0, 7, 4) }; }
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
            return result;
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
            int current = ++generation;
            ClearRows();
            pages.Text = "正在读取所选账号清单…";
            try
            {
                string selected = selectPreferred ? preferredAccount : SelectedAccount();
                BackupResponse response = await Execute(new Dictionary<string, object> { { "action", "backup_catalog" }, { "backupRoot", settings.Root }, { "accountId", selected ?? "" } });
                if (closing || current != generation) return;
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
                await LoadPage();
            }
            catch (Exception error) { updating = false; if (!closing && current == generation) ShowError(error); }
        }

        private async Task LoadPage()
        {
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
            export.Enabled = verify.Enabled = !closing;
        }

        private void ShowDetail()
        {
            if (detail == null) return;
            BackupRecord record = SelectedRecord();
            openDirectory.Enabled = record != null;
            string reason = record == null ? "" : BackupText.AttachmentReason(record.error_code);
            detail.Text = record == null ? "清单记录附件的收发关系；只有已备份的完整副本才可以脱离微信缓存使用。" :
                "状态：" + BackupText.Status(record.status) + " · " + BackupText.Quality(record.quality) + " · 备份时间：" + BackupText.Time(record.backup_time) + Environment.NewLine +
                (String.IsNullOrEmpty(record.relative_path) && !String.IsNullOrEmpty(record.preview_path) ? "预览位置：" + record.preview_path :
                "保存位置：" + (String.IsNullOrEmpty(record.relative_path) ? "尚无完整副本" : record.relative_path)) +
                (record.size.HasValue ? " · " + record.size.Value.ToString("N0") + " 字节" : "") + Environment.NewLine +
                (!String.IsNullOrEmpty(reason) ? reason : String.IsNullOrEmpty(record.sha256) ? "本机缺失不代表已过期。工具会重试后来下载完成的附件；仅缩略图不算完整备份。" : "SHA-256：" + record.sha256);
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
            closing = true;
            generation++;
            configurationGeneration++;
            foreach (BackupWorker worker in operations.ToArray()) worker.Cancel();
            await Task.WhenAll(operationTasks.ToArray());
        }

        public void CancelOperations()
        {
            generation++;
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
            if (disposing) titleFont.Dispose();
            base.Dispose(disposing);
        }
    }
}
