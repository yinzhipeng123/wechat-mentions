using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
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
        private bool showBubbles = true;
        private bool rendering;
        private bool imageUpdateQueued;
        private bool surfaceReady;
        private int handleGeneration;
        private bool nativeRenderingFailed;
        private int frame = 1;
        private string message;
        private long messageUntil;
        private readonly Stopwatch animationClock = Stopwatch.StartNew();
        private readonly ToolTip tip;
        private DesktopPetSnapshot snapshot;
        private Bitmap rendered;

        public event EventHandler OpenRequested;
        public event EventHandler InteractRequested;
        public event EventHandler PositionChanged;

        public bool ShowBubbles
        {
            get { return showBubbles; }
            set { if (showBubbles == value) return; showBubbles = value; UpdateWindowImage(); }
        }

        internal bool LayeredRenderSucceeded { get; private set; }
        internal DesktopPetVisualState VisualState
        { get { return snapshot == null ? DesktopPetVisualState.Working : snapshot.VisualState; } }

        public FloatingButtonForm()
        {
            // This window contains only a pixel surface. WinForms can consume
            // auto-scaling before its borderless native handle is ready, so size
            // it explicitly at the desktop DPI instead of scaling controls.
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            using (Graphics desktop = Graphics.FromHwnd(IntPtr.Zero))
                ClientSize = GetSizeForDpi(desktop.DpiX);
            Cursor = Cursors.Hand;
            Text = "桌面小猫 · 微信 @我";
            AccessibleName = "桌面小猫";
            AccessibleRole = AccessibleRole.PushButton;
            AccessibleDescription = "单击互动或打开历史面板，拖动调整位置，右键喂食或打开菜单。";
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            tip = new ToolTip { InitialDelay = 600, ReshowDelay = 200, AutoPopDelay = 5000 };
            UpdateTip();
        }

        internal static Size GetSizeForDpi(float dpi)
        {
            if (Single.IsNaN(dpi) || Single.IsInfinity(dpi) || dpi <= 0) dpi = 96;
            float scale = dpi / 96F * 1.25F;
            return new Size(Math.Max(1, (int)Math.Round(PetRenderer.CanvasWidth * scale)),
                Math.Max(1, (int)Math.Round(PetRenderer.CanvasHeight * scale)));
        }

        public void SetPetState(DesktopPetSnapshot value)
        {
            string previousText = BubbleText;
            DesktopPetVisualState previousState = VisualState;
            snapshot = value;
            UpdateTip();
            if (previousState != VisualState || previousText != BubbleText) UpdateWindowImage();
        }

        // The application's existing 300 ms timer drives this; the form owns no
        // background timer and therefore cannot outlive application shutdown.
        public void AdvanceAnimation()
        {
            if (IsDisposed || Disposing) return;
            frame = (frame + 1) % 100000;
            if (Visible) UpdateWindowImage();
        }

        public void ShowMessage(string text, int seconds)
        {
            message = text;
            messageUntil = animationClock.ElapsedMilliseconds + Math.Max(1, Math.Min(seconds, 60)) * 1000L;
            UpdateWindowImage();
        }

        private string BubbleText
        {
            get
            {
                if (!showBubbles) return null;
                if (!String.IsNullOrEmpty(message) && animationClock.ElapsedMilliseconds < messageUntil) return message;
                if (VisualState == DesktopPetVisualState.Greeting)
                {
                    int minutes = snapshot != null && snapshot.GreetingUntil.HasValue
                        ? Math.Max(1, (int)Math.Ceiling((snapshot.GreetingUntil.Value - snapshot.Now).TotalMinutes)) : 5;
                    return "喵～很高兴见到你\n再陪你 " + minutes + " 分钟就回窝";
                }
                if (VisualState == DesktopPetVisualState.Feeding) return "啊呜～谢谢投喂！\n吃饱才有力气陪你呀";
                if (VisualState == DesktopPetVisualState.Hungry) return "肚子咕噜咕噜了…\n右键菜单可以给我喂食";
                if (hovered) return VisualState == DesktopPetVisualState.Sleeping
                    ? "呼噜…我正在窝里休息\n点一下，就起来跟你打招呼"
                    : "我在这里陪你办公\n点我打开 @我 · 拖动搬家";
                return null;
            }
        }

        private void UpdateTip()
        {
            if (tip == null || IsDisposed) return;
            string text = VisualState == DesktopPetVisualState.Sleeping
                ? "小猫在窝里睡觉。单击唤醒 · 拖动搬家 · 右键喂食/菜单"
                : "单击打开 @我的历史消息 · 拖动搬家 · 右键喂食/菜单";
            if (tip.GetToolTip(this) != text) tip.SetToolTip(this, text);
            AccessibleDescription = text;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams parameters = base.CreateParams;
                // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_LAYERED.
                parameters.ExStyle |= 0x08000000 | 0x00000080 | 0x00080000;
                return parameters;
            }
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0021) // WM_MOUSEACTIVATE
            {
                message.Result = new IntPtr(3); // MA_NOACTIVATE
                return;
            }
            base.WndProc(ref message);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            surfaceReady = false;
            imageUpdateQueued = false;
            handleGeneration++;
            base.OnHandleCreated(e);
            QueueWindowImage();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            surfaceReady = false;
            imageUpdateQueued = false;
            handleGeneration++;
            base.OnHandleDestroyed(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            QueueWindowImage();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            QueueWindowImage();
        }

        private void QueueWindowImage()
        {
            if (imageUpdateQueued || !IsHandleCreated || IsDisposed || Disposing) return;
            imageUpdateQueued = true;
            int generation = handleGeneration;
            BeginInvoke((MethodInvoker)delegate {
                if (generation != handleGeneration) return;
                imageUpdateQueued = false;
                if (!IsHandleCreated || IsDisposed || Disposing) return;
                if (!surfaceReady)
                {
                    // UpdateLayeredWindow changes the native OUTER size. Calling
                    // it from handle creation/WM_SIZE while WinForms is still
                    // adjusting the non-client area repeatedly shrinks the form.
                    // Wait for that stack to finish, then establish the surface.
                    using (Graphics graphics = CreateGraphics())
                        ClientSize = GetSizeForDpi(graphics.DpiX);
                    Location = NativeMethods.ClampToWorkingArea(Location, Size);
                    surfaceReady = true;
                }
                UpdateWindowImage();
            });
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            if (nativeRenderingFailed) e.Graphics.Clear(BackColor);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            if (rendered != null) e.Graphics.DrawImageUnscaled(rendered, 0, 0);
        }

        // Synthetic UI tests check the alpha boundary used by layered windows.
        internal bool HitTestPet(Point point)
        {
            return rendered != null && point.X >= 0 && point.Y >= 0 && point.X < rendered.Width && point.Y < rendered.Height &&
                rendered.GetPixel(point.X, point.Y).A > 0;
        }

        private void UpdateWindowImage()
        {
            if (!surfaceReady || !IsHandleCreated || rendering || IsDisposed || Disposing ||
                ClientSize.Width < 1 || ClientSize.Height < 1) return;
            rendering = true;
            try
            {
                Bitmap next = PetRenderer.Render(ClientSize, VisualState, frame, BubbleText, hovered);
                Bitmap previous = rendered;
                rendered = next;
                if (previous != null) previous.Dispose();
                if (!IsHandleCreated) return;
                if (!nativeRenderingFailed)
                {
                    LayeredRenderSucceeded = PetLayeredWindow.Present(Handle, Location, next);
                    if (!LayeredRenderSucceeded)
                    {
                        // Some remote/legacy desktops reject per-pixel alpha.
                        // Retain a usable pet rather than a blank window there.
                        nativeRenderingFailed = true;
                        BackColor = Color.Magenta;
                        TransparencyKey = Color.Magenta;
                    }
                }
                if (nativeRenderingFailed) Invalidate();
            }
            finally { rendering = false; }
        }

        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hovered = true;
            UpdateWindowImage();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hovered = false;
            UpdateWindowImage();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || !HitTestPet(e.Location)) return;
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
            else if (HitTestPet(e.Location))
            {
                EventHandler requested = InteractRequested ?? OpenRequested;
                if (requested != null) requested(this, EventArgs.Empty);
            }
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (!Capture) { mouseDown = false; dragging = false; }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                animationClock.Stop();
                if (tip != null) tip.Dispose();
                if (rendered != null) { rendered.Dispose(); rendered = null; }
            }
            base.Dispose(disposing);
        }
    }

    internal static class PetLayeredWindow
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; public NativePoint(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeSize { public int Width, Height; public NativeSize(int width, int height) { Width = width; Height = height; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        private struct Blend { public byte Operation, Flags, Alpha, Format; }
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screenDc, ref NativePoint destination,
            ref NativeSize size, IntPtr sourceDc, ref NativePoint source, int colorKey, ref Blend blend, int flags);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr bitmap);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);

        internal static bool Present(IntPtr window, Point location, Bitmap bitmap)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero), memoryDc = IntPtr.Zero, nativeBitmap = IntPtr.Zero, previous = IntPtr.Zero;
            try
            {
                if (screenDc == IntPtr.Zero) return false;
                memoryDc = CreateCompatibleDC(screenDc);
                if (memoryDc == IntPtr.Zero) return false;
                nativeBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                previous = SelectObject(memoryDc, nativeBitmap);
                NativePoint destination = new NativePoint(location.X, location.Y), source = new NativePoint(0, 0);
                NativeSize size = new NativeSize(bitmap.Width, bitmap.Height);
                Blend blend = new Blend { Operation = 0, Flags = 0, Alpha = 255, Format = 1 };
                return UpdateLayeredWindow(window, screenDc, ref destination, ref size, memoryDc, ref source, 0, ref blend, 2);
            }
            finally
            {
                if (previous != IntPtr.Zero && memoryDc != IntPtr.Zero) SelectObject(memoryDc, previous);
                if (nativeBitmap != IntPtr.Zero) DeleteObject(nativeBitmap);
                if (memoryDc != IntPtr.Zero) DeleteDC(memoryDc);
                if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }
}
