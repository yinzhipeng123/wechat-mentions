using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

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
        private readonly Func<long> elapsedMilliseconds;
        private readonly Timer animationTimer;
        private readonly PetAnimation movement = new PetAnimation();
        private readonly PetTypingState typing = new PetTypingState();
        private readonly IPetKeyboardInput keyboard;
        private PetScene scene;
        private bool keyboardStartFailed;
        private volatile bool sessionLocked;
        private volatile bool suspended;
        private readonly ToolTip tip;
        private DesktopPetSnapshot snapshot;
        private Bitmap rendered;

        public event EventHandler OpenRequested;
        public event EventHandler InteractRequested;
        public event EventHandler PositionChanged;
        internal event EventHandler RefreshStateRequested;

        public bool ShowBubbles
        {
            get { return showBubbles; }
            set { if (showBubbles == value) return; showBubbles = value; UpdateWindowImage(); }
        }

        internal bool LayeredRenderSucceeded { get; private set; }
        internal DesktopPetVisualState VisualState
        { get { return snapshot == null ? DesktopPetVisualState.Working : snapshot.VisualState; } }

        public FloatingButtonForm() : this(new PetKeyboardInput(), null) { }

        internal FloatingButtonForm(IPetKeyboardInput keyboard, Func<long> elapsedMilliseconds)
        {
            if (keyboard == null) throw new ArgumentNullException("keyboard");
            this.keyboard = keyboard;
            this.elapsedMilliseconds = elapsedMilliseconds ?? (() => animationClock.ElapsedMilliseconds);
            keyboard.KeyChanged += OnPetKeyChanged;
            animationTimer = new Timer { Interval = 100 };
            animationTimer.Tick += delegate { AdvanceAnimation(); };
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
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
            Text = "桌面狸花猫 · 微信 @我";
            AccessibleName = "桌面狸花猫";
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
            movement.SetTarget(VisualState, elapsedMilliseconds(), Visible);
            UpdateKeyboardState();
            RefreshAnimationTimer();
            UpdateTip();
            if (previousState != VisualState || previousText != BubbleText) UpdateWindowImage();
        }

        internal PetScene Scene
        {
            get { return scene; }
            set
            {
                if (scene == value) return;
                scene = value;
                keyboardStartFailed = false;
                typing.Clear();
                UpdateKeyboardState();
                RefreshAnimationTimer();
                UpdateTip();
                UpdateWindowImage();
            }
        }

        internal PetAnimationSnapshot Motion { get { return movement.Snapshot(elapsedMilliseconds()); } }
        internal PetTypingSnapshot Typing { get { return typing.Snapshot(elapsedMilliseconds(), TypingSceneVisible); } }
        private bool TypingSceneVisible
        {
            get { return scene == PetScene.Typing && VisualState != DesktopPetVisualState.Sleeping &&
                VisualState != DesktopPetVisualState.Feeding && Motion.Motion == PetMotion.None; }
        }

        private void OnPetKeyChanged(int key, bool down)
        {
            if (IsDisposed || Disposing || !IsHandleCreated || !Visible || !Enabled || sessionLocked || suspended ||
                !TypingSceneVisible || !keyboard.IsRunning) return;
            typing.Accept(key, down, elapsedMilliseconds());
        }

        private void UpdateKeyboardState()
        {
            if (keyboard == null) return;
            bool active = IsHandleCreated && Visible && Enabled && !IsDisposed && !Disposing && !sessionLocked && !suspended && TypingSceneVisible;
            if (!active)
            {
                keyboard.Stop();
                typing.Clear();
            }
            else if (!keyboard.IsRunning && !keyboardStartFailed && !keyboard.Start())
            {
                keyboardStartFailed = true;
                typing.Clear();
                ShowMessage("键盘互动暂不可用\n可重新切换场景再试", 8);
            }
        }

        private void RefreshAnimationTimer()
        {
            if (animationTimer == null) return;
            if (!IsHandleCreated || !Visible || !Enabled || IsDisposed || Disposing || sessionLocked || suspended)
            { animationTimer.Stop(); return; }
            animationTimer.Interval = Motion.Motion != PetMotion.None || TypingSceneVisible ? 33 :
                VisualState == DesktopPetVisualState.Sleeping ? 250 : 100;
            animationTimer.Start();
        }

        // A UI timer draws smooth motion independently of the slower work/backup
        // scheduler. It is stopped while hidden, asleep behind a locked desktop,
        // suspended, or shutting down; no animation worker thread is created.
        public void AdvanceAnimation()
        {
            if (IsDisposed || Disposing) return;
            frame = (int)(elapsedMilliseconds() / 120 % 100000) + 1;
            UpdateKeyboardState();
            RefreshAnimationTimer();
            if (Visible) UpdateWindowImage();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            movement.Reset(VisualState);
            keyboardStartFailed = false;
            UpdateKeyboardState();
            RefreshAnimationTimer();
        }

        protected override void OnEnabledChanged(EventArgs e)
        {
            base.OnEnabledChanged(e);
            UpdateKeyboardState();
            RefreshAnimationTimer();
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect ||
                e.Reason == SessionSwitchReason.RemoteDisconnect || e.Reason == SessionSwitchReason.SessionLogoff)
                sessionLocked = true;
            else if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.ConsoleConnect ||
                e.Reason == SessionSwitchReason.RemoteConnect || e.Reason == SessionSwitchReason.SessionLogon)
                sessionLocked = false;
            QueueInputLifecycle();
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Suspend) suspended = true;
            else if (e.Mode == PowerModes.Resume) suspended = false;
            else return;
            QueueInputLifecycle();
        }

        private void QueueInputLifecycle()
        {
            if (!IsHandleCreated || IsDisposed || Disposing) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate {
                    if (IsDisposed || Disposing) return;
                    // Lock/unlock may both arrive while the UI is busy. Always
                    // retire the old native key state even if already resumed.
                    keyboard.Stop();
                    typing.Clear();
                    keyboardStartFailed = false;
                    EventHandler refresh = RefreshStateRequested;
                    if (refresh != null) refresh(this, EventArgs.Empty);
                    UpdateKeyboardState();
                    RefreshAnimationTimer();
                });
            }
            catch (InvalidOperationException) { }
        }

        public void ShowMessage(string text, int seconds)
        {
            message = text;
            messageUntil = elapsedMilliseconds() + Math.Max(1, Math.Min(seconds, 60)) * 1000L;
            UpdateWindowImage();
        }

        private string BubbleText
        {
            get
            {
                if (!showBubbles) return null;
                if (!String.IsNullOrEmpty(message) && elapsedMilliseconds() < messageUntil) return message;
                if (VisualState == DesktopPetVisualState.Greeting)
                {
                    int minutes = snapshot != null && snapshot.GreetingUntil.HasValue
                        ? Math.Max(1, (int)Math.Ceiling((snapshot.GreetingUntil.Value - snapshot.Now).TotalMinutes)) : 5;
                    return "喵～很高兴见到你\n再陪你 " + minutes + " 分钟就回窝";
                }
                if (VisualState == DesktopPetVisualState.Feeding) return "啊呜～谢谢投喂！\n吃饱才有力气陪你呀";
                if (VisualState == DesktopPetVisualState.Hungry) return "肚子咕噜咕噜了…\n右键菜单可以给我喂食";
                if (hovered && TypingSceneVisible) return "你敲哪个键，我就跟着敲\n右键可切换陪伴场景";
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
            UpdateKeyboardState();
            RefreshAnimationTimer();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (keyboard != null) keyboard.Stop();
            typing.Clear();
            if (animationTimer != null) animationTimer.Stop();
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
                Bitmap next = PetRenderer.Render(ClientSize, VisualState, frame, BubbleText, hovered, Motion, Typing);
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
                SystemEvents.SessionSwitch -= OnSessionSwitch;
                SystemEvents.PowerModeChanged -= OnPowerModeChanged;
                animationTimer.Stop();
                animationTimer.Dispose();
                keyboard.KeyChanged -= OnPetKeyChanged;
                keyboard.Dispose();
                typing.Clear();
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
