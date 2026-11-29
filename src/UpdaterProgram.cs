using System;
using System.Windows.Forms;

namespace WechatMentions
{
    internal static class UpdaterProgram
    {
        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            return UpdateInstaller.RunHelper(args);
        }
    }
}
