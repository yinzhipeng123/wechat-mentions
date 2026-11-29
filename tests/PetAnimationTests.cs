using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WechatMentions
{
    internal static class PetAnimationTests
    {
        private static int checks;
        private static void Check(bool value, string message)
        { checks++; if (!value) throw new Exception(message); }

        private sealed class Keyboard : IPetKeyboardInput
        {
            public event Action<int, bool> KeyChanged;
            public bool IsRunning { get; private set; }
            internal int Starts;
            internal bool Disposed;
            internal bool Fail;
            private readonly HashSet<int> held = new HashSet<int>();
            public bool Start() { Starts++; IsRunning = !Fail; return IsRunning; }
            public void Stop() { IsRunning = false; held.Clear(); }
            public void Dispose() { Stop(); Disposed = true; }
            internal void Emit(int key, bool down)
            {
                if (down && !held.Add(key)) return;
                if (!down) held.Remove(key);
                if (KeyChanged != null) KeyChanged(key, down);
            }
        }

        private static DesktopPetSnapshot State(DesktopPetVisualState state)
        {
            return new DesktopPetSnapshot(new DateTime(2026, 11, 30, 10, 0, 0),
                state == DesktopPetVisualState.Sleeping ? DesktopPetScheduleMode.Sleeping : DesktopPetScheduleMode.Working,
                state == DesktopPetVisualState.Greeting ? DesktopPetOverlay.Greeting :
                state == DesktopPetVisualState.Feeding ? DesktopPetOverlay.Feeding : DesktopPetOverlay.Normal,
                false, false, null, null, new TimeSpan[0]);
        }

        private static void MotionTests()
        {
            PetAnimation motion = new PetAnimation();
            motion.SetTarget(DesktopPetVisualState.Sleeping, 1000, true);
            Check(motion.Snapshot(1000).Motion == PetMotion.None, "startup shows current schedule without replaying a journey");
            motion.SetTarget(DesktopPetVisualState.Greeting, 2000, true);
            Check(motion.Snapshot(2000).Motion == PetMotion.LeavingNest, "click wake begins leaving nest");
            Check(Math.Abs(motion.Snapshot(2900).Progress - .5F) < .001, "animation duration uses elapsed time");
            motion.SetTarget(DesktopPetVisualState.Greeting, 3000, true);
            Check(motion.Snapshot(3000).Progress > .5F, "repeated scheduler ticks do not restart motion");
            motion.SetTarget(DesktopPetVisualState.Sleeping, 3000, true);
            Check(motion.Snapshot(3000).Motion == PetMotion.EnteringNest &&
                Math.Abs(motion.Snapshot(3000).Progress - (1 - 1000 / 1800F)) < .002, "interrupted wake reverses from current progress");
            Check(motion.Snapshot(5000).Motion == PetMotion.None, "return journey settles to sleep");
            motion.SetTarget(DesktopPetVisualState.Working, 6000, false);
            Check(motion.Snapshot(6000).Motion == PetMotion.None, "hidden schedule changes settle without old animation");
            motion.SetTarget(DesktopPetVisualState.Hungry, 6100, true);
            Check(motion.Snapshot(6100).Motion == PetMotion.None, "awake overlays do not trigger nest journeys");
            motion.SetTarget(DesktopPetVisualState.Sleeping, 6200, true);
            Check(motion.Snapshot(6100).Progress == 0, "backwards presentation time cannot produce negative animation");
            motion.Reset(DesktopPetVisualState.Sleeping);
            Check(motion.Snapshot(7000).Motion == PetMotion.None, "reset clears motion");
        }

        private static void Invoke(FloatingButtonForm form, string method, object argument)
        {
            QueueEvent(form, method, argument);
            Application.DoEvents();
        }

        private static void QueueEvent(FloatingButtonForm form, string method, object argument)
        {
            typeof(FloatingButtonForm).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(form, new[] { (object)null, argument });
        }

        private static void LifecycleTests()
        {
            long now = 1000;
            Keyboard keyboard = new Keyboard();
            using (FloatingButtonForm form = new FloatingButtonForm(keyboard, () => now))
            {
                form.Location = new Point(24, 24);
                form.SetPetState(State(DesktopPetVisualState.Working));
                form.Show(); Application.DoEvents();
                Check(keyboard.Starts == 0, "default companion scene never starts keyboard reception");
                form.Scene = PetScene.Typing;
                Check(keyboard.IsRunning && keyboard.Starts == 1, "explicit visible typing scene starts input");
                keyboard.Emit(65, true);
                Check(form.Typing.IsPressed(65), "physical key appears in rendered snapshot");
                now += 200; form.AdvanceAnimation();
                Check(form.Typing.IsPressed(65), "held key remains pressed");
                keyboard.Emit(65, false);
                now += 200; form.AdvanceAnimation();
                Check(!form.Typing.IsPressed(65), "released key feedback expires");
                keyboard.Emit(66, true);
                form.SetPetState(State(DesktopPetVisualState.Sleeping));
                Check(!keyboard.IsRunning && !form.Typing.PressedKeys.Any(), "sleep immediately stops and clears input");
                Check(form.Motion.Motion == PetMotion.EnteringNest, "awake to sleep animates entering nest");
                now += 2000; form.AdvanceAnimation();
                Check(!keyboard.IsRunning && form.Motion.Motion == PetMotion.None, "sleep after arrival stays input-free");
                form.SetPetState(State(DesktopPetVisualState.Greeting));
                Check(form.Motion.Motion == PetMotion.LeavingNest && !keyboard.IsRunning, "wake animates before enabling typing");
                now += 2000; form.AdvanceAnimation();
                Check(keyboard.IsRunning, "typing resumes after wake animation");
                keyboard.Emit(67, true);
                form.Hide();
                Check(!keyboard.IsRunning && !form.Typing.PressedKeys.Any(), "hiding clears held keys and unregisters input");
                form.Show(); Application.DoEvents();
                Check(keyboard.IsRunning && !form.Typing.PressedKeys.Any(), "showing resumes with empty key state");
                keyboard.Emit(68, true);
                Invoke(form, "OnSessionSwitch", new SessionSwitchEventArgs(SessionSwitchReason.SessionLock));
                Check(!keyboard.IsRunning && !form.Typing.PressedKeys.Any(), "locking session stops and clears input");
                keyboard.Emit(69, true);
                Check(!form.Typing.IsPressed(69), "late input during lock is ignored");
                Invoke(form, "OnSessionSwitch", new SessionSwitchEventArgs(SessionSwitchReason.SessionUnlock));
                Check(keyboard.IsRunning, "unlock resumes explicit typing scene");
                Invoke(form, "OnPowerModeChanged", new PowerModeChangedEventArgs(PowerModes.Suspend));
                Check(!keyboard.IsRunning, "suspend stops keyboard reception");
                Invoke(form, "OnPowerModeChanged", new PowerModeChangedEventArgs(PowerModes.Resume));
                Check(keyboard.IsRunning, "resume restarts reception only in eligible scene");
                keyboard.Emit(70, true);
                int starts = keyboard.Starts;
                QueueEvent(form, "OnSessionSwitch", new SessionSwitchEventArgs(SessionSwitchReason.SessionLock));
                QueueEvent(form, "OnSessionSwitch", new SessionSwitchEventArgs(SessionSwitchReason.SessionUnlock));
                Application.DoEvents();
                Check(keyboard.IsRunning && keyboard.Starts > starts && !form.Typing.PressedKeys.Any(),
                    "batched lock and unlock restart the source and clear prior held keys");
                keyboard.Emit(70, true);
                Check(form.Typing.IsPressed(70), "same key works after batched lock and unlock without an intervening key up");
                starts = keyboard.Starts;
                QueueEvent(form, "OnPowerModeChanged", new PowerModeChangedEventArgs(PowerModes.Suspend));
                QueueEvent(form, "OnPowerModeChanged", new PowerModeChangedEventArgs(PowerModes.Resume));
                Application.DoEvents();
                Check(keyboard.IsRunning && keyboard.Starts > starts && !form.Typing.PressedKeys.Any(),
                    "batched suspend and resume discard native held-key state");
                keyboard.Emit(70, true);
                Check(form.Typing.IsPressed(70), "same key works after batched suspend and resume");
                starts = keyboard.Starts;
                typeof(Control).GetMethod("RecreateHandle", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, null);
                Application.DoEvents();
                Check(keyboard.IsRunning && keyboard.Starts > starts && !form.Typing.PressedKeys.Any(),
                    "handle recreation restarts input without retaining keys");
                keyboard.Emit(70, true);
                Check(form.Typing.IsPressed(70), "same key works after handle recreation");
                EventHandler refreshSchedule = delegate { form.SetPetState(State(DesktopPetVisualState.Sleeping)); };
                form.RefreshStateRequested += refreshSchedule;
                Invoke(form, "OnPowerModeChanged", new PowerModeChangedEventArgs(PowerModes.Resume));
                Check(!keyboard.IsRunning && !form.Typing.PressedKeys.Any(),
                    "resume refreshes a changed work schedule before receiving keys");
                form.RefreshStateRequested -= refreshSchedule;
                form.SetPetState(State(DesktopPetVisualState.Working));
                now += 2000; form.AdvanceAnimation();
                form.Enabled = false;
                Check(!keyboard.IsRunning, "shutdown disabling form stops input before background cleanup");
                form.Enabled = true;
                form.Scene = PetScene.Companion;
                Check(!keyboard.IsRunning && !form.Typing.Enabled, "scene toggle stops input and removes keyboard rendering");
            }
            Check(keyboard.Disposed, "window disposal releases input source");
            Keyboard failed = new Keyboard { Fail = true };
            using (FloatingButtonForm form = new FloatingButtonForm(failed, () => now))
            {
                form.SetPetState(State(DesktopPetVisualState.Working));
                form.Scene = PetScene.Typing;
                form.Show(); Application.DoEvents();
                for (int i = 0; i < 5; i++) form.AdvanceAnimation();
                Check(failed.Starts == 1 && !failed.IsRunning, "registration failure does not retry every frame");
            }
        }

        [STAThread]
        private static int Main()
        {
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                MotionTests(); LifecycleTests();
                Console.WriteLine("PASS: " + checks + " pet animation/input lifecycle assertions; synthetic keyboard only.");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
