using System;
using System.IO;
using Microsoft.Win32;

namespace WechatMentions
{
    internal enum StartupApprovalState { NotConfigured, Enabled, Disabled, Unknown }

    internal sealed class StartupStatus
    {
        internal string RegisteredCommand { get; set; }
        internal bool PointsToCurrentExecutable { get; set; }
        internal StartupApprovalState WindowsApproval { get; set; }
        internal bool IsRegistered { get { return RegisteredCommand != null; } }
        internal bool IsEnabled { get { return PointsToCurrentExecutable &&
            (WindowsApproval == StartupApprovalState.NotConfigured || WindowsApproval == StartupApprovalState.Enabled); } }
        internal string Description
        {
            get
            {
                if (!IsRegistered) return "尚未登记开机自启动。勾选后，登录 Windows 时自动驻留托盘。";
                if (WindowsApproval == StartupApprovalState.Disabled)
                    return "启动项已登记，但已被 Windows 禁用。请在任务管理器的“启动应用”或 Windows 设置的“应用 > 启动”中启用 WechatMentions。";
                if (WindowsApproval == StartupApprovalState.Unknown)
                    return "启动项已登记，但无法确认 Windows 的启动许可。请在任务管理器的“启动应用”中检查 WechatMentions。";
                if (!PointsToCurrentExecutable)
                    return "启动项目前指向另一程序目录。先移除已有启动项，再开启可登记当前程序目录。";
                return "已为当前程序登记开机自启动。登录 Windows 后自动驻留托盘；取消勾选可关闭。";
            }
        }
    }

    internal interface IStartupStore
    {
        bool TryRead(out string command, out string error);
        bool TryReadApproval(out StartupApprovalState state, out string error);
        bool TryWrite(string command, out string error);
        bool TryDelete(out string error);
    }

    internal sealed class RegistryStartupStore : IStartupStore
    {
        internal const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        internal const string ApprovalKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        internal const string ValueName = "WechatMentions";
        private readonly RegistryKey root;
        private readonly string runPath;
        private readonly string approvalPath;
        private readonly string valueName;

        internal RegistryStartupStore() : this(Registry.CurrentUser, RunKeyPath, ApprovalKeyPath, ValueName) { }

        // Tests inject a unique, non-startup HKCU subtree. This class never owns
        // or disposes the supplied root, and never writes the approval key.
        internal RegistryStartupStore(RegistryKey root, string runPath, string approvalPath, string valueName)
        {
            if (root == null) throw new ArgumentNullException("root");
            if (String.IsNullOrWhiteSpace(runPath)) throw new ArgumentException("runPath");
            if (String.IsNullOrWhiteSpace(approvalPath)) throw new ArgumentException("approvalPath");
            if (String.IsNullOrWhiteSpace(valueName)) throw new ArgumentException("valueName");
            this.root = root;
            this.runPath = runPath;
            this.approvalPath = approvalPath;
            this.valueName = valueName;
        }

        public bool TryRead(out string command, out string error)
        {
            command = null;
            error = null;
            try
            {
                using (RegistryKey key = root.OpenSubKey(runPath, false))
                {
                    if (key == null) return true;
                    object value = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (value == null) return true;
                    if (key.GetValueKind(valueName) != RegistryValueKind.String || !(value is string))
                    { error = "Windows 启动项格式无法识别；可重新登记当前程序或清除启动项。"; return false; }
                    command = (string)value;
                    return true;
                }
            }
            catch (Exception exception) { error = exception.Message; return false; }
        }

        public bool TryReadApproval(out StartupApprovalState state, out string error)
        {
            state = StartupApprovalState.Unknown;
            error = null;
            try
            {
                using (RegistryKey key = root.OpenSubKey(approvalPath, false))
                {
                    object value = key == null ? null : key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    state = DecodeApproval(value);
                    return true;
                }
            }
            catch (Exception exception) { error = exception.Message; return false; }
        }

        internal static StartupApprovalState DecodeApproval(object value)
        {
            if (value == null) return StartupApprovalState.NotConfigured;
            // StartupApproved is an OS-owned, undocumented format. Only recognize
            // the common 12-byte enabled/disabled values; never overwrite it, and
            // don't claim success for future or malformed formats.
            byte[] bytes = value as byte[];
            if (bytes == null || bytes.Length != 12) return StartupApprovalState.Unknown;
            uint state = BitConverter.ToUInt32(bytes, 0);
            if (state == 2) return StartupApprovalState.Enabled;
            if (state == 3) return StartupApprovalState.Disabled;
            return StartupApprovalState.Unknown;
        }

        public bool TryWrite(string command, out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = root.CreateSubKey(runPath, true))
                {
                    if (key == null) { error = "无法打开当前用户的 Windows 启动项。"; return false; }
                    key.SetValue(valueName, command, RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception exception) { error = exception.Message; return false; }
        }

        public bool TryDelete(out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = root.OpenSubKey(runPath, true))
                {
                    if (key == null) return true;
                    key.DeleteValue(valueName, false);
                    return true;
                }
            }
            catch (Exception exception) { error = exception.Message; return false; }
        }
    }

    internal sealed class StartupManager
    {
        internal const string StartupArgument = "--startup";
        internal const int StartupCommandLimit = 260;
        private readonly string executablePath;
        private readonly string startupCommand;
        private readonly IStartupStore store;

        internal StartupManager(string executablePath) : this(executablePath, new RegistryStartupStore()) { }

        internal StartupManager(string executablePath, IStartupStore store)
        {
            if (String.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("启动程序路径不能为空。", "executablePath");
            if (store == null) throw new ArgumentNullException("store");
            this.executablePath = Path.GetFullPath(executablePath);
            this.startupCommand = BuildCommand(this.executablePath);
            this.store = store;
        }

        internal string ExecutablePath { get { return executablePath; } }
        internal string StartupCommand { get { return startupCommand; } }

        internal bool TryGetStatus(out StartupStatus status, out string error)
        {
            status = new StartupStatus();
            string command;
            if (!store.TryRead(out command, out error)) return false;
            status.RegisteredCommand = command;
            status.PointsToCurrentExecutable = String.Equals(command, startupCommand, StringComparison.OrdinalIgnoreCase);
            StartupApprovalState approval;
            if (!store.TryReadApproval(out approval, out error))
            { status.WindowsApproval = StartupApprovalState.Unknown; return false; }
            status.WindowsApproval = approval;
            return true;
        }

        internal bool TryGetEnabled(out bool enabled, out string error)
        {
            StartupStatus status;
            bool success = TryGetStatus(out status, out error);
            enabled = success && status.IsEnabled;
            return success;
        }

        internal bool TrySetEnabled(bool enabled, out string error)
        {
            if (enabled)
            {
                if (startupCommand.Length > StartupCommandLimit)
                {
                    error = "程序路径过长，Windows 登录启动项最多支持 260 个字符。请将程序解压到较短的目录后重试。";
                    return false;
                }
                if (!store.TryWrite(startupCommand, out error)) return false;
                StartupStatus status;
                if (!TryGetStatus(out status, out error))
                { error = "启动项已写入，但无法确认是否生效：" + error; return false; }
                if (!status.IsEnabled) { error = status.Description; return false; }
                return true;
            }
            if (!store.TryDelete(out error)) return false;
            string command;
            if (!store.TryRead(out command, out error))
            { error = "已尝试移除启动项，但无法确认结果：" + error; return false; }
            if (command != null) { error = "启动项仍然存在，请重新尝试关闭。"; return false; }
            return true;
        }

        internal static string BuildCommand(string executablePath)
        {
            if (String.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("启动程序路径不能为空。", "executablePath");
            // Quotes/newlines cannot be part of a Windows executable filename.
            if (executablePath.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0)
                throw new ArgumentException("启动程序路径包含无效字符。", "executablePath");
            return "\"" + Path.GetFullPath(executablePath) + "\" " + StartupArgument;
        }
    }
}
