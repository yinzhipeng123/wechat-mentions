using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class PetSettingsForm : Form
    {
        private readonly CheckBox enabled;
        private readonly CheckBox bubbles;
        private readonly ComboBox visibility;
        private readonly ComboBox scene;
        private readonly DateTimePicker workStart;
        private readonly DateTimePicker sleepStart;
        private readonly TextBox feedTimes;
        private readonly NumericUpDown minutes;
        private readonly Label error;
        private readonly Font bodyFont;
        private readonly Font titleFont;
        private readonly Func<PetSettings, bool> save;
        private PetSettings original;
        public bool AllowClose { get; set; }

        public PetSettingsForm(Func<PetSettings, bool> save)
        {
            this.save = save;
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            bodyFont = WechatTheme.BodyFont();
            titleFont = WechatTheme.TitleFont();
            Font = bodyFont;
            Text = "桌面宠物设置";
            AccessibleName = Text;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(610, 650);
            MinimumSize = new Size(510, 420);
            WechatTheme.ApplyForm(this);

            var root = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(22),
                ColumnCount = 1, RowCount = 3, Margin = Padding.Empty };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Controls.Add(root);
            root.Controls.Add(new Label { Text = "小猫的作息与场景", AutoSize = true, Font = titleFont,
                Margin = new Padding(0, 0, 0, 16) }, 0, 0);
            var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
            root.Controls.Add(scroll, 0, 1);
            var fields = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true,
                ColumnCount = 2, RowCount = 10, Padding = new Padding(0, 0, 12, 8) };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 136));
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            scroll.Controls.Add(fields);

            enabled = new CheckBox { Text = "启用桌面宠物", AutoSize = true, AccessibleName = "启用桌面宠物" };
            visibility = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
                AccessibleName = "宠物显示方式" };
            visibility.Items.AddRange(new object[] { "始终显示在桌面", "仅微信或本工具在前台时显示", "隐藏宠物（保留托盘入口）" });
            scene = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Top,
                AccessibleName = "宠物陪伴场景" };
            scene.Items.AddRange(new object[] { "日常陪伴", "同步打字" });
            workStart = TimePicker("出窝时间");
            sleepStart = TimePicker("回窝时间");
            feedTimes = new TextBox { Dock = DockStyle.Top, AccessibleName = "喂食提醒时间", MaxLength = 128 };
            minutes = new NumericUpDown { Minimum = 1, Maximum = 60, Value = 5,
                Width = 100, AccessibleName = "唤醒后陪伴分钟数" };
            bubbles = new CheckBox { Text = "显示问候和作息提醒", AutoSize = true, AccessibleName = "显示宠物气泡提醒" };
            AddField(fields, 0, "原创狸花猫", enabled);
            AddField(fields, 1, "显示方式", visibility);
            AddField(fields, 2, "陪伴场景", scene);
            AddField(fields, 3, "工作日出窝", workStart);
            AddField(fields, 4, "工作日回窝", sleepStart);
            AddField(fields, 5, "每日喂食", feedTimes);
            AddField(fields, 6, "唤醒后陪伴（分）", minutes);
            AddField(fields, 7, "气泡提醒", bubbles);
            Label note = new Label { AutoSize = true, Dock = DockStyle.Top, ForeColor = WechatTheme.MutedText,
                Text = "按电脑本地时间运行，周末在窝里休息。\r\n喂食时间用逗号分隔，例如 10:30, 15:00；留空关闭。\r\n回窝前 10 分钟提醒；睡觉时单击唤醒，右键可喂食。\r\n同步打字只在本机呈现按键动画，不记录或保存输入内容；\r\n睡觉、隐藏或关闭宠物时暂停。仅在本工具运行期间生效。",
                Margin = new Padding(0, 10, 0, 10), AccessibleName = "宠物作息说明" };
            fields.Controls.Add(note, 0, 8);
            fields.SetColumnSpan(note, 2);
            fields.SizeChanged += delegate { note.MaximumSize = new Size(Math.Max(180, fields.ClientSize.Width - 24), 0); };
            error = new Label { AutoSize = true, Dock = DockStyle.Top, ForeColor = Color.FromArgb(151, 68, 27),
                AccessibleName = "宠物设置提示", Margin = new Padding(0, 2, 0, 6) };
            fields.Controls.Add(error, 0, 9);
            fields.SetColumnSpan(error, 2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true,
                FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 12, 0, 0) };
            var confirm = new RoundedButton { Text = "保存设置", Primary = true, AutoSize = true, AccessibleName = "保存宠物设置" };
            var cancel = new RoundedButton { Text = "取消", AutoSize = true, AccessibleName = "取消宠物设置" };
            confirm.Click += delegate { Save(); };
            cancel.Click += delegate { Hide(); };
            actions.Controls.Add(confirm);
            actions.Controls.Add(cancel);
            root.Controls.Add(actions, 0, 2);
            AcceptButton = confirm;
            CancelButton = cancel;
            UiCopy.AttachTextControls(this);
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (!AllowClose && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
            };
        }

        private static DateTimePicker TimePicker(string name)
        {
            return new DateTimePicker { Format = DateTimePickerFormat.Custom, CustomFormat = "HH:mm",
                ShowUpDown = true, Width = 120, AccessibleName = name };
        }

        private static void AddField(TableLayoutPanel fields, int row, string caption, Control control)
        {
            fields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            fields.Controls.Add(new Label { Text = caption, AutoSize = true,
                Margin = new Padding(0, 8, 8, 12), AccessibleName = caption }, 0, row);
            control.Margin = new Padding(0, 4, 0, 10);
            fields.Controls.Add(control, 1, row);
        }

        internal void SetSettings(PetSettings settings)
        {
            original = settings.Copy();
            enabled.Checked = settings.Enabled;
            visibility.SelectedIndex = (int)settings.Visibility;
            scene.SelectedIndex = settings.Scene == PetScene.Typing ? 1 : 0;
            workStart.Value = DateTime.Today.Add(settings.WorkStart);
            sleepStart.Value = DateTime.Today.Add(settings.SleepStart);
            feedTimes.Text = String.Join(", ", settings.FeedTimes.Select(t => t.ToString(@"hh\:mm", CultureInfo.InvariantCulture)));
            minutes.Value = Math.Max(1, Math.Min(60, (int)Math.Ceiling(settings.CompanionSeconds / 60.0)));
            bubbles.Checked = settings.ShowBubbles;
            error.Text = "";
        }

        public void Open(PetSettings settings)
        {
            SetSettings(settings);
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Rectangle area = Screen.FromControl(this).WorkingArea;
            MinimumSize = new Size(Math.Min(MinimumSize.Width, area.Width), Math.Min(MinimumSize.Height, area.Height));
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = DisplayPolicy.Clamp(Location, Size, area);
            Activate();
        }

        internal bool TryCollect(out PetSettings proposed, out string message)
        {
            proposed = (original ?? new PetSettings()).Copy();
            message = null;
            proposed.Enabled = enabled.Checked;
            proposed.Visibility = (PetVisibility)Math.Max(0, visibility.SelectedIndex);
            proposed.Kind = PetKind.TabbyCat;
            proposed.Scene = scene.SelectedIndex == 1 ? PetScene.Typing : PetScene.Companion;
            proposed.WorkStart = new TimeSpan(workStart.Value.Hour, workStart.Value.Minute, 0);
            proposed.SleepStart = new TimeSpan(sleepStart.Value.Hour, sleepStart.Value.Minute, 0);
            if (proposed.WorkStart >= proposed.SleepStart)
            { message = "回窝时间需要晚于出窝时间。"; return false; }
            var times = new List<TimeSpan>();
            foreach (string part in feedTimes.Text.Split(new[] { ',', '，', ';', '；' }, StringSplitOptions.RemoveEmptyEntries))
            {
                TimeSpan time;
                if (!TimeSpan.TryParseExact(part.Trim(), new[] { @"hh\:mm", @"h\:mm" }, CultureInfo.InvariantCulture, out time) ||
                    time < TimeSpan.Zero || time >= TimeSpan.FromDays(1))
                { message = "请按 HH:mm 输入喂食时间，例如 10:30, 15:00。"; return false; }
                times.Add(time);
            }
            proposed.FeedTimes = times.Distinct().OrderBy(t => t).ToList();
            if (proposed.FeedTimes.Count > 8) { message = "每天最多设置 8 次喂食提醒。"; return false; }
            proposed.CompanionSeconds = (int)minutes.Value * 60;
            proposed.ShowBubbles = bubbles.Checked;
            return true;
        }

        private void Save()
        {
            PetSettings proposed;
            string message;
            if (!TryCollect(out proposed, out message)) { error.Text = message; return; }
            if (save != null && !save(proposed)) { error.Text = "设置未保存，请检查设置目录后再试。"; return; }
            Hide();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { bodyFont.Dispose(); titleFont.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
