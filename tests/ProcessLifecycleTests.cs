using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace WechatMentions
{
    // This executable doubles as its own synthetic helper. It never reads WeChat,
    // starts the product, or persists private protocol content.
    internal static class ProcessLifecycleTests
    {
        private static int assertions;
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }
        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int handle);
        [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        public static int Main(string[] args)
        {
            if (args.Length == 3 && args[0] == "--helper") return Helper(args[1], args[2]);
            string root = Path.Combine(Path.GetTempPath(), "WechatSyntheticLifecycle-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                foreach (string readerKind in new[] { "history", "backup", "communication", "accounts" })
                    foreach (string mode in new[] { "malformed", "stdin-closed", "cancel" })
                        RunCase(root, readerKind, mode);
                RunCase(root, "accounts", "account-success");
                RunCase(root, "accounts", "account-late-cancel");
                TestStartFailure();
                TestQueuedAccountCancellation();
                TestInstanceMutexOwnership();
                Console.WriteLine("PASS: " + assertions + " process lifecycle assertions (synthetic helpers only).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { Directory.Delete(root, true); }
        }

        private static int Helper(string mode, string directory)
        {
            string pending = Path.Combine(directory, "synthetic-snapshot.tmp");
            File.WriteAllText(pending, "synthetic bytes");
            File.WriteAllText(Path.Combine(directory, "pid"), Process.GetCurrentProcess().Id.ToString());
            try
            {
                if (mode == "stdin-closed")
                {
                    CloseHandle(GetStdHandle(-10));
                    File.WriteAllText(Path.Combine(directory, "cancel-observed"), "closed");
                }
                else
                {
                    Console.ReadLine();
                    if (mode == "malformed") { Console.WriteLine("{synthetic malformed JSON"); Console.Out.Flush(); }
                    if (mode == "account-success" || mode == "account-late-cancel")
                    {
                        Console.WriteLine("{\"type\":\"accounts\",\"accounts\":[{\"id\":\"synthetic-account\",\"label\":\"synthetic-label\",\"folder\":\"synthetic-folder\"}],\"defaultAccountId\":\"synthetic-account\"}");
                        Console.Out.Flush();
                    }
                    File.WriteAllText(Path.Combine(directory, "started"), "ready");
                    Console.ReadLine(); // cancellation command or parent EOF
                    File.WriteAllText(Path.Combine(directory, "cancel-observed"), "cancelled");
                }
                Stopwatch deadline = Stopwatch.StartNew();
                while (!File.Exists(Path.Combine(directory, "allow-exit")) && deadline.ElapsedMilliseconds < 8000) Thread.Sleep(10);
                // Overflow the pipe's normal buffer after the parent has stopped
                // parsing. A cleanup path that does not drain stdout deadlocks.
                Console.Write(new string('x', 256 * 1024));
                Console.Out.Flush();
                return 0;
            }
            finally
            {
                File.Delete(pending);
                File.WriteAllText(Path.Combine(directory, "cleanup-finished"), "done");
            }
        }

        private static ProcessStartInfo Start(string directory, string mode)
        {
            return new ProcessStartInfo {
                FileName = Assembly.GetExecutingAssembly().Location,
                Arguments = "--helper " + mode + " \"" + directory + "\"",
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
        }

        private static void WaitFile(string path)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            while (!File.Exists(path) && deadline.ElapsedMilliseconds < 7000) Thread.Sleep(10);
            Check(File.Exists(path), "synthetic helper reached expected stage");
        }

        private static void RunCase(string root, string readerKind, string mode)
        {
            string directory = Path.Combine(root, readerKind + "-" + mode);
            Directory.CreateDirectory(directory);
            Func<ProcessStartInfo> factory = () => Start(directory, mode);
            Task work;
            Action cancel;
            IDisposable owner;
            if (readerKind == "accounts")
            {
                CancellationTokenSource cancellation = new CancellationTokenSource();
                owner = cancellation;
                cancel = cancellation.Cancel;
                work = HistoryWorker.ListAccountsAsync(cancellation.Token, () => new ReaderSource {
                    Root = mode == "stdin-closed" ? new string('x', 4 * 1024 * 1024) : "synthetic-unused-root"
                }, factory);
            }
            else if (readerKind == "backup")
            {
                BackupWorker worker = new BackupWorker(factory);
                owner = worker;
                cancel = worker.Cancel;
                var request = new Dictionary<string, object> { { "action", "backup_verify" }, { "backupRoot", "synthetic-unused-root" } };
                if (mode == "stdin-closed") request["syntheticPayload"] = new string('x', 4 * 1024 * 1024);
                work = worker.OfflineAsync(request);
            }
            else if (readerKind == "communication")
            {
                CommunicationWorker worker = new CommunicationWorker(account => new ReaderSource {
                    Root = mode == "stdin-closed" ? new string('x', 4 * 1024 * 1024) : "synthetic-unused-root",
                    Version = HistoryWorker.SupportedVersion, IdentityStamp = "synthetic",
                    AccountId = account.Id, Processes = new List<ReaderProcess>()
                }, factory);
                owner = worker;
                cancel = worker.Cancel;
                work = worker.ReadAsync(new AccountOption { Id = "synthetic-account" }, status => { });
            }
            else
            {
                HistoryWorker worker = new HistoryWorker(() => new ReaderSource {
                    Root = mode == "stdin-closed" ? new string('x', 4 * 1024 * 1024) : "synthetic-unused-root",
                    Version = HistoryWorker.SupportedVersion, IdentityStamp = "synthetic",
                    AccountId = "synthetic-account", Processes = new List<ReaderProcess>()
                }, factory);
                owner = worker;
                cancel = worker.Cancel;
                work = worker.ReadAsync(status => { });
            }
            try
            {
                if (mode == "cancel") { WaitFile(Path.Combine(directory, "started")); cancel(); }
                WaitFile(Path.Combine(directory, "cancel-observed"));
                if (mode == "account-late-cancel") cancel();
                Task<IDisposable> next = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None);
                Check(!next.IsCompleted, "lease retained while old helper is still cleaning up");
                Check(!work.IsCompleted, "caller waits until helper cleanup completes");
                File.WriteAllText(Path.Combine(directory, "allow-exit"), "release");
                try { Check(work.Wait(7000), "old worker terminates after cooperative cleanup"); }
                catch (AggregateException) { Check(work.IsCompleted, "expected protocol/cancellation error observed after cleanup"); }
                if (mode == "account-success") Check(((Task<AccountCatalog>)work).Result.Accounts[0].Id == "synthetic-account",
                    "account discovery returns validated result after successful cleanup");
                if (readerKind == "accounts" && (mode == "cancel" || mode == "account-late-cancel"))
                    Check(work.IsCanceled, "cancelled discovery rejects late result with cancellation status");
                Check(next.Wait(2000), "next reader obtains lease only after cleanup");
                next.Result.Dispose();
                Check(File.Exists(Path.Combine(directory, "cleanup-finished")), "helper finally completed");
                Check(!File.Exists(Path.Combine(directory, "synthetic-snapshot.tmp")), "synthetic snapshot removed before lease release");
                int pid = Int32.Parse(File.ReadAllText(Path.Combine(directory, "pid")));
                bool exited;
                try { using (Process process = Process.GetProcessById(pid)) exited = process.HasExited; }
                catch (ArgumentException) { exited = true; }
                Check(exited, "no helper process remains after operation returns");
            }
            finally
            {
                File.WriteAllText(Path.Combine(directory, "allow-exit"), "release");
                owner.Dispose();
            }
        }

        private static void TestStartFailure()
        {
            using (BackupWorker worker = new BackupWorker(() => new ProcessStartInfo {
                FileName = Path.Combine(Path.GetTempPath(), "missing-synthetic-reader-" + Guid.NewGuid().ToString("N") + ".exe"),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }))
            {
                Task result = worker.OfflineAsync(new Dictionary<string, object> { { "action", "backup_verify" } });
                try { result.GetAwaiter().GetResult(); } catch (System.ComponentModel.Win32Exception) { }
                Check(result.IsFaulted, "failed process launch reported");
                Task<IDisposable> next = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None);
                Check(next.IsCompleted, "launch failure releases lease without unstarted-process wait");
                next.Result.Dispose();
            }
        }

        private static void TestQueuedAccountCancellation()
        {
            bool sourceRead = false;
            using (IDisposable lease = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None).Result)
            using (CancellationTokenSource cancellation = new CancellationTokenSource())
            {
                Task<AccountCatalog> waiting = HistoryWorker.ListAccountsAsync(cancellation.Token,
                    delegate { sourceRead = true; return new ReaderSource(); },
                    delegate { throw new Exception("A queued cancelled discovery must not start a process."); });
                Check(!waiting.IsCompleted, "account discovery waits behind active reader");
                cancellation.Cancel();
                try { waiting.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
                Check(waiting.IsCanceled && !sourceRead, "queued cancelled account discovery never reads local source");
            }
            Task<IDisposable> next = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None);
            Check(next.IsCompleted, "cancelled account waiter does not retain next coordinator lease");
            next.Result.Dispose();
        }

        private static void TestInstanceMutexOwnership()
        {
            string name = @"Local\WechatSyntheticInstance-" + Guid.NewGuid().ToString("N");
            using (Mutex retainedHelperHandle = new Mutex(false, name))
            using (Mutex applicationHandle = new Mutex(false, name))
            {
                Check(Program.TryAcquireInstanceMutex(applicationHandle),
                    "restart acquires an unowned mutex while updater still retains a handle");
                applicationHandle.ReleaseMutex();

                using (ManualResetEvent ownerReady = new ManualResetEvent(false))
                using (ManualResetEvent releaseOwner = new ManualResetEvent(false))
                {
                    Task owner = Task.Run(delegate {
                        using (Mutex owned = new Mutex(false, name))
                        {
                            owned.WaitOne();
                            ownerReady.Set();
                            try { releaseOwner.WaitOne(); }
                            finally { owned.ReleaseMutex(); }
                        }
                    });
                    try
                    {
                        Check(ownerReady.WaitOne(5000), "synthetic existing instance acquired mutex");
                        Check(!Program.TryAcquireInstanceMutex(applicationHandle),
                            "another live owner prevents duplicate application startup");
                    }
                    finally { releaseOwner.Set(); owner.GetAwaiter().GetResult(); }
                }

                Thread abandonedOwner = new Thread(delegate() {
                    using (Mutex owned = new Mutex(false, name)) owned.WaitOne();
                    // Exit while owning the mutex, like an interrupted process.
                });
                abandonedOwner.Start();
                Check(abandonedOwner.Join(5000), "synthetic interrupted owner terminated");
                Check(Program.TryAcquireInstanceMutex(applicationHandle),
                    "abandoned mutex grants ownership to a new application instance");
                applicationHandle.ReleaseMutex();
            }
        }
    }
}
