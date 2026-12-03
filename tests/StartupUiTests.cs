using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // These checks use only synthetic events and a plain HistoryForm. They never
    // instantiate MentionsContext, load preferences, register startup, or read WeChat.
    internal static class StartupUiTests
    {
        private static int assertions;

        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private static void PumpUntil(Func<bool> completed, string message)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            while (!completed() && deadline.ElapsedMilliseconds < 5000)
            { Application.DoEvents(); Thread.Sleep(1); }
            Check(completed(), message);
        }

        [STAThread]
        public static int Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            int result = 0;
            // Use the real hidden ApplicationContext message loop, matching the
            // product. Repeated top-level DoEvents alone tears down its temporary
            // loop and can uninstall the WinForms synchronization context.
            using (ApplicationContext context = new ApplicationContext())
            using (System.Windows.Forms.Timer start = new System.Windows.Forms.Timer { Interval = 1 })
            {
                start.Tick += delegate {
                    start.Stop();
                    try
                    {
                        TestArguments();
                        TestDuplicateLaunch();
                        TestMenu();
                        TestHiddenPanel();
                        TestManualPanel();
                        Console.WriteLine("PASS: " + assertions + " startup UI assertions (synthetic data only).");
                    }
                    catch (Exception error) { Console.Error.WriteLine(error); result = 1; }
                    finally { context.ExitThread(); }
                };
                start.Start();
                Application.Run(context);
            }
            return result;
        }

        private static void TestArguments()
        {
            Check(!Program.IsStartupLaunch(null), "null arguments mean manual launch");
            Check(!Program.IsStartupLaunch(new string[0]), "empty arguments mean manual launch");
            Check(Program.IsStartupLaunch(new[] { "--startup" }), "startup flag is recognized");
            Check(Program.IsStartupLaunch(new[] { null, "--other", "--STARTUP" }), "flag is case insensitive and tolerates unrelated arguments");
            Check(!Program.IsStartupLaunch(new[] { "--startup=false", "prefix--startup", " --startup" }), "only a whole flag triggers hidden launch");
        }

        private static void TestDuplicateLaunch()
        {
            string scope = "SyntheticStartupUi-" + Guid.NewGuid().ToString("N");
            using (EventWaitHandle wake = new EventWaitHandle(false, EventResetMode.AutoReset,
                @"Local\WechatMentions.Open." + scope))
            {
                Check(Program.NotifyExistingInstance(true, scope), "duplicate startup is handled silently");
                Check(!wake.WaitOne(0), "duplicate startup never activates existing window");
                Check(Program.NotifyExistingInstance(false, scope), "manual launch finds existing wake event");
                Check(wake.WaitOne(0), "manual launch wakes existing window");
                Check(!wake.WaitOne(0), "manual launch sends one activation");
            }
            Check(Program.NotifyExistingInstance(true, scope), "startup also exits silently while first process creates wake event");
            Check(!Program.NotifyExistingInstance(false, scope), "manual launch reports unavailable wake event after bounded retry");
        }

        private sealed class MemoryStore : IStartupStore
        {
            internal string Value;
            internal StartupApprovalState Approval;
            internal bool FailRead;
            internal bool FailWrite;
            internal bool FailDelete;
            internal int Writes;
            public bool TryRead(out string command, out string error)
            { command = Value; error = FailRead ? "synthetic read error" : null; return !FailRead; }
            public bool TryReadApproval(out StartupApprovalState state, out string error)
            { state = Approval; error = null; return true; }
            public bool TryWrite(string command, out string error)
            { Writes++; error = FailWrite ? "synthetic write error" : null; if (!FailWrite) Value = command; return !FailWrite; }
            public bool TryDelete(out string error)
            { error = FailDelete ? "synthetic delete error" : null; if (!FailDelete) Value = null; return !FailDelete; }
        }

        private static void TestMenu()
        {
            MemoryStore store = new MemoryStore();
            StartupManager manager = new StartupManager(@"C:\Synthetic Startup UI\WechatMentions.exe", store);
            System.Collections.Generic.List<string> errors = new System.Collections.Generic.List<string>();
            StartupMenuController controller = new StartupMenuController(manager, errors.Add);
            using (ToolStripMenuItem item = controller.Item)
            {
                Check(item.Enabled && item.CheckState == CheckState.Unchecked && store.Writes == 0, "menu initialization reads state without enabling startup");
                item.PerformClick();
                Check(item.CheckState == CheckState.Checked && store.Value == manager.StartupCommand && errors.Count == 0,
                    "enable click registers current path and shows checked after verification");
                item.PerformClick();
                Check(item.CheckState == CheckState.Unchecked && store.Value == null, "disable click removes registration");
                store.FailWrite = true;
                item.PerformClick();
                Check(item.CheckState == CheckState.Unchecked && store.Value == null && errors.Last() == "synthetic write error",
                    "failed enable preserves actual unchecked state and reports error");
                store.FailWrite = false;
                item.PerformClick();
                store.FailDelete = true;
                item.PerformClick();
                Check(item.CheckState == CheckState.Checked && store.Value == manager.StartupCommand && errors.Last() == "synthetic delete error",
                    "failed disable preserves actual checked state and reports error");
                store.FailDelete = false;

                store.Approval = StartupApprovalState.Disabled;
                controller.Refresh();
                Check(item.Enabled && item.CheckState == CheckState.Indeterminate && item.Text.Contains("Windows 已禁用"),
                    "externally disabled startup displays partial state with explanation");
                item.PerformClick();
                Check(store.Value == null && item.CheckState == CheckState.Unchecked, "partial Windows-disabled registration can be removed");
                item.PerformClick();
                Check(store.Value == manager.StartupCommand && item.CheckState == CheckState.Indeterminate && errors.Last().Contains("Windows"),
                    "registering while Windows blocks startup does not claim enabled success");
                store.Approval = StartupApprovalState.Enabled;
                controller.Refresh();
                Check(item.CheckState == CheckState.Checked && item.Text == "开机自启动", "refresh observes later Windows re-enable");

                store.Value = StartupManager.BuildCommand(@"D:\Synthetic Old App\WechatMentions.exe");
                controller.Refresh();
                Check(item.CheckState == CheckState.Indeterminate && item.Text.Contains("其他目录"), "moved program path displays removable partial state");
                item.PerformClick();
                Check(store.Value == null && item.CheckState == CheckState.Unchecked, "old path can be removed without accidentally registering current path");
                item.PerformClick();
                Check(store.Value == manager.StartupCommand && item.CheckState == CheckState.Checked, "subsequent enable registers current portable directory");

                store.Value = null;
                controller.Refresh();
                Check(item.CheckState == CheckState.Unchecked, "refresh observes external removal");
                store.FailRead = true;
                int priorWrites = store.Writes;
                controller.Refresh();
                Check(!item.Enabled && item.CheckState == CheckState.Indeterminate && item.Text.Contains("读取失败")
                    && item.ToolTipText.Contains("synthetic read error"), "unreadable state shows disabled annotated item");
                store.FailRead = false;
                controller.Refresh();
                Check(item.Enabled && item.CheckState == CheckState.Unchecked && store.Writes == priorWrites,
                    "next refresh recovers readable menu without writing startup setting");
                Check(item.AccessibleDescription == item.ToolTipText, "state explanation is available to assistive technology");
            }
        }

        private static void TestHiddenPanel()
        {
            using (HistoryForm form = new HistoryForm())
            {
                int openCalls = 0, loadCalls = 0, showEvents = 0;
                form.Load += delegate { loadCalls++; };
                form.VisibleChanged += delegate { if (form.Visible) showEvents++; };
                Check(!form.Visible, "new panel is hidden");
                Program.PrepareInitialPanel(form, true, delegate { openCalls++; form.Show(); });
                Check(form.IsHandleCreated, "hidden startup creates UI-thread HWND");
                Check(!form.Visible && openCalls == 0 && showEvents == 0, "hidden preparation never displays panel or calls open action");
                Check(loadCalls == 0, "hidden preparation does not run visible-load handlers");
                Check(SynchronizationContext.Current is WindowsFormsSynchronizationContext, "hidden UI has WinForms synchronization context");

                int uiThread = Thread.CurrentThread.ManagedThreadId;
                int callbackThread = -1;
                bool callbackFinished = false;
                Task worker = Task.Run(delegate {
                    form.BeginInvoke(new Action(delegate {
                        callbackThread = Thread.CurrentThread.ManagedThreadId;
                        form.SetStatus(new SourceStatus { State = "partial", Headline = "Synthetic hidden progress", Detail = "Synthetic status only" });
                        callbackFinished = true;
                    }));
                });
                PumpUntil(() => worker.IsCompleted && callbackFinished, "worker progress callback reaches hidden form");
                worker.GetAwaiter().GetResult();
                Check(callbackThread == uiThread, "hidden callback executes on original UI thread");
                Check(!form.Visible && showEvents == 0, "progress updates do not make hidden form visible");
                Task<int> continuation = ResumeThreadAsync();
                PumpUntil(() => continuation.IsCompleted, "async continuation reaches hidden UI context");
                Check(continuation.GetAwaiter().GetResult() == uiThread, "await resumes original UI thread before panel is shown");
                form.ShowInTaskbar = false;
                form.Show();
                Application.DoEvents();
                Check(form.Visible && loadCalls == 1 && showEvents == 1, "hidden panel remains usable on later tray open");
                Check(AllControls(form).OfType<Label>().Any(label => label.Text == "Synthetic hidden progress"), "hidden progress survives first visible load");
                form.Hide();
            }
        }

        private static async Task<int> ResumeThreadAsync()
        { await Task.Delay(10); return Thread.CurrentThread.ManagedThreadId; }

        private static System.Collections.Generic.IEnumerable<Control> AllControls(Control root)
        {
            foreach (Control child in root.Controls)
            { yield return child; foreach (Control nested in AllControls(child)) yield return nested; }
        }

        private static void TestManualPanel()
        {
            using (HistoryForm form = new HistoryForm())
            {
                form.ShowInTaskbar = false;
                int calls = 0;
                Program.PrepareInitialPanel(form, false, delegate { calls++; form.Show(); });
                Application.DoEvents();
                Check(calls == 1, "manual launch invokes open-panel action exactly once");
                Check(form.Visible && form.IsHandleCreated, "manual launch presents functioning panel");
                form.Hide();
            }
        }
    }
}
