using System;
using System.Drawing;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class UpdateForm : Form
    {
        private readonly UpdateController controller;
        private readonly TextBox version;
        private readonly TextBox notes;
        private readonly TextBox status;
        private readonly ProgressBar progress;
        private readonly CheckBox automatic;
        private readonly ComboBox channel;
        private readonly Button check;
        private readonly Button primary;
        private readonly Button cancel;
        private readonly Button skip;
        private readonly Button later;
        private readonly Font titleFont;
        private readonly Font bodyFont;
        private bool rendering;
        internal bool AllowClose;

        internal UpdateForm(UpdateController updates)
        {
            controller = updates;
            AutoScaleDimensions = new SizeF(96, 96);
            AutoScaleMode = AutoScaleMode.Dpi;
            bodyFont = WechatTheme.BodyFont();
            titleFont = WechatTheme.TitleFont();
            Font = bodyFont;
            Text = "检查更新";
            AccessibleName = "程序更新窗口";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(760, 660);
            MinimumSize = new Size(620, 580);
            BackColor = WechatTheme.Page;
            ForeColor = WechatTheme.PrimaryText;
            TableLayoutPanel root = new RoundedTableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 9,
                Padding = new Padding(16), AutoScroll = true };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int i = 0; i < 9; i++) root.RowStyles.Add(new RowStyle(i == 3 ? SizeType.Percent : SizeType.AutoSize, i == 3 ? 100 : 0));
            Label title = new CatTitleLabel { AutoSize = true, Text = "程序更新", Font = titleFont, Margin = new Padding(0, 0, 0, 10) };
            root.Controls.Add(title, 0, 0);
            version = TextArea("更新版本与大小", 88);
            root.Controls.Add(version, 0, 1);
            root.Controls.Add(new Label { AutoSize = true, Text = "版本说明", Margin = new Padding(0, 8, 0, 6) }, 0, 2);
            notes = TextArea("更新版本说明", 160);
            // This is the flexible row: a fixed minimum would paint over the
            // status row when the user shrinks the update window.
            notes.MinimumSize = Size.Empty;
            notes.BorderStyle = BorderStyle.FixedSingle;
            notes.BackColor = WechatTheme.Card;
            notes.ScrollBars = ScrollBars.Vertical;
            root.Controls.Add(notes, 0, 3);
            progress = new ProgressBar { Dock = DockStyle.Fill, Height = 17, Margin = new Padding(0, 10, 0, 5),
                AccessibleName = "更新下载进度" };
            root.Controls.Add(progress, 0, 4);
            status = TextArea("更新状态", 76);
            status.ScrollBars = ScrollBars.Vertical;
            root.Controls.Add(status, 0, 5);
            automatic = new CheckBox { AutoSize = true, Text = "启动时及每天自动检查更新（不自动下载）",
                AccessibleName = "自动检查更新", Margin = new Padding(0, 8, 0, 8) };
            automatic.CheckedChanged += delegate { if (!rendering) controller.SetAutoCheck(automatic.Checked); };
            root.Controls.Add(automatic, 0, 6);
            FlowLayoutPanel channels = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = new Padding(0, 0, 0, 8) };
            channels.Controls.Add(new Label { Text = "更新渠道", AutoSize = true, Margin = new Padding(0, 5, 8, 0) });
            channel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 270,
                AccessibleName = "更新渠道", Margin = Padding.Empty };
            foreach (UpdateChannel item in new[] { UpdateChannel.Auto, UpdateChannel.GitHub, UpdateChannel.Gitee })
                channel.Items.Add(UpdateClient.ChannelName(item));
            channel.SelectedIndexChanged += delegate {
                if (!rendering && channel.SelectedIndex >= 0) controller.SetChannel((UpdateChannel)channel.SelectedIndex);
            };
            channels.Controls.Add(channel);
            root.Controls.Add(channels, 0, 7);
            FlowLayoutPanel actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Margin = Padding.Empty };
            check = MakeButton("检查更新");
            primary = MakeButton("立即更新");
            ((RoundedButton)primary).Primary = true;
            cancel = MakeButton("取消下载");
            skip = MakeButton("跳过此版本");
            later = MakeButton("稍后");
            check.Click += async delegate { await controller.CheckAsync(true); };
            primary.Click += async delegate {
                if (controller.Stage == UpdateStage.Ready)
                {
                    bool consent = MessageBox.Show(this,
                        "现在安装并重启本工具？\r\n\r\n程序会结束本工具正在进行的读取与备份任务，等待清理完成后更新。设置、手动标记和文件照片备份会保留。",
                        "安装并重启", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
                    await controller.InstallAsync(consent);
                }
                else await controller.DownloadAsync();
            };
            cancel.Click += delegate { controller.Cancel(); };
            skip.Click += delegate { controller.SkipVersion(); Hide(); };
            later.Click += delegate { Hide(); };
            actions.Controls.AddRange(new Control[] { check, primary, cancel, skip, later });
            root.Controls.Add(actions, 0, 8);
            Controls.Add(root);
            UiCopy.AttachTextControls(this);
            controller.Changed += Render;
            FormClosing += delegate(object sender, FormClosingEventArgs args) {
                if (!AllowClose) { args.Cancel = true; Hide(); }
            };
            Load += delegate {
                Rectangle area = Screen.FromControl(this).WorkingArea;
                MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
                Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
                Location = NativeMethods.ClampToWorkingArea(Location, Size);
            };
            Render();
        }

        private TextBox TextArea(string accessible, int height)
        {
            return new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = true,
                Height = height, MinimumSize = new Size(0, height), BorderStyle = BorderStyle.None,
                BackColor = BackColor, ForeColor = ForeColor, AccessibleName = accessible, Margin = Padding.Empty };
        }

        private static Button MakeButton(string text)
        {
            return new RoundedButton { Text = text, AccessibleName = text, AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(10, 6, 10, 6), Margin = new Padding(0, 4, 8, 0) };
        }

        internal void Open()
        {
            if (IsDisposed) return;
            Render();
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Location = NativeMethods.ClampToWorkingArea(Location, Size);
            Activate();
        }

        private void Render()
        {
            if (IsDisposed) return;
            rendering = true;
            try
            {
                UpdateRelease release = controller.Release;
                SetText(version, "当前版本：" + UpdateController.DisplayVersion(controller.CurrentVersion)
                    + (release == null ? "\r\n更新渠道：" + UpdateClient.ChannelName(controller.Channel) : "\r\n新版本：" + UpdateController.DisplayVersion(release.Version)
                    + "    下载大小：" + FormatSize(release.Package == null ? 0 : release.Package.Size)
                    + "\r\n版本来源：" + UpdateClient.SourceName(release.Source)
                    + (controller.DownloadSource == UpdateChannel.Auto ? "" : "    下载来源：" + UpdateClient.SourceName(controller.DownloadSource))));
                SetText(notes, release == null ? "检查完成后将在这里显示新版本说明。"
                    : String.IsNullOrWhiteSpace(release.Notes) ? "此版本未提供更新说明。" : release.Notes);
                SetText(status, controller.Status + (String.IsNullOrEmpty(controller.CheckWarning) ? "" : "\r\n" + controller.CheckWarning)
                    + (String.IsNullOrEmpty(controller.SettingsWarning) ? "" : "\r\n" + controller.SettingsWarning));
                automatic.Checked = controller.AutoCheck;
                channel.SelectedIndex = (int)controller.Channel;
                channel.Enabled = controller.CanChangeChannel;
                automatic.Enabled = !controller.InstallationCommitted;
                check.Enabled = !controller.IsBusy && controller.Stage != UpdateStage.Ready && !controller.InstallationCommitted;
                primary.Text = controller.Stage == UpdateStage.Ready ? "安装并重启" : "立即更新";
                primary.Enabled = !controller.IsBusy && release != null && !controller.InstallationCommitted;
                skip.Enabled = primary.Enabled;
                cancel.Visible = controller.IsBusy;
                cancel.Text = controller.Stage == UpdateStage.Downloading ? "取消下载" : "取消操作";
                cancel.Enabled = controller.IsBusy && !controller.InstallationCommitted;
                later.Enabled = !controller.InstallationCommitted;
                UpdateProgress value = controller.Progress;
                progress.Visible = controller.IsBusy;
                bool determinate = controller.Stage == UpdateStage.Downloading && value != null && value.Total > 0;
                progress.Style = determinate ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
                if (determinate) progress.Value = (int)Math.Max(0, Math.Min(100, value.Completed * 100.0 / value.Total));
            }
            finally { rendering = false; }
        }

        internal static string FormatSize(long bytes)
        { return bytes <= 0 ? "尚未提供" : (bytes / (1024.0 * 1024.0)).ToString("N1") + " MB"; }

        private static void SetText(TextBox control, string value)
        { if (control.Text != value) control.Text = value; }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { controller.Changed -= Render; titleFont.Dispose(); bodyFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
