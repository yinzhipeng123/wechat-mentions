using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class WechatTheme
    {
        internal static readonly Color Page = Color.FromArgb(246, 248, 246);
        internal static readonly Color Card = Color.White;
        internal static readonly Color CardSoft = Color.FromArgb(230, 244, 238);
        internal static readonly Color Primary = Color.FromArgb(22, 111, 87);
        internal static readonly Color Accent = Color.FromArgb(7, 193, 96);
        internal static readonly Color PrimaryHover = Color.FromArgb(15, 132, 100);
        internal static readonly Color PrimaryText = Color.FromArgb(27, 43, 39);
        internal static readonly Color MutedText = Color.FromArgb(102, 116, 111);
        internal static readonly Color Border = Color.FromArgb(207, 218, 211);
        internal static readonly Color GridLine = Color.FromArgb(232, 237, 234);
        internal static readonly Color GridHeader = Color.FromArgb(237, 244, 240);
        internal static readonly Color Selection = Color.FromArgb(222, 239, 229);
        internal static readonly Color Warning = Color.FromArgb(255, 248, 229);
        internal static readonly Color WarningText = Color.FromArgb(132, 93, 20);
        internal static readonly Color Input = Color.FromArgb(248, 250, 248);
        internal const int CornerRadius = 10;

        internal static Font BodyFont()
        { return new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point); }

        internal static Font SmallFont()
        { return new Font("Microsoft YaHei UI", 10F, FontStyle.Regular, GraphicsUnit.Point); }

        internal static Font HeadingFont()
        { return new Font("Microsoft YaHei UI", 12F, FontStyle.Bold, GraphicsUnit.Point); }

        internal static Font TitleFont()
        { return new Font("Microsoft YaHei UI", 18F, FontStyle.Bold, GraphicsUnit.Point); }

        internal static void ApplyForm(Form form)
        {
            if (form == null) return;
            form.BackColor = Page;
            form.ForeColor = PrimaryText;
            if (form.Font == null) form.Font = BodyFont();
        }

        internal static void ApplyButton(Button button, bool primary)
        {
            if (button == null) return;
            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = primary ? Primary : Border;
            button.BackColor = primary ? Primary : Card;
            button.ForeColor = primary ? Color.White : Primary;
            button.Cursor = Cursors.Hand;
            button.Padding = new Padding(10, 5, 10, 5);
            RoundedButton rounded = button as RoundedButton;
            if (rounded != null) rounded.Primary = primary;
        }

        internal static void ApplyGrid(DataGridView grid, Font headerFont, Font bodyFont)
        {
            if (grid == null) return;
            grid.BackgroundColor = Card;
            grid.GridColor = GridLine;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle {
                BackColor = GridHeader, ForeColor = PrimaryText, Font = headerFont,
                SelectionBackColor = GridHeader, SelectionForeColor = PrimaryText,
                Padding = new Padding(5, 0, 5, 0)
            };
            grid.DefaultCellStyle = new DataGridViewCellStyle {
                BackColor = Card, ForeColor = PrimaryText, SelectionBackColor = Selection,
                SelectionForeColor = PrimaryText, Font = bodyFont, Padding = new Padding(5, 2, 5, 2)
            };
        }
    }

    // Keep the heading's text as a native Label so existing text-copy and
    // accessibility helpers still expose it. Only the small badge is drawn.
    internal class CatTitleLabel : Label
    {
        public CatTitleLabel()
        {
            Padding = new Padding(40, 0, 0, 0);
            SetStyle(ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            float scale = e.Graphics.DpiX / 96F;
            float size = Math.Min(30F * scale, ClientSize.Height - 2F);
            if (size < 4) return;
            GraphicsState saved = e.Graphics.Save();
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.TranslateTransform(1F, Math.Max(0, (ClientSize.Height - size) / 2F));
            e.Graphics.ScaleTransform(size / 32F, size / 32F);
            Color ink = SystemInformation.HighContrast ? SystemColors.WindowText : Color.FromArgb(164, 151, 124);
            using (SolidBrush disc = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Window : WechatTheme.CardSoft))
            using (SolidBrush cat = new SolidBrush(ink))
            using (SolidBrush cream = new SolidBrush(Color.FromArgb(250, 238, 209)))
            using (SolidBrush green = new SolidBrush(WechatTheme.Accent))
            {
                e.Graphics.FillEllipse(disc, 0, 0, 32, 32);
                e.Graphics.FillPolygon(cat, new PointF[] { new PointF(6, 16), new PointF(6, 5), new PointF(14, 11) });
                e.Graphics.FillPolygon(cat, new PointF[] { new PointF(20, 10), new PointF(27, 6), new PointF(27, 19) });
                e.Graphics.FillEllipse(cat, 5, 10, 23, 18);
                e.Graphics.FillEllipse(cream, 16, 20, 7, 5);
                e.Graphics.FillEllipse(cream, 10, 16, 3, 4);
                e.Graphics.FillEllipse(cream, 21, 15, 3, 4);
                if (!SystemInformation.HighContrast)
                {
                    using (Pen stripe = new Pen(Color.FromArgb(81, 74, 58), 1.3F) { LineJoin = LineJoin.Round })
                    {
                        e.Graphics.DrawLines(stripe, new[] { new PointF(12, 11), new PointF(13, 15),
                            new PointF(16, 12), new PointF(19, 15), new PointF(20, 11) });
                        e.Graphics.DrawLine(stripe, 6, 18, 9, 19);
                        e.Graphics.DrawLine(stripe, 25, 18, 28, 17);
                    }
                    using (Brush pupil = new SolidBrush(Color.FromArgb(65, 61, 52)))
                    {
                        e.Graphics.FillEllipse(pupil, 11, 17, 1, 2);
                        e.Graphics.FillEllipse(pupil, 22, 16, 1, 2);
                    }
                }
                e.Graphics.FillEllipse(green, 24, 24, 7, 7);
            }
            e.Graphics.Restore(saved);
        }
    }

    internal class RoundedPanel : Panel
    {
        private int radius = WechatTheme.CornerRadius;

        internal int CornerRadius
        {
            get { return radius; }
            set { radius = Math.Max(2, value); Invalidate(); }
        }

        public RoundedPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = WechatTheme.Card;
            Padding = new Padding(1);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            PaintCard(this, e, radius);
        }

        internal static void PaintCard(Control control, PaintEventArgs e, int radius)
        {
            e.Graphics.Clear(control.Parent == null ? WechatTheme.Page : control.Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle bounds = new Rectangle(0, 0, Math.Max(0, control.Width - 1), Math.Max(0, control.Height - 1));
            using (GraphicsPath path = RoundedPath(bounds, (int)Math.Ceiling(radius * e.Graphics.DpiX / 96F)))
            using (SolidBrush brush = new SolidBrush(SystemInformation.HighContrast ? SystemColors.Window : control.BackColor))
            using (Pen pen = new Pen(SystemInformation.HighContrast ? SystemColors.WindowText : WechatTheme.Border))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
        }

        private static GraphicsPath RoundedPath(Rectangle bounds, int corner)
        {
            int diameter = Math.Min(corner * 2, Math.Min(bounds.Width, bounds.Height));
            GraphicsPath path = new GraphicsPath();
            if (diameter <= 1) { path.AddRectangle(bounds); return path; }
            Rectangle arc = new Rectangle(bounds.Left, bounds.Top, diameter, diameter);
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }
    }

    internal class RoundedTableLayoutPanel : TableLayoutPanel
    {
        public RoundedTableLayoutPanel()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = WechatTheme.Card;
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        { RoundedPanel.PaintCard(this, e, WechatTheme.CornerRadius); }
    }

    internal class RoundedButton : Button
    {
        private bool hovered;
        private bool pressed;
        private bool primary;

        internal bool Primary
        {
            get { return primary; }
            set { primary = value; Invalidate(); }
        }

        public RoundedButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseVisualStyleBackColor = false;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(10, 5, 10, 5);
            Cursor = Cursors.Hand;
        }

        protected override void OnMouseEnter(EventArgs e)
        { base.OnMouseEnter(e); hovered = true; Invalidate(); }

        protected override void OnMouseLeave(EventArgs e)
        { base.OnMouseLeave(e); hovered = false; pressed = false; Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        { base.OnMouseDown(e); if (e.Button == MouseButtons.Left) pressed = true; Invalidate(); }

        protected override void OnMouseUp(MouseEventArgs e)
        { base.OnMouseUp(e); pressed = false; Invalidate(); }

        protected override void OnGotFocus(EventArgs e)
        { base.OnGotFocus(e); Invalidate(); }

        protected override void OnLostFocus(EventArgs e)
        { base.OnLostFocus(e); Invalidate(); }

        protected override void OnKeyDown(KeyEventArgs e)
        { base.OnKeyDown(e); if (e.KeyCode == Keys.Space) { pressed = true; Invalidate(); } }

        protected override void OnKeyUp(KeyEventArgs e)
        { base.OnKeyUp(e); if (e.KeyCode == Keys.Space) { pressed = false; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Parent == null ? WechatTheme.Page : Parent.BackColor);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle bounds = new Rectangle(0, 0, Math.Max(0, Width - 1), Math.Max(0, Height - 1));
            Color baseColor = primary ? WechatTheme.Primary : WechatTheme.Card;
            if (!Enabled) baseColor = Color.FromArgb(235, 239, 236);
            else if (pressed && primary) baseColor = Color.FromArgb(10, 95, 73);
            else if (hovered && primary) baseColor = WechatTheme.PrimaryHover;
            else if (hovered) baseColor = Color.FromArgb(242, 248, 244);
            Color textColor = primary && Enabled ? Color.White : WechatTheme.Primary;
            if (!Enabled) textColor = WechatTheme.MutedText;
            if (SystemInformation.HighContrast)
            {
                baseColor = SystemColors.Control;
                textColor = Enabled ? SystemColors.ControlText : SystemColors.GrayText;
            }
            using (GraphicsPath path = RoundedPath(bounds, (int)Math.Ceiling(WechatTheme.CornerRadius * e.Graphics.DpiX / 96F)))
            using (SolidBrush brush = new SolidBrush(baseColor))
            using (Pen pen = new Pen(SystemInformation.HighContrast ? SystemColors.ControlText : primary ? WechatTheme.Primary : WechatTheme.Border))
            {
                e.Graphics.FillPath(brush, path);
                e.Graphics.DrawPath(pen, path);
            }
            TextRenderer.DrawText(e.Graphics, Text, Font, bounds, textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues)
            {
                Rectangle focus = Rectangle.Inflate(bounds, -5, -5);
                ControlPaint.DrawFocusRectangle(e.Graphics, focus, textColor, baseColor);
            }
        }

        private static GraphicsPath RoundedPath(Rectangle bounds, int corner)
        {
            int diameter = Math.Min(corner * 2, Math.Min(bounds.Width, bounds.Height));
            GraphicsPath path = new GraphicsPath();
            if (diameter <= 1) { path.AddRectangle(bounds); return path; }
            Rectangle arc = new Rectangle(bounds.Left, bounds.Top, diameter, diameter);
            path.AddArc(arc, 180, 90);
            arc.X = bounds.Right - diameter;
            path.AddArc(arc, 270, 90);
            arc.Y = bounds.Bottom - diameter;
            path.AddArc(arc, 0, 90);
            arc.X = bounds.Left;
            path.AddArc(arc, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
