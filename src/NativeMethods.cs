using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class NativeMethods
    {
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);

        public static Point ClampToWorkingArea(Point point, Size size)
        {
            Rectangle area = Screen.FromRectangle(new Rectangle(point, size)).WorkingArea;
            return DisplayPolicy.Clamp(point, size, area);
        }
    }
}
