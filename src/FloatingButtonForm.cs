using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace WechatMentions
{
    internal sealed class FloatingButtonForm : Form
    {
        private Point mouseOrigin;
        private Point windowOrigin;
        private bool mouseDown;
        private bool dragging;
        private bool hovered;
        private readonly ToolTip tip;

        public event EventHandler OpenRequested;
        public event EventHandler PositionChanged;

        public FloatingButtonForm()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            ClientSize = new Size(66, 66);
            BackColor = Color.FromArgb(22, 111, 87);
            Cursor = Cursors.Hand;
            Text = "微信 @我 · 悬浮入口";
            AccessibleName = "打开 @我的历史消息";
            AccessibleDescription = "单击打开历史面板，拖动调整位置，右键打开菜单。";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            tip = new ToolTip();
            tip.SetToolTip(this, "@我的历史消息\n单击打开 · 拖动移动 · 右键菜单");
            UpdateRegion();
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                parameters.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            {
                message.Result = new IntPtr(3); // MA_NOACTIVATE: keep the current application's focus
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            UpdateRegion();
        }

        private void UpdateRegion()
        {
            if (Width < 1 || Height < 1) return;
            using (GraphicsPath path = new GraphicsPath())
            {
                path.AddEllipse(0, 0, Width, Height);
                Region old = Region;
                Region = new Region(path);
                if (old != null) old.Dispose();
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            Color background = hovered ? Color.FromArgb(15, 132, 100) : Color.FromArgb(22, 111, 87);
            using (SolidBrush brush = new SolidBrush(background))
                e.Graphics.FillEllipse(brush, 0, 0, ClientSize.Width, ClientSize.Height);
            using (Pen border = new Pen(Color.FromArgb(78, 162, 132), Math.Max(1F, Width / 66F)))
                e.Graphics.DrawEllipse(border, 1, 1, ClientSize.Width - 3, ClientSize.Height - 3);
            using (Font font = new Font("Microsoft YaHei UI", Math.Max(13F, Width * 0.25F), FontStyle.Bold, GraphicsUnit.Pixel))
            using (SolidBrush foreground = new SolidBrush(Color.White))
            using (StringFormat format = new StringFormat())
            {
                format.Alignment = StringAlignment.Center;
                format.LineAlignment = StringAlignment.Center;
                e.Graphics.DrawString("@我", font, foreground, ClientRectangle, format);
            }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            mouseDown = true;
            dragging = false;
            mouseOrigin = Control.MousePosition;
            windowOrigin = Location;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!mouseDown) return;
            Point cursor = Control.MousePosition;
            int dx = cursor.X - mouseOrigin.X;
            int dy = cursor.Y - mouseOrigin.Y;
            if (!dragging && (Math.Abs(dx) >= SystemInformation.DragSize.Width / 2 ||
                              Math.Abs(dy) >= SystemInformation.DragSize.Height / 2))
                dragging = true;
            if (dragging)
                Location = NativeMethods.ClampToWorkingArea(new Point(windowOrigin.X + dx, windowOrigin.Y + dy), Size);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left || !mouseDown) return;
            bool wasDragging = dragging;
            mouseDown = false;
            dragging = false;
            Capture = false;
            if (wasDragging)
            {
                EventHandler changed = PositionChanged;
                if (changed != null) changed(this, EventArgs.Empty);
            }
            else if (ClientRectangle.Contains(e.Location))
            {
                EventHandler requested = OpenRequested;
                if (requested != null) requested(this, EventArgs.Empty);
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture)
            {
                mouseDown = false;
                dragging = false;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && tip != null) tip.Dispose();
            base.Dispose(disposing);
        }
    }
}
