using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class PetKeyboardTests
    {
        private static int assertions;

        private static void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new Exception("FAILED: " + message);
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                TestMomentaryState();
                TestBoundsAndClock();
                TestPhysicalKeyMapping();
                TestInputLifecycle();
                Console.WriteLine("PASS: " + assertions + " pet keyboard assertions (synthetic events and native registration only; no live keyboard collection).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
        }

        private static void TestMomentaryState()
        {
            var state = new PetTypingState();
            Check(state.Snapshot(0, true).Enabled && state.Snapshot(0, true).PressedKeys.Count == 0, "typing scene can be enabled while idle");
            state.Accept(65, true, 10);
            state.Accept(0xA0, true, 11);
            PetTypingSnapshot both = state.Snapshot(12, true);
            Check(both.IsPressed(65) && both.IsPressed(0xA0) && both.PressedKeys.Count == 2, "simultaneous letter and left shift stay distinct");
            for (int i = 0; i < 10000; i++) state.Accept(65, true, 12 + i);
            Check(state.Snapshot(20000, true).PressedKeys.Count == 2, "repeat remains constant-size current state");
            state.Accept(65, false, 20001);
            Check(state.Snapshot(20120, true).IsPressed(65), "brief release feedback remains visible before 120 ms");
            Check(!state.Snapshot(20121, true).IsPressed(65), "released key disappears at feedback deadline");
            Check(state.Snapshot(300000, true).IsPressed(0xA0), "genuine held modifier remains visible");
            Check(both.IsPressed(65) && both.PressedKeys.Count == 2, "older frame is immutable after newer events");
            Check(!state.Snapshot(300001, false).Enabled && state.Snapshot(300002, true).PressedKeys.Count == 0, "disabling clears held and feedback state before re-enable");
            state.Accept(13, false, 300003);
            Check(!state.Snapshot(300004, true).IsPressed(13), "unmatched release creates no phantom key pulse");
            state.Accept(0x13, true, 300005);
            Check(state.Snapshot(300006, true).IsPressed(0x13), "Pause without a break packet produces visible feedback");
            Check(!state.Snapshot(300125, true).IsPressed(0x13), "Pause cannot latch forever");
            state.Accept(PetTypingState.NumberPadEnterKey, true, 300126);
            state.Accept(13, true, 300127);
            Check(state.Snapshot(300128, true).PressedKeys.Count == 2, "keypad Enter and main Enter have different positions");
            state.Clear();
            Check(state.Snapshot(300129, true).PressedKeys.Count == 0, "explicit clear releases every key");
        }

        private static void TestBoundsAndClock()
        {
            var state = new PetTypingState();
            foreach (int key in new[] { Int32.MinValue, -1, 0, 255, 257, Int32.MaxValue }) state.Accept(key, true, 1);
            Check(state.Snapshot(2, true).PressedKeys.Count == 0, "unsupported and extreme key codes are ignored");
            for (int key = 1; key <= 256; key++) state.Accept(key, true, 3);
            Check(state.Snapshot(4, true).PressedKeys.Count == 255, "state storage is bounded by fixed key positions");
            Check(state.Snapshot(2, true).PressedKeys.Count == 0, "monotonic clock regression clears stale held state");
            state.Accept(65, true, 10);
            Check(state.Snapshot(-1, true).PressedKeys.Count == 0, "invalid timestamp clears transient state");
            state.Accept(66, true, Int64.MaxValue - 20);
            state.Accept(66, false, Int64.MaxValue - 10);
            Check(state.Snapshot(Int64.MaxValue - 1, true).IsPressed(66), "deadline arithmetic does not overflow");
            Check(!state.Snapshot(Int64.MaxValue, true).IsPressed(66), "saturated deadline still expires");
            var source = new List<int> { 65, 65, 256, -1, 255 };
            var snapshot = new PetTypingSnapshot(true, source);
            source.Clear();
            Check(snapshot.PressedKeys.SequenceEqual(new[] { 65, 256 }), "snapshot copies, deduplicates and validates input positions");
            Check(new PetTypingSnapshot(false, new[] { 65 }).PressedKeys.Count == 0, "disabled synthetic preview cannot expose key state");
        }

        private static void TestPhysicalKeyMapping()
        {
            Check(PetKeyboardInput.NormalizeKey(0x10, 0x2A, 0) == 0xA0, "left Shift scan code");
            Check(PetKeyboardInput.NormalizeKey(0x10, 0x36, 0) == 0xA1, "right Shift scan code");
            Check(PetKeyboardInput.NormalizeKey(0x11, 0x1D, 0) == 0xA2, "left Control scan code");
            Check(PetKeyboardInput.NormalizeKey(0x11, 0x1D, 2) == 0xA3, "right Control E0 prefix");
            Check(PetKeyboardInput.NormalizeKey(0x12, 0x38, 0) == 0xA4, "left Alt scan code");
            Check(PetKeyboardInput.NormalizeKey(0x12, 0x38, 2) == 0xA5, "right Alt E0 prefix");
            Check(PetKeyboardInput.NormalizeKey(13, 0x1C, 0) == 13, "main Enter remains standard virtual key");
            Check(PetKeyboardInput.NormalizeKey(13, 0x1C, 2) == 256, "keypad Enter preserves physical position");
            Check(PetKeyboardInput.NormalizeKey(0x26, 0x48, 0) == 0x68, "keypad eight stays keypad with NumLock off");
            Check(PetKeyboardInput.NormalizeKey(0x26, 0x48, 2) == 0x26, "dedicated Up remains navigation");
            Check(PetKeyboardInput.NormalizeKey(0x2E, 0x53, 0) == 0x6E, "keypad decimal stays keypad with NumLock off");
            Check(PetKeyboardInput.NormalizeKey(0x2E, 0x53, 2) == 0x2E, "dedicated Delete stays navigation");
            Check(PetKeyboardInput.NormalizeKey(0x13, 0x45, 4) == 0x13, "Pause E1 remains distinct");
            Check(PetKeyboardInput.NormalizeKey(0x70, 0x3B, 0) == 0x70, "F1 preserved");
            Check(PetKeyboardInput.NormalizeKey(0x5B, 0x5B, 2) == 0x5B, "Windows key preserved");
            Check(PetKeyboardInput.NormalizeKey(0xBA, 0x27, 0) == 0xBA, "OEM punctuation preserved as key position, not character");
            Check(PetKeyboardInput.NormalizeKey(0xFF, 0x2A, 0) == 0 && PetKeyboardInput.NormalizeKey(65, 0xFF, 0) == 0,
                "unmapped and overrun packets are ignored");
        }

        private static void TestInputLifecycle()
        {
            var native = new FakeNative();
            var transitions = new List<string>();
            using (var input = new PetKeyboardInput(native))
            {
                input.KeyChanged += (key, down) => transitions.Add(key + ":" + down);
                input.AcceptRawInput(Packet(65, 0x1E, false));
                Check(transitions.Count == 0 && !input.IsRunning, "disabled input ignores events without registering");
                Check(input.Start() && input.IsRunning && native.Registrations == 1, "explicit start registers fake native sink");
                Check(input.Start() && native.Registrations == 1, "repeated start does not register another receiver");
                input.AcceptRawInput(Packet(65, 0x1E, false));
                for (int i = 0; i < 1000; i++) input.AcceptRawInput(Packet(65, 0x1E, false));
                Check(transitions.Count == 1, "native repeat is edge-triggered with no growing event queue");
                input.AcceptRawInput(Packet(65, 0x1E, true));
                input.AcceptRawInput(Packet(65, 0x1E, true));
                Check(transitions.SequenceEqual(new[] { "65:True", "65:False" }), "one down and one release per physical key edge");
                input.AcceptRawInput(Packet(0xFF, 0x1E, false));
                Check(transitions.Count == 2, "fake unmapped key never reaches animation");
                input.AcceptRawInput(Packet(66, 0x30, false));
                input.Stop();
                Check(!input.IsRunning && native.Unregistrations == 1 && input.Handle == IntPtr.Zero, "stop unregisters and destroys message-only handle");
                int stoppedCount = transitions.Count;
                input.AcceptRawInput(Packet(66, 0x30, true));
                Check(transitions.Count == stoppedCount, "late packets after stop are discarded");
                Check(input.Start(), "receiver can restart after scene re-entry");
                input.AcceptRawInput(Packet(66, 0x30, false));
                Check(transitions.Count == stoppedCount + 1, "restart cleared native edge state");
                input.Stop();
                input.Stop();
                Check(native.Unregistrations == 2, "repeated stop is idempotent");
                Check(input.Start(), "receiver restarts before forced native destruction");
                input.DestroyHandle();
                Check(!input.IsRunning && native.Unregistrations == 3, "unexpected handle destruction unregisters native input");
                Check(input.Start(), "receiver can recover after handle loss");
            }
            Check(native.Unregistrations == 4, "disposing a running receiver unregisters exactly once");
            var failed = new PetKeyboardInput(new FakeNative { Succeeds = false });
            Check(!failed.Start() && !failed.IsRunning && failed.Handle == IntPtr.Zero, "registration failure leaves no live receiver/window");
            failed.Dispose();
            Check(!failed.Start(), "disposed receiver cannot be reactivated");
        }

        private static PetRawKeyboardEvent Packet(ushort key, ushort scan, bool up)
        { return new PetRawKeyboardEvent { VirtualKey = key, ScanCode = scan, Flags = (ushort)(up ? 1 : 0) }; }

        private sealed class FakeNative : IPetKeyboardNative
        {
            internal bool Succeeds = true;
            internal int Registrations;
            internal int Unregistrations;
            public bool Register(IntPtr window) { Registrations++; return Succeeds && window != IntPtr.Zero; }
            public void Unregister() { Unregistrations++; }
            public bool TryRead(IntPtr input, out PetRawKeyboardEvent value)
            { value = new PetRawKeyboardEvent(); return false; }
        }
    }
}
