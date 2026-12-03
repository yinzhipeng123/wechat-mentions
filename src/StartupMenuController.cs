using System;
using System.Windows.Forms;

namespace WechatMentions
{
    // The check mark follows the actual registry result, including external
    // changes in Windows Settings. A partial state remains removable in-app.
    internal sealed class StartupMenuController
    {
        private readonly StartupManager manager;
        private readonly Action<string> showError;
        internal ToolStripMenuItem Item { get; private set; }

        internal StartupMenuController(StartupManager manager, Action<string> showError)
        {
            if (manager == null) throw new ArgumentNullException("manager");
            if (showError == null) throw new ArgumentNullException("showError");
            this.manager = manager;
            this.showError = showError;
            Item = new ToolStripMenuItem("开机自启动") {
                AccessibleName = "开机自启动", CheckOnClick = false
            };
            Item.Click += delegate {
                bool requested = !Item.Checked;
                string error;
                bool saved = manager.TrySetEnabled(requested, out error);
                Refresh();
                if (!saved) showError(error ?? "无法修改 Windows 开机自启动设置。");
            };
            Refresh();
        }

        internal void Refresh()
        {
            StartupStatus status;
            string error;
            bool readable = manager.TryGetStatus(out status, out error);
            Item.Enabled = readable;
            Item.Text = "开机自启动";
            if (!readable)
            {
                Item.CheckState = CheckState.Indeterminate;
                Item.Text += "（状态读取失败）";
                Item.ToolTipText = "无法读取 Windows 启动项：" + error;
            }
            else
            {
                Item.CheckState = status.IsEnabled ? CheckState.Checked :
                    status.IsRegistered ? CheckState.Indeterminate : CheckState.Unchecked;
                Item.ToolTipText = status.Description;
                if (status.IsRegistered && !status.IsEnabled)
                {
                    if (status.WindowsApproval == StartupApprovalState.Disabled) Item.Text += "（Windows 已禁用）";
                    else if (status.WindowsApproval == StartupApprovalState.Unknown) Item.Text += "（请在 Windows 中核实）";
                    else Item.Text += "（指向其他目录）";
                    Item.ToolTipText += " 点击可移除已有启动项；再次点击可登记当前程序目录。";
                }
            }
            Item.AccessibleDescription = Item.ToolTipText;
        }
    }
}
