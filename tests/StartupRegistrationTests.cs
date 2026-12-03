using System;
using Microsoft.Win32;

namespace WechatMentions
{
    internal static class StartupRegistrationTests
    {
        private static int assertions;
        private const string PathA = @"C:\Portable Apps\微信助手\WechatMentions.exe";
        private const string PathB = @"D:\Moved App\WechatMentions.exe";
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private sealed class MemoryStore : IStartupStore
        {
            internal string Value;
            internal StartupApprovalState Approval;
            internal bool FailRead;
            internal bool FailApproval;
            internal bool FailWrite;
            internal bool FailDelete;
            internal bool IgnoreWrite;
            internal bool IgnoreDelete;
            internal int WriteCount;
            public bool TryRead(out string command, out string error)
            { command = Value; error = FailRead ? "synthetic read error" : null; return !FailRead; }
            public bool TryReadApproval(out StartupApprovalState state, out string error)
            { state = Approval; error = FailApproval ? "synthetic approval error" : null; return !FailApproval; }
            public bool TryWrite(string command, out string error)
            {
                WriteCount++;
                error = FailWrite ? "synthetic write error" : null;
                if (!FailWrite && !IgnoreWrite) Value = command;
                return !FailWrite;
            }
            public bool TryDelete(out string error)
            {
                error = FailDelete ? "synthetic delete error" : null;
                if (!FailDelete && !IgnoreDelete) Value = null;
                return !FailDelete;
            }
        }

        public static int Main(string[] args)
        {
            try
            {
                Commands();
                TransitionsAndFailures();
                WindowsApproval();
                IsolatedRegistry();
                Console.WriteLine("PASS: " + assertions + " startup registration assertions (synthetic data; no real startup writes).");
                return 0;
            }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }

        private static void Commands()
        {
            string command = StartupManager.BuildCommand(PathA);
            Check(command == "\"C:\\Portable Apps\\微信助手\\WechatMentions.exe\" --startup", "spaces and Unicode are inside executable quotes");
            Check(StartupManager.BuildCommand(@"C:\目录 & %测试%\WechatMentions.exe") ==
                "\"C:\\目录 & %测试%\\WechatMentions.exe\" --startup", "shell metacharacters are literal in direct startup command");
            foreach (string bad in new[] { "", " ", "C:\\bad\"name.exe", "C:\\bad\rname.exe", "C:\\bad\nname.exe" })
            {
                bool rejected = false;
                try { StartupManager.BuildCommand(bad); } catch (ArgumentException) { rejected = true; }
                Check(rejected, "invalid path rejected before command construction");
            }
            MemoryStore store = new MemoryStore();
            string longPath = @"C:\" + new string('a', 242) + ".exe";
            StartupManager manager = new StartupManager(longPath, store);
            string error;
            Check(manager.StartupCommand.Length == 261, "constructed boundary command exceeds Run limit by one");
            Check(!manager.TrySetEnabled(true, out error) && error.Contains("260") && store.WriteCount == 0,
                "long command rejected without changing startup state");
            manager = new StartupManager(@"C:\" + new string('a', 241) + ".exe", store);
            Check(manager.StartupCommand.Length == 260 && manager.TrySetEnabled(true, out error), "260 character boundary command accepted");
        }

        private static void TransitionsAndFailures()
        {
            MemoryStore store = new MemoryStore();
            StartupManager manager = new StartupManager(PathA, store);
            StartupStatus status;
            bool enabled;
            string error;
            Check(manager.TryGetStatus(out status, out error) && !status.IsRegistered && !status.IsEnabled, "missing registration disabled");
            Check(manager.TrySetEnabled(true, out error) && error == null, "enable succeeds after persisted read-back");
            Check(store.Value == manager.StartupCommand && manager.TryGetEnabled(out enabled, out error) && enabled, "exact registered command enabled");
            store.Value = store.Value.ToLowerInvariant();
            Check(manager.TryGetEnabled(out enabled, out error) && enabled, "Windows path comparison ignores case");
            StartupManager moved = new StartupManager(PathB, store);
            Check(moved.TryGetStatus(out status, out error) && status.IsRegistered && !status.PointsToCurrentExecutable && !status.IsEnabled,
                "moved copy distinguishes other directory from absent startup item");
            Check(status.RegisteredCommand == store.Value && status.Description.Contains("另一程序目录"), "stale path retained for explanation");
            Check(moved.TrySetEnabled(true, out error) && store.Value == moved.StartupCommand, "explicit re-enable replaces old portable path");
            store.FailWrite = true;
            Check(!manager.TrySetEnabled(true, out error) && error == "synthetic write error" && store.Value == moved.StartupCommand,
                "write failure preserves prior directory registration");
            store.FailWrite = false;
            store.FailDelete = true;
            Check(!manager.TrySetEnabled(false, out error) && error == "synthetic delete error" && store.Value == moved.StartupCommand,
                "delete failure preserves registration");
            store.FailDelete = false;
            store.FailRead = true;
            Check(!manager.TryGetEnabled(out enabled, out error) && !enabled && error == "synthetic read error", "read failure never reports enabled");
            Check(!manager.TrySetEnabled(true, out error) && error.Contains("无法确认") && store.Value == manager.StartupCommand,
                "successful write with failed verification does not report success");
            store.FailRead = false;
            store.IgnoreDelete = true;
            Check(!manager.TrySetEnabled(false, out error) && store.Value != null, "ignored deletion detected by read-back");
            store.IgnoreDelete = false;
            Check(manager.TrySetEnabled(false, out error) && store.Value == null, "disable removes prior registration");
            Check(manager.TrySetEnabled(false, out error), "disable absent item is idempotent");
            store.IgnoreWrite = true;
            Check(!manager.TrySetEnabled(true, out error) && store.Value == null, "ignored write detected by read-back");
            store.IgnoreWrite = false;
            Check(manager.TrySetEnabled(true, out error), "enable can retry after errors");
        }

        private static void WindowsApproval()
        {
            MemoryStore store = new MemoryStore { Approval = StartupApprovalState.Disabled };
            StartupManager manager = new StartupManager(PathA, store);
            StartupStatus status;
            string error;
            Check(!manager.TrySetEnabled(true, out error) && error.Contains("任务管理器"), "Windows-disabled entry returns actionable information");
            Check(store.Value == manager.StartupCommand && store.Approval == StartupApprovalState.Disabled,
                "registration added but Windows choice never overwritten");
            Check(manager.TryGetStatus(out status, out error) && status.IsRegistered && status.PointsToCurrentExecutable && !status.IsEnabled,
                "Windows-disabled item remains explicitly registered but unchecked");
            store.Approval = StartupApprovalState.Enabled;
            Check(manager.TryGetStatus(out status, out error) && status.IsEnabled, "external Windows enable reflected on next read");
            store.Approval = StartupApprovalState.Unknown;
            Check(!manager.TrySetEnabled(true, out error) && error.Contains("无法确认"), "unknown OS approval not silently treated as enabled");
            store.FailApproval = true;
            bool enabled;
            Check(!manager.TryGetEnabled(out enabled, out error) && !enabled, "approval read failure not treated as enabled");
            Check(manager.TrySetEnabled(false, out error) && store.Value == null, "disable works even when OS approval cannot be read");
            Check(RegistryStartupStore.DecodeApproval(null) == StartupApprovalState.NotConfigured, "absent OS approval allows normal new registration");
            byte[] enabledBytes = ApprovalBytes(2);
            byte[] disabledBytes = ApprovalBytes(3);
            disabledBytes[4] = 99;
            Check(RegistryStartupStore.DecodeApproval(enabledBytes) == StartupApprovalState.Enabled, "known enabled approval decoded");
            Check(RegistryStartupStore.DecodeApproval(disabledBytes) == StartupApprovalState.Disabled, "known disabled approval with timestamp decoded");
            foreach (object malformed in new object[] { new byte[0], new byte[] { 2 }, new byte[13], "enabled", 2, ApprovalBytes(999) })
                Check(RegistryStartupStore.DecodeApproval(malformed) == StartupApprovalState.Unknown, "unknown approval formats remain unknown");
        }

        private static byte[] ApprovalBytes(uint state)
        {
            byte[] result = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes(state), 0, result, 0, 4);
            return result;
        }

        private static void IsolatedRegistry()
        {
            string testPath = @"Software\WechatMentions.Tests\Startup-" + Guid.NewGuid().ToString("N");
            // Deliberately not any Windows Run or StartupApproved path. All real
            // registry operations below stay inside this unique synthetic tree.
            try
            {
                using (RegistryKey root = Registry.CurrentUser.CreateSubKey(testPath))
                {
                    RegistryStartupStore store = new RegistryStartupStore(root, "Entries", "Approval", "SyntheticApp");
                    StartupManager manager = new StartupManager(PathA, store);
                    StartupStatus status;
                    string error;
                    Check(manager.TryGetStatus(out status, out error) && !status.IsRegistered, "missing registry key handled");
                    Check(manager.TrySetEnabled(true, out error), "real registry string write/read round-trip");
                    using (RegistryKey key = root.OpenSubKey("Entries", true))
                    {
                        Check(key.GetValueKind("SyntheticApp") == RegistryValueKind.String, "startup command stored as REG_SZ");
                        Check((string)key.GetValue("SyntheticApp") == manager.StartupCommand, "full quoted command survives registry round-trip");
                        key.SetValue("OtherApp", "preserve me", RegistryValueKind.String);
                    }
                    byte[] disabled = ApprovalBytes(3);
                    using (RegistryKey key = root.CreateSubKey("Approval")) key.SetValue("SyntheticApp", disabled, RegistryValueKind.Binary);
                    Check(manager.TryGetStatus(out status, out error) && status.WindowsApproval == StartupApprovalState.Disabled && !status.IsEnabled,
                        "real approval read observes Windows disabled state");
                    Check(!manager.TrySetEnabled(true, out error), "disabled registry approval prevents success claim");
                    using (RegistryKey key = root.OpenSubKey("Approval"))
                        Check(BitConverter.ToUInt32((byte[])key.GetValue("SyntheticApp"), 0) == 3, "enable never mutates OS approval bytes");
                    Check(manager.TrySetEnabled(false, out error), "real registry removes only owned value");
                    using (RegistryKey key = root.OpenSubKey("Entries", true))
                    {
                        Check(key.GetValue("SyntheticApp") == null && (string)key.GetValue("OtherApp") == "preserve me", "unrelated values retained");
                        key.SetValue("SyntheticApp", 42, RegistryValueKind.DWord);
                    }
                    Check(!manager.TryGetStatus(out status, out error) && error.Contains("格式"), "non-string Run value is an explicit error");
                    Check(manager.TrySetEnabled(false, out error), "malformed owned value can still be removed");
                    using (RegistryKey key = root.OpenSubKey("Approval", true)) key.SetValue("SyntheticApp", new byte[] { 2 }, RegistryValueKind.Binary);
                    Check(!manager.TrySetEnabled(true, out error) && error.Contains("无法确认"), "malformed approval fails closed");
                }
                using (RegistryKey readOnly = Registry.CurrentUser.OpenSubKey(testPath, false))
                {
                    RegistryStartupStore store = new RegistryStartupStore(readOnly, "Missing", "Approval", "SyntheticApp");
                    string error;
                    Check(!store.TryWrite("synthetic command", out error) && !String.IsNullOrEmpty(error), "actual registry write access error surfaced");
                }
                RegistryKey disposed = Registry.CurrentUser.OpenSubKey(testPath);
                disposed.Dispose();
                RegistryStartupStore unavailable = new RegistryStartupStore(disposed, "Entries", "Approval", "SyntheticApp");
                string command, unavailableError;
                Check(!unavailable.TryRead(out command, out unavailableError), "unavailable registry read is contained");
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(testPath, false); }
            using (RegistryKey remaining = Registry.CurrentUser.OpenSubKey(testPath)) Check(remaining == null, "synthetic registry tree cleaned up");
        }
    }
}
