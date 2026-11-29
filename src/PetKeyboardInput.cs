using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WechatMentions
{
    internal interface IPetKeyboardInput : IDisposable
    {
        event Action<int, bool> KeyChanged;
        bool IsRunning { get; }
        bool Start();
        void Stop();
    }

    internal struct PetRawKeyboardEvent
    {
        internal ushort VirtualKey;
        internal ushort ScanCode;
        internal ushort Flags;
    }

    // Injected only by synthetic tests; production uses anonymous Raw Input.
    internal interface IPetKeyboardNative
    {
        bool Register(IntPtr window);
        void Unregister();
        bool TryRead(IntPtr input, out PetRawKeyboardEvent value);
    }

    // This separate message-only window receives raw key positions while the
    // typing scene is enabled. It never hooks, suppresses or synthesizes input.
    // The owner starts/stops it on the UI thread with visibility/session state.
    internal sealed class PetKeyboardInput : NativeWindow, IPetKeyboardInput
    {
        internal const int NumPadEnterKey = PetTypingState.NumberPadEnterKey;
        private const int RawInputMessage = 0x00FF;
        private const int DeviceChangeMessage = 0x00FE;
        private readonly IPetKeyboardNative native;
        private readonly bool[] pressed = new bool[NumPadEnterKey + 1];
        private bool disposed;
        public event Action<int, bool> KeyChanged;
        public bool IsRunning { get; private set; }

        internal PetKeyboardInput() : this(new Win32PetKeyboardNative()) { }
        internal PetKeyboardInput(IPetKeyboardNative native)
        {
            if (native == null) throw new ArgumentNullException("native");
            this.native = native;
        }

        public bool Start()
        {
            if (disposed) return false;
            if (IsRunning) return true;
            try
            {
                if (Handle == IntPtr.Zero)
                    CreateHandle(new CreateParams { Caption = "WechatMentions.Pet.Keyboard", Parent = new IntPtr(-3) });
                if (!native.Register(Handle))
                {
                    DestroyHandle();
                    return false;
                }
                Array.Clear(pressed, 0, pressed.Length);
                IsRunning = true;
                return true;
            }
            catch (Win32Exception) { CloseAfterFailedStart(); return false; }
            catch (InvalidOperationException) { CloseAfterFailedStart(); return false; }
        }

        public void Stop()
        {
            bool registered = IsRunning;
            IsRunning = false;
            Array.Clear(pressed, 0, pressed.Length);
            try { if (registered) native.Unregister(); }
            finally { if (Handle != IntPtr.Zero) DestroyHandle(); }
        }

        private void CloseAfterFailedStart()
        {
            IsRunning = false;
            Array.Clear(pressed, 0, pressed.Length);
            if (Handle != IntPtr.Zero) DestroyHandle();
        }

        protected override void OnHandleChange()
        {
            base.OnHandleChange();
            if (Handle == IntPtr.Zero && IsRunning)
            {
                IsRunning = false;
                Array.Clear(pressed, 0, pressed.Length);
                native.Unregister();
            }
        }

        protected override void WndProc(ref Message message)
        {
            try
            {
                if (IsRunning && message.Msg == RawInputMessage)
                {
                    PetRawKeyboardEvent input;
                    if (native.TryRead(message.LParam, out input)) AcceptRawInput(input);
                }
                else if (IsRunning && message.Msg == DeviceChangeMessage && message.WParam.ToInt64() == 2)
                    ReleasePressedKeys();
            }
            // DefWindowProc must receive WM_INPUT for foreground cleanup.
            finally { base.WndProc(ref message); }
        }

        internal void AcceptRawInput(PetRawKeyboardEvent input)
        {
            if (!IsRunning) return;
            int key = NormalizeKey(input.VirtualKey, input.ScanCode, input.Flags);
            if (!PetTypingState.IsSupportedKey(key)) return;
            bool down = (input.Flags & 1) == 0;
            // Pause has no guaranteed break event; do not latch it locally.
            if (key != 0x13)
            {
                if (pressed[key] == down) return;
                pressed[key] = down;
            }
            Action<int, bool> changed = KeyChanged;
            if (changed != null) changed(key, down);
        }

        private void ReleasePressedKeys()
        {
            for (int key = 1; key < pressed.Length; key++)
            {
                if (!pressed[key]) continue;
                pressed[key] = false;
                Action<int, bool> changed = KeyChanged;
                if (changed != null) changed(key, false);
                if (!IsRunning) break;
            }
        }

        internal static int NormalizeKey(ushort key, ushort scan, ushort flags)
        {
            if (scan == 0xFF || key == 0 || key >= 0xFF) return 0;
            bool extended = (flags & 2) != 0;
            if (key == 0x10) return scan == 0x36 ? 0xA1 : 0xA0;
            if (key == 0x11) return extended ? 0xA3 : 0xA2;
            if (key == 0x12) return extended ? 0xA5 : 0xA4;
            if (key == 0x0D && extended) return NumPadEnterKey;
            // Without E0 these scan codes belong to the numeric keypad, even
            // when NumLock/Shift made Windows report a navigation virtual key.
            if (!extended && (flags & 4) == 0)
            {
                switch (scan)
                {
                    case 0x47: return 0x67;
                    case 0x48: return 0x68;
                    case 0x49: return 0x69;
                    case 0x4B: return 0x64;
                    case 0x4C: return 0x65;
                    case 0x4D: return 0x66;
                    case 0x4F: return 0x61;
                    case 0x50: return 0x62;
                    case 0x51: return 0x63;
                    case 0x52: return 0x60;
                    case 0x53: return 0x6E;
                }
            }
            return key;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Stop();
            KeyChanged = null;
            GC.SuppressFinalize(this);
        }
    }

    internal sealed class Win32PetKeyboardNative : IPetKeyboardNative
    {
        private const uint InputSink = 0x00000100;
        private const uint DeviceNotify = 0x00002000;
        private const uint Remove = 0x00000001;
        private const uint ReadInput = 0x10000003;

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputDevice
        {
            internal ushort UsagePage;
            internal ushort Usage;
            internal uint Flags;
            internal IntPtr Target;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawInputHeader
        {
            internal uint Type;
            internal uint Size;
            internal IntPtr Device;
            internal IntPtr Message;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawKeyboard
        {
            internal ushort MakeCode;
            internal ushort Flags;
            internal ushort Reserved;
            internal ushort VirtualKey;
            internal uint Message;
            internal uint ExtraInformation;
        }

        public bool Register(IntPtr window)
        {
            return RegisterRawInputDevices(new[] { new RawInputDevice {
                UsagePage = 1, Usage = 6, Flags = InputSink | DeviceNotify, Target = window
            } }, 1, (uint)Marshal.SizeOf(typeof(RawInputDevice)));
        }

        public void Unregister()
        {
            RegisterRawInputDevices(new[] { new RawInputDevice {
                UsagePage = 1, Usage = 6, Flags = Remove, Target = IntPtr.Zero
            } }, 1, (uint)Marshal.SizeOf(typeof(RawInputDevice)));
        }

        public bool TryRead(IntPtr input, out PetRawKeyboardEvent value)
        {
            value = new PetRawKeyboardEvent();
            uint headerSize = (uint)Marshal.SizeOf(typeof(RawInputHeader));
            uint length = 0;
            if (GetRawInputData(input, ReadInput, IntPtr.Zero, ref length, headerSize) == UInt32.MaxValue ||
                length < headerSize + Marshal.SizeOf(typeof(RawKeyboard)) || length > 1024) return false;
            IntPtr buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                uint capacity = length;
                uint read = GetRawInputData(input, ReadInput, buffer, ref capacity, headerSize);
                if (read == UInt32.MaxValue || read > length || read < headerSize + Marshal.SizeOf(typeof(RawKeyboard))) return false;
                RawInputHeader header = (RawInputHeader)Marshal.PtrToStructure(buffer, typeof(RawInputHeader));
                if (header.Type != 1 || header.Size > read || header.Size < headerSize + Marshal.SizeOf(typeof(RawKeyboard))) return false;
                RawKeyboard key = (RawKeyboard)Marshal.PtrToStructure(IntPtr.Add(buffer, (int)headerSize), typeof(RawKeyboard));
                value = new PetRawKeyboardEvent { VirtualKey = key.VirtualKey, ScanCode = key.MakeCode, Flags = key.Flags };
                return true;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RegisterRawInputDevices([In] RawInputDevice[] devices, uint count, uint size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetRawInputData(IntPtr input, uint command, IntPtr data, ref uint size, uint headerSize);
    }
}
