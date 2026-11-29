using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WechatMentions
{
    // Entirely synthetic: no MentionsContext, account discovery, or chat reader.
    internal static class PetVisualTests
    {
        private static int checks;
        [DllImport("user32.dll")] private static extern int GetGuiResources(IntPtr process, int flag);

        private static void Check(bool value, string description)
        { checks++; if (!value) throw new InvalidOperationException("FAILED: " + description); }

        private static DesktopPetSnapshot Snapshot(DesktopPetVisualState state)
        {
            DateTime now = new DateTime(2026, 11, 30, 18, 0, 0);
            DesktopPetOverlay overlay = state == DesktopPetVisualState.Greeting ? DesktopPetOverlay.Greeting :
                state == DesktopPetVisualState.Feeding ? DesktopPetOverlay.Feeding :
                state == DesktopPetVisualState.Hungry ? DesktopPetOverlay.Hungry : DesktopPetOverlay.Normal;
            return new DesktopPetSnapshot(now,
                state == DesktopPetVisualState.Sleeping ? DesktopPetScheduleMode.Sleeping : DesktopPetScheduleMode.Working,
                overlay, false, state == DesktopPetVisualState.Hungry,
                state == DesktopPetVisualState.Greeting ? (DateTime?)now.AddMinutes(5) : null,
                state == DesktopPetVisualState.Feeding ? (DateTime?)now.AddSeconds(2) : null,
                new TimeSpan[0]);
        }

        private static void Invoke(FloatingButtonForm form, string name, object argument)
        { typeof(FloatingButtonForm).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new[] { argument }); }

        private static void Set(FloatingButtonForm form, string field, object value)
        { typeof(FloatingButtonForm).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(form, value); }

        private static long Signature(Bitmap image)
        {
            long result = 17;
            unchecked
            {
                for (int y = 0; y < image.Height; y += 3)
                    for (int x = 0; x < image.Width; x += 3) result = result * 31 + image.GetPixel(x, y).ToArgb();
            }
            return result;
        }

        private static Bitmap RenderedImage(FloatingButtonForm form)
        {
            return (Bitmap)typeof(FloatingButtonForm).GetField("rendered", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
        }

        private static void TraceStage(FloatingButtonForm form, string stage, List<string> trace)
        {
            Bitmap image = RenderedImage(form);
            bool rendering = (bool)typeof(FloatingButtonForm).GetField("rendering", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
            string line = stage + ": ClientSize=" + form.ClientSize + "; Size=" + form.Size +
                "; rendered=" + (image == null ? "null" : image.Size.ToString()) +
                "; handle=" + form.IsHandleCreated + "; visible=" + form.Visible +
                "; presenting=" + rendering + "; scale=" + form.AutoScaleDimensions;
            trace.Add(line);
            Console.WriteLine(line);
        }

        private static Size ExpectedWindowSize(FloatingButtonForm form)
        {
            using (Graphics graphics = form.CreateGraphics())
                return FloatingButtonForm.GetSizeForDpi(graphics.DpiX);
        }

        private static void CheckStableWindowSize(FloatingButtonForm form, Size expected, string stage)
        {
            Bitmap image = RenderedImage(form);
            Check(form.ClientSize == expected, stage + " client size is scaled once from the logical pet size");
            Check(form.Size == expected, stage + " borderless window equals the intended client size");
            Check(image != null && image.Size == expected, stage + " rendered image matches the window");
        }

        // Follow MentionsContext's startup order, including the deliberately early
        // hidden Handle access. Never assign ClientSize here: doing so hid the
        // original native-window resize feedback during DPI auto-scaling.
        private static void StartupLifecycleTests()
        {
            List<string> trace = new List<string>();
            using (FloatingButtonForm form = new FloatingButtonForm())
            using (ContextMenuStrip menu = new ContextMenuStrip())
            {
                form.Resize += delegate { TraceStage(form, "event Resize", trace); };
                form.ClientSizeChanged += delegate { TraceStage(form, "event ClientSizeChanged", trace); };
                form.HandleCreated += delegate { TraceStage(form, "event HandleCreated", trace); };
                form.Shown += delegate { TraceStage(form, "event Shown", trace); };
                TraceStage(form, "new form", trace);
                form.SetPetState(Snapshot(DesktopPetVisualState.Sleeping));
                TraceStage(form, "SetPetState sleeping", trace);
                form.Icon = SystemIcons.Application;
                menu.Items.Add("合成菜单");
                form.ContextMenuStrip = menu;
                TraceStage(form, "Icon and ContextMenu", trace);
                IntPtr handle = form.Handle;
                TraceStage(form, "hidden Handle access", trace);
                form.Location = new Point(40, 40);
                TraceStage(form, "saved position", trace);
                form.Show();
                TraceStage(form, "Show returned", trace);
                Application.DoEvents();
                TraceStage(form, "Show messages processed", trace);
                Size expected = ExpectedWindowSize(form);
                for (int tick = 1; tick <= 5; tick++)
                {
                    form.SetPetState(Snapshot(DesktopPetVisualState.Sleeping));
                    if (!form.Visible) form.Show();
                    form.AdvanceAnimation();
                    Application.DoEvents();
                    TraceStage(form, "timer tick " + tick, trace);
                    CheckStableWindowSize(form, expected, "timer tick " + tick);
                }
                string root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
                Bitmap image = RenderedImage(form);
                if (image != null) image.Save(Path.Combine(root, "pet-startup-lifecycle.png"), ImageFormat.Png);
                File.WriteAllLines(Path.Combine(root, "pet-startup-lifecycle.txt"), trace.ToArray());
                Check(handle != IntPtr.Zero, "hidden Handle is created in production startup order");
                Check(Math.Abs(form.ClientSize.Width * PetRenderer.CanvasHeight - form.ClientSize.Height * PetRenderer.CanvasWidth) <=
                    PetRenderer.CanvasWidth + PetRenderer.CanvasHeight, "startup preserves pet aspect ratio without a manual size reset");
                Check(image != null && image.Size == form.ClientSize, "startup image matches final client size");
                Check(form.LayeredRenderSucceeded, "production-order startup presents a layered image");
                CheckStableWindowSize(form, expected, "production-order startup");
                for (int cycle = 0; cycle < 3; cycle++)
                {
                    form.Hide();
                    form.SetPetState(Snapshot(cycle % 2 == 0 ? DesktopPetVisualState.Working : DesktopPetVisualState.Sleeping));
                    form.Show();
                    Application.DoEvents();
                    for (int frame = 0; frame < 12; frame++) form.AdvanceAnimation();
                    Application.DoEvents();
                    CheckStableWindowSize(form, expected, "hide/show and animation cycle " + cycle);
                }
                Check(FloatingButtonForm.GetSizeForDpi(96F) == new Size(260, 270), "larger default pet at 96 DPI");
                Check(FloatingButtonForm.GetSizeForDpi(144F) == new Size(390, 405), "larger default pet at 144 DPI");
            }
        }

        private static void AspectRatioTests()
        {
            foreach (DesktopPetVisualState state in new[] { DesktopPetVisualState.Working, DesktopPetVisualState.Sleeping })
            using (Bitmap reference = PetRenderer.Render(new Size(PetRenderer.CanvasWidth, PetRenderer.CanvasHeight), state, 1, null, false))
            {
                foreach (Size size in new[] { new Size(416, 216), new Size(208, 432) })
                using (Bitmap actual = PetRenderer.Render(size, state, 1, null, false))
                {
                    int left = (size.Width - reference.Width) / 2;
                    int top = (size.Height - reference.Height) / 2;
                    bool sameArtwork = true, transparentPadding = true;
                    for (int y = 0; y < size.Height; y++)
                        for (int x = 0; x < size.Width; x++)
                        {
                            if (x >= left && x < left + reference.Width && y >= top && y < top + reference.Height)
                                sameArtwork &= actual.GetPixel(x, y) == reference.GetPixel(x - left, y - top);
                            else transparentPadding &= actual.GetPixel(x, y).A == 0;
                        }
                    Check(sameArtwork, "nonuniform " + size + " canvas preserves pet proportions " + state);
                    Check(transparentPadding, "nonuniform canvas centers pet in transparent padding " + state);
                }
            }
        }

        private static void DeferredLifecycleTests()
        {
            MethodInfo recreateHandle = typeof(Control).GetMethod("RecreateHandle", BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (bool showFirst in new[] { false, true })
            using (FloatingButtonForm form = new FloatingButtonForm())
            {
                int handleCreations = 0;
                form.HandleCreated += delegate { handleCreations++; };
                form.SetPetState(Snapshot(DesktopPetVisualState.Sleeping));
                IntPtr initialHandle = form.Handle;
                if (showFirst) { form.Show(); Application.DoEvents(); }
                // The hidden case deliberately leaves the first handle's update
                // queued. Its obsolete callback must not alter the new surface.
                recreateHandle.Invoke(form, null);
                Application.DoEvents();
                string stage = (showFirst ? "visible" : "hidden") + " handle recreation";
                Check(initialHandle != IntPtr.Zero && handleCreations == 2, stage + " actually creates a replacement handle");
                Size expected = ExpectedWindowSize(form);
                CheckStableWindowSize(form, expected, stage);
                Check(form.LayeredRenderSucceeded, stage + " presents the new layered surface");
                form.Show();
                form.SetPetState(Snapshot(DesktopPetVisualState.Working));
                form.AdvanceAnimation();
                Application.DoEvents();
                CheckStableWindowSize(form, expected, stage + " after showing and animating");
            }

            foreach (bool showFirst in new[] { false, true })
            using (FloatingButtonForm form = new FloatingButtonForm())
            {
                form.SetPetState(Snapshot(DesktopPetVisualState.Sleeping));
                IntPtr initialHandle = form.Handle;
                if (showFirst)
                {
                    form.Show();
                    Application.DoEvents();
                    recreateHandle.Invoke(form, null);
                }
                bool queued = (bool)typeof(FloatingButtonForm).GetField("imageUpdateQueued", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
                Check(initialHandle != IntPtr.Zero && queued, "a render callback is pending before disposal " + showFirst);
                form.Dispose();
                Application.DoEvents();
                Check(form.IsDisposed && !form.IsHandleCreated, "pending callback cannot resurrect a disposed window " + showFirst);
                Check(RenderedImage(form) == null, "pending callback cannot retain or recreate the disposed image " + showFirst);
            }
        }

        private static void RenderTests()
        {
            foreach (int dpi in new[] { 96, 144 })
            {
                Size size = new Size(PetRenderer.CanvasWidth * dpi / 96, PetRenderer.CanvasHeight * dpi / 96);
                long previous = 0;
                foreach (DesktopPetVisualState state in Enum.GetValues(typeof(DesktopPetVisualState)))
                {
                    using (Bitmap image = PetRenderer.Render(size, state, 1, "合成预览 · 桌面小猫\n清晰圆角气泡", false))
                    {
                        Check(image.GetPixel(0, 0).A == 0, "transparent corner " + state + "/" + dpi);
                        Check(image.GetPixel(size.Width - 1, size.Height - 1).A == 0, "transparent opposite corner " + state + "/" + dpi);
                        int occupied = 0;
                        for (int y = 0; y < size.Height; y += 2)
                            for (int x = 0; x < size.Width; x += 2) if (image.GetPixel(x, y).A > 0) occupied++;
                        Check(occupied > size.Width * size.Height / 14, "pet is visibly rendered " + state + "/" + dpi);
                        long signature = Signature(image);
                        Check(signature != previous, "state-specific artwork " + state + "/" + dpi);
                        previous = signature;
                    }
                }
                using (Bitmap first = PetRenderer.Render(size, DesktopPetVisualState.Working, 1, null, false))
                using (Bitmap animated = PetRenderer.Render(size, DesktopPetVisualState.Working, 7, null, false))
                    Check(Signature(first) != Signature(animated), "breathing/tail animation " + dpi);
            }
        }

        private static void NewSceneTests()
        {
            Check(PetKeyboardLayout.Keys.Select(key => key.VirtualKey).Distinct().Count() == PetKeyboardLayout.Keys.Count,
                "keyboard caps use distinct physical key identities");
            Check(PetKeyboardLayout.Find(13) != null && PetKeyboardLayout.Find(256) != null &&
                PetKeyboardLayout.Find(13).Bounds != PetKeyboardLayout.Find(256).Bounds, "main and keypad Enter have separate positions");
            foreach (PetKeyCap cap in PetKeyboardLayout.Keys)
                Check(cap.Bounds.Left >= 0 && cap.Bounds.Top >= 0 && cap.Bounds.Right <= PetRenderer.CanvasWidth &&
                    cap.Bounds.Bottom <= PetRenderer.CanvasHeight, "key cap stays inside pet canvas " + cap.VirtualKey);
            foreach (int dpi in new[] { 96, 144 })
            {
                Size size = new Size(PetRenderer.CanvasWidth * dpi / 96, PetRenderer.CanvasHeight * dpi / 96);
                PetAnimationSnapshot still = new PetAnimationSnapshot(PetMotion.None, 1);
                using (Bitmap idle = PetRenderer.Render(size, DesktopPetVisualState.Working, 5, null, false, still,
                    new PetTypingSnapshot(true, null)))
                using (Bitmap a = PetRenderer.Render(size, DesktopPetVisualState.Working, 5, null, false, still,
                    new PetTypingSnapshot(true, new[] { 65 })))
                using (Bitmap enter = PetRenderer.Render(size, DesktopPetVisualState.Working, 5, null, false, still,
                    new PetTypingSnapshot(true, new[] { 256 })))
                {
                    Check(Signature(idle) != Signature(a), "pressing A visibly changes typing scene " + dpi);
                    Check(Signature(a) != Signature(enter), "different physical keys drive different visible positions " + dpi);
                }
                foreach (PetMotion motion in new[] { PetMotion.EnteringNest, PetMotion.LeavingNest })
                {
                    long previous = 0;
                    foreach (float progress in new[] { 0F, .25F, .5F, .75F, 1F })
                    using (Bitmap image = PetRenderer.Render(size, motion == PetMotion.EnteringNest ? DesktopPetVisualState.Sleeping : DesktopPetVisualState.Working,
                        5, null, false, new PetAnimationSnapshot(motion, progress), new PetTypingSnapshot(false, null)))
                    {
                        Check(Signature(image) != previous, "nest motion has distinct travel frames " + motion + "/" + progress + "/" + dpi);
                        Check(image.GetPixel(0, 0).A == 0 && image.GetPixel(size.Width - 1, size.Height - 1).A == 0,
                            "animated pet retains transparent outer corners " + motion + "/" + dpi);
                        previous = Signature(image);
                    }
                }
            }
        }

        private static double VisualDifference(Bitmap first, Bitmap second)
        {
            double difference = 0;
            for (int y = 0; y < first.Height; y++)
                for (int x = 0; x < first.Width; x++)
                {
                    Color a = first.GetPixel(x, y), b = second.GetPixel(x, y);
                    // Compare premultiplied color so transparent RGB does not
                    // count as a visible discontinuity on the desktop.
                    difference += Math.Abs(a.A - b.A) + Math.Abs(a.R * a.A - b.R * b.A) / 255.0 +
                        Math.Abs(a.G * a.A - b.G * b.A) / 255.0 + Math.Abs(a.B * a.A - b.B * b.A) / 255.0;
                }
            return difference / (first.Width * first.Height * 4.0 * 255);
        }

        private static void MotionBoundaryTests()
        {
            foreach (int dpi in new[] { 96, 144 })
            {
                Size size = new Size(PetRenderer.CanvasWidth * dpi / 96, PetRenderer.CanvasHeight * dpi / 96);
                foreach (PetMotion motion in new[] { PetMotion.EnteringNest, PetMotion.LeavingNest })
                    foreach (float endpoint in new[] { 0F, 1F })
                    {
                        bool sleeping = (motion == PetMotion.EnteringNest) == (endpoint == 1);
                        DesktopPetVisualState expected = sleeping ? DesktopPetVisualState.Sleeping : DesktopPetVisualState.Working;
                        DesktopPetVisualState target = motion == PetMotion.EnteringNest ? DesktopPetVisualState.Sleeping : DesktopPetVisualState.Working;
                        using (Bitmap reference = PetRenderer.Render(size, expected, 5, null, false))
                        using (Bitmap boundary = PetRenderer.Render(size, target, 5, null, false,
                            new PetAnimationSnapshot(motion, endpoint), new PetTypingSnapshot(false, null)))
                        using (Bitmap adjacent = PetRenderer.Render(size, target, 5, null, false,
                            new PetAnimationSnapshot(motion, endpoint == 0 ? .005F : .995F), new PetTypingSnapshot(false, null)))
                        {
                            Check(VisualDifference(reference, boundary) < .00001,
                                "nest endpoint meets settled pose " + motion + "/" + endpoint + "/" + dpi);
                            Check(VisualDifference(reference, adjacent) < .02,
                                "nest and cat do not pop at adjacent transition frame " + motion + "/" + endpoint + "/" + dpi);
                        }
                    }
                using (Bitmap entering = PetRenderer.Render(size, DesktopPetVisualState.Sleeping, 5, null, false,
                    new PetAnimationSnapshot(PetMotion.EnteringNest, .3F), new PetTypingSnapshot(false, null)))
                using (Bitmap leaving = PetRenderer.Render(size, DesktopPetVisualState.Working, 5, null, false,
                    new PetAnimationSnapshot(PetMotion.LeavingNest, .7F), new PetTypingSnapshot(false, null)))
                    Check(VisualDifference(entering, leaving) < .00001, "mid-motion reversal follows the same geometry " + dpi);
            }
        }

        private static void WindowTests()
        {
            using (FloatingButtonForm form = new FloatingButtonForm())
            using (ContextMenuStrip menu = new ContextMenuStrip())
            {
                bool menuRequested = false;
                menu.Items.Add("合成菜单命令", null, delegate { menuRequested = true; });
                form.ContextMenuStrip = menu;
                form.Location = new Point(40, 40);
                form.SetPetState(Snapshot(DesktopPetVisualState.Sleeping));
                form.Show();
                Application.DoEvents();
                Check(form.LayeredRenderSucceeded, "per-pixel layered presentation succeeded");
                Check(form.TopMost && !form.ShowInTaskbar && form.FormBorderStyle == FormBorderStyle.None, "desktop window style");
                bool noActivation = (bool)typeof(FloatingButtonForm).GetProperty("ShowWithoutActivation", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form, null);
                Check(noActivation, "ShowWithoutActivation preserved");
                CreateParams parameters = (CreateParams)typeof(FloatingButtonForm).GetProperty("CreateParams", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(form, null);
                Check((parameters.ExStyle & 0x08000000) != 0, "WS_EX_NOACTIVATE preserved");
                Check((parameters.ExStyle & 0x00080000) != 0, "per-pixel alpha window enabled");
                Check(!form.HitTestPet(new Point(0, 0)), "transparent corners do not capture clicks");

                int interactions = 0, opens = 0, positions = 0;
                EventHandler interaction = delegate { interactions++; };
                form.InteractRequested += interaction;
                form.OpenRequested += delegate { opens++; };
                form.PositionChanged += delegate { positions++; };
                foreach (int dpi in new[] { 96, 144 })
                {
                    form.ClientSize = new Size(PetRenderer.CanvasWidth * dpi / 96, PetRenderer.CanvasHeight * dpi / 96);
                    form.SetPetState(Snapshot(DesktopPetVisualState.Working));
                    Application.DoEvents();
                    Point hit = new Point(104 * dpi / 96, 122 * dpi / 96);
                    Check(form.HitTestPet(hit), "visible cat receives click " + dpi);
                    Invoke(form, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, hit.X, hit.Y, 0));
                    Invoke(form, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, hit.X, hit.Y, 0));
                    Check(interactions == (dpi == 96 ? 1 : 2) && opens == 0, "one routed interaction " + dpi);

                    Point origin = form.Location;
                    Point pointer = Control.MousePosition;
                    Invoke(form, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, hit.X, hit.Y, 0));
                    Set(form, "mouseOrigin", new Point(pointer.X - 32, pointer.Y - 24));
                    Invoke(form, "OnMouseMove", new MouseEventArgs(MouseButtons.Left, 1, hit.X + 32, hit.Y + 24, 0));
                    Invoke(form, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, hit.X + 32, hit.Y + 24, 0));
                    Check(form.Location == NativeMethods.ClampToWorkingArea(new Point(origin.X + 32, origin.Y + 24), form.Size), "drag is clamped without moving real pointer " + dpi);
                    Check(positions == (dpi == 96 ? 1 : 2), "drag saves position once " + dpi);
                    Check(interactions == (dpi == 96 ? 1 : 2), "drag does not trigger click " + dpi);
                }
                form.InteractRequested -= interaction;
                Invoke(form, "OnMouseDown", new MouseEventArgs(MouseButtons.Left, 1, 156, 183, 0));
                Invoke(form, "OnMouseUp", new MouseEventArgs(MouseButtons.Left, 1, 156, 183, 0));
                Check(opens == 1, "legacy OpenRequested remains usable");
                ((ToolStripMenuItem)menu.Items[0]).PerformClick();
                Check(menuRequested, "context menu preserved");

                form.ShowMessage("测试提醒\n纯合成数据", 3);
                Check(form.HitTestPet(new Point(150, 35)), "visible bubble receives interaction");
                form.ShowBubbles = false;
                Check(!form.HitTestPet(new Point(150, 35)), "disabled bubbles release click area");
                form.SetPetState(Snapshot(DesktopPetVisualState.Greeting));
                Check(form.VisualState == DesktopPetVisualState.Greeting, "snapshot controls render state");
                form.AdvanceAnimation();
                int resources = GetGuiResources(Process.GetCurrentProcess().Handle, 0);
                for (int index = 0; index < 100; index++) form.AdvanceAnimation();
                Check(GetGuiResources(Process.GetCurrentProcess().Handle, 0) <= resources + 3, "GDI resources do not grow with animation");
                form.Hide();
                form.Dispose();
                form.AdvanceAnimation();
                Check(form.IsDisposed, "animation call after disposal is harmless");
            }
        }

        private static void Preview()
        {
            string root = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            using (Bitmap sheet = new Bitmap(936, 738))
            using (Graphics g = Graphics.FromImage(sheet))
            using (Font heading = new Font("Microsoft YaHei UI", 14, FontStyle.Bold))
            using (Brush ink = new SolidBrush(Color.FromArgb(40, 68, 55)))
            {
                g.Clear(Color.FromArgb(241, 246, 242));
                string[] labels = { "办公陪伴", "窝里睡觉", "等待喂食", "挥爪问候", "开心吃饭" };
                DesktopPetVisualState[] states = { DesktopPetVisualState.Working, DesktopPetVisualState.Sleeping, DesktopPetVisualState.Hungry,
                    DesktopPetVisualState.Greeting, DesktopPetVisualState.Feeding };
                string[] messages = { "我在这里陪你办公\n点我打开 @我 · 拖动搬家", null, "肚子咕噜咕噜了…\n右键菜单可以给我喂食",
                    "喵～很高兴见到你\n再陪你 5 分钟就回窝", "啊呜～谢谢投喂！\n吃饱才有力气陪你呀" };
                for (int index = 0; index < states.Length; index++)
                {
                    int x = index % 3 * 312, y = index / 3 * 369;
                    g.DrawString(labels[index], heading, ink, x + 25, y + 6);
                    using (Bitmap image = PetRenderer.Render(new Size(312, 324), states[index], 5, messages[index], false))
                        g.DrawImageUnscaled(image, x, y + 36);
                }
                using (Font note = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold))
                    g.DrawString("原创桌面小猫\n圆润 · 绿领巾 · 米白袜子\n程序绘制 / 无外部素材", note, ink,
                        new RectangleF(650, 490, 262, 160));
                sheet.Save(Path.Combine(root, "pet-preview-144.png"), ImageFormat.Png);
            }
        }

        [STAThread]
        private static int Main()
        {
            try
            {
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                StartupLifecycleTests();
                DeferredLifecycleTests();
                RenderTests();
                NewSceneTests();
                MotionBoundaryTests();
                AspectRatioTests();
                WindowTests();
                Preview();
                Console.WriteLine("Pet visual tests passed: " + checks + " assertions; preview: build/pet-preview-144.png");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
