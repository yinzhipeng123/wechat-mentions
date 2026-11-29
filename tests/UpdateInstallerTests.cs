using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

namespace WechatMentions
{
    // All directories, process identities, mutexes, manifests, and messages in
    // this suite are synthetic. The normal app and real settings never run.
    internal static class UpdateInstallerTests
    {
        private static int assertions;
        private static void Check(bool value, string message) { assertions++; if (!value) throw new Exception("FAILED: " + message); }
        private static void Reject(Action operation, string message)
        {
            bool failed = false;
            try { operation(); } catch (UpdateException) { failed = true; } catch (IOException) { failed = true; } catch (UnauthorizedAccessException) { failed = true; }
            Check(failed, message);
        }

        public static int Main(string[] args)
        {
            if (args.Length >= 2 && (args[0] == "--install" || args[0] == "--recover"))
                return UpdateInstaller.RunHelper(args, EnvironmentFor(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(args[1])))));
            if (args.Length == 3 && args[0] == "--synthetic-parent") return SyntheticParent(args[1], args[2]);
            if (args.Length == 3 && args[0] == "--handshake") return HandshakeChild(args[1], args[2]);
            string root = Path.Combine(Path.GetTempPath(), "WechatSyntheticInstaller-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                SuccessAndRollback(Path.Combine(root, "success"));
                InterruptedRecovery(Path.Combine(root, "interrupt"));
                ConflictingRecovery(Path.Combine(root, "conflict"));
                LockedReplacement(Path.Combine(root, "locked"));
                Rejections(Path.Combine(root, "reject"));
                Handshakes(Path.Combine(root, "handshakes"));
                ParentIdentity(Path.Combine(root, "identity"));
                ReparsePaths(Path.Combine(root, "reparse"));
                FullHelper(Path.Combine(root, "helper-success"), "install");
                FullHelper(Path.Combine(root, "helper-cancel"), "cancel");
                FullHelper(Path.Combine(root, "helper-recover"), "recover");
                FullHelper(Path.Combine(root, "helper-restart-failure"), "restart-failure");
                Console.WriteLine("PASS: " + assertions + " update installer assertions (synthetic files and processes only).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { Directory.Delete(root, true); }
        }

        private sealed class Fixture
        {
            internal string Target, Payload, Session, Backup;
            internal Dictionary<string, string> Old, New;
        }
        private static Fixture Make(string root)
        {
            Fixture f = new Fixture { Target = Path.Combine(root, "target"), Payload = Path.Combine(root, "payload"), Session = Path.Combine(root, "session") };
            f.Backup = Path.Combine(f.Target, "my-backups");
            Directory.CreateDirectory(f.Session);
            f.Old = Files(f.Target, new Dictionary<string, string> { { "a.txt", "old a" }, { "b.txt", "old b" }, { "obsolete.txt", "old obsolete" } });
            f.New = Files(f.Payload, new Dictionary<string, string> { { "a.txt", "new a" }, { "b.txt", "new b" }, { "added/c.txt", "new c" } });
            Put(Path.Combine(f.Backup, "keep.jpg"), "synthetic private backup");
            Put(Path.Combine(f.Target, "unknown.txt"), "synthetic unrelated document");
            return f;
        }
        private static Dictionary<string, string> Files(string root, Dictionary<string, string> values)
        {
            Dictionary<string, string> hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> item in values)
            {
                string path = Path.Combine(root, item.Key.Replace('/', Path.DirectorySeparatorChar));
                Put(path, item.Value); hashes.Add(item.Key, UpdatePackage.Sha256(path));
            }
            return hashes;
        }
        private static void Put(string path, string value) { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, value, new UTF8Encoding(false)); }
        private static UpdateFileTransaction Prepare(Fixture f) { return UpdateFileTransaction.Prepare(f.Target, f.Payload, f.Session, f.Old, f.New, new[] { f.Backup }); }
        private static void AssertOld(Fixture f)
        {
            foreach (KeyValuePair<string, string> item in f.Old) Check(UpdatePackage.Sha256(Path.Combine(f.Target, item.Key)) == item.Value, "old managed bytes restored: " + item.Key);
            Check(!File.Exists(Path.Combine(f.Target, "added/c.txt")), "new managed file removed during rollback");
            Check(File.ReadAllText(Path.Combine(f.Backup, "keep.jpg")) == "synthetic private backup", "nested backup preserved");
            Check(File.ReadAllText(Path.Combine(f.Target, "unknown.txt")) == "synthetic unrelated document", "unknown file preserved");
        }

        private static void SuccessAndRollback(string root)
        {
            Fixture f = Make(root);
            UpdateFileTransaction transaction = Prepare(f);
            Check(Directory.GetFiles(Path.Combine(f.Session, "previous"), "*", SearchOption.AllDirectories).Length == f.Old.Count, "complete old program backup before mutation");
            AssertOld(f);
            transaction.Apply(null);
            foreach (KeyValuePair<string, string> item in f.New) Check(UpdatePackage.Sha256(Path.Combine(f.Target, item.Key)) == item.Value, "new managed file installed");
            Check(!File.Exists(Path.Combine(f.Target, "obsolete.txt")), "obsolete managed file removed");
            Check(transaction.IsFinished, "successful installation is durable");
            transaction.Rollback(); AssertOld(f);
            transaction.Rollback(); AssertOld(f);
        }

        private static void InterruptedRecovery(string root)
        {
            Fixture f = Make(root);
            UpdateFileTransaction transaction = Prepare(f);
            Reject(() => transaction.Apply(count => { if (count == 2) throw new IOException("synthetic interruption"); }), "mid-update failure injected");
            Check(File.ReadAllText(Path.Combine(f.Target, "a.txt")) == "new a", "failure occurred after real file replacement");
            UpdateFileTransaction recovered = UpdateFileTransaction.Load(f.Session, f.Target, new[] { f.Backup });
            Check(!recovered.IsFinished, "interrupted journal remains pending");
            recovered.Rollback(); AssertOld(f);
            Check(UpdateFileTransaction.Load(f.Session, f.Target, new[] { f.Backup }).IsFinished, "restart recovery journal completed");
        }

        private static void ConflictingRecovery(string root)
        {
            Fixture f = Make(root);
            UpdateFileTransaction transaction = Prepare(f);
            Reject(() => transaction.Apply(count => { if (count == 1) throw new IOException("synthetic interruption"); }), "conflict fixture interrupted");
            Put(Path.Combine(f.Target, "a.txt"), "external edited file");
            Reject(() => UpdateFileTransaction.Load(f.Session, f.Target, new[] { f.Backup }).Rollback(), "external edit blocks overwrite during recovery");
            Check(File.ReadAllText(Path.Combine(f.Target, "a.txt")) == "external edited file", "external edit retained");
            Check(File.Exists(Path.Combine(f.Session, "previous", "a.txt")), "recovery materials retained on conflict");
            Put(Path.Combine(f.Target, "a.txt"), "new a");
            UpdateFileTransaction.Load(f.Session, f.Target, new[] { f.Backup }).Rollback(); AssertOld(f);
        }

        private static void LockedReplacement(string root)
        {
            Fixture f = Make(root); UpdateFileTransaction transaction = Prepare(f);
            using (FileStream held = new FileStream(Path.Combine(f.Target, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Reject(() => transaction.Apply(null), "locked target replacement fails without forcing process exit");
            transaction.Rollback(); AssertOld(f);
        }

        private static void Rejections(string root)
        {
            Fixture f = Make(root);
            Action validate = () => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, f.New, new[] { f.Backup });
            Put(Path.Combine(f.Target, "added/c.txt"), "unmanaged existing file");
            Reject(validate, "unmanaged collision rejected"); File.Delete(Path.Combine(f.Target, "added/c.txt"));
            Put(Path.Combine(f.Target, "a.txt"), "modified old file"); Reject(validate, "edited managed file rejected"); Put(Path.Combine(f.Target, "a.txt"), "old a");
            File.SetAttributes(Path.Combine(f.Target, "a.txt"), FileAttributes.ReadOnly);
            try { Reject(validate, "read-only managed file rejected"); } finally { File.SetAttributes(Path.Combine(f.Target, "a.txt"), FileAttributes.Normal); }
            f.New.Add("my-backups/new.txt", f.New["a.txt"]); Put(Path.Combine(f.Payload, "my-backups/new.txt"), "new a");
            Reject(validate, "nested backup path protected from new package"); f.New.Remove("my-backups/new.txt");
            Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Target, f.Old, f.New, new string[0]), "equal target/payload rejected");
            Reject(() => UpdateFileTransaction.Prepare(f.Target, f.Payload, f.Target, f.Old, f.New, new string[0]), "equal target/session rejected");
            Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, f.New, new[] { f.Target }), "whole target as backup root rejected");
            Dictionary<string, string> bad = new Dictionary<string, string>(f.New, StringComparer.Ordinal) { { "../outside", f.New["a.txt"] } };
            Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, bad, new string[0]), "traversal rejected");
            bad = new Dictionary<string, string>(f.New, StringComparer.Ordinal) { { "A.txt", f.New["a.txt"] } };
            Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, bad, new string[0]), "case collision rejected");
            bad = new Dictionary<string, string>(f.New, StringComparer.Ordinal) { { "added", f.New["a.txt"] } };
            Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, bad, new string[0]), "file and directory collision rejected");
            using (CancellationTokenSource cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel(); bool sawCancel = false;
                try { UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, f.New, new string[0], cancelled.Token); }
                catch (OperationCanceledException) { sawCancel = true; }
                Check(sawCancel, "preflight honors cancellation before hashing files");
            }
            AssertOld(f);
        }

        private static Process Child(string arguments, string executable = null)
        {
            return Process.Start(new ProcessStartInfo { FileName = executable ?? Assembly.GetExecutingAssembly().Location,
                Arguments = arguments, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
        }
        private static void WaitFile(string path)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (!File.Exists(path) && timer.ElapsedMilliseconds < 30000) Thread.Sleep(20);
            Check(File.Exists(path), "synthetic process reached " + Path.GetFileName(path));
        }
        private static int HandshakeChild(string session, string mode)
        {
            if (mode == "ready") File.WriteAllText(Path.Combine(session, "ready"), "ready");
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < 15000)
            {
                if (File.Exists(Path.Combine(session, "cancel"))) { File.WriteAllText(Path.Combine(session, "observed-cancel"), "cancel"); return 0; }
                if (File.Exists(Path.Combine(session, "commit"))) { File.WriteAllText(Path.Combine(session, "observed-commit"), "commit"); return 0; }
                Thread.Sleep(10);
            }
            return 3;
        }
        private static void Handshakes(string root)
        {
            foreach (string mode in new[] { "ready", "cancel", "timeout" })
            {
                string session = Path.Combine(root, mode); Directory.CreateDirectory(session);
                using (Process child = Child("--handshake " + UpdateInstaller.Quote(session) + " " + (mode == "ready" ? "ready" : "wait")))
                using (CancellationTokenSource source = new CancellationTokenSource())
                {
                    if (mode == "cancel") source.Cancel();
                    bool cancelled = false, timeout = false;
                    try { UpdateInstaller.AwaitReadyAsync(child, session, source.Token, mode == "timeout" ? 200 : 10000).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) { cancelled = true; }
                    catch (UpdateException error) { timeout = error.Code == "install-ready-timeout"; }
                    Check(mode == "ready" ? !cancelled && !timeout : mode == "cancel" ? cancelled : timeout, "ready/cancel/timeout handshake result: " + mode);
                    Check(child.WaitForExit(10000), "handshake child exits cooperatively");
                    Check(File.Exists(Path.Combine(session, mode == "ready" ? "observed-commit" : "observed-cancel")), "helper observes exact committed or canceled state");
                    Check(mode == "ready" || !File.Exists(Path.Combine(session, "commit")), "cancelled or timed-out attempt cannot commit");
                }
            }
        }

        private static void ParentIdentity(string root)
        {
            Directory.CreateDirectory(root);
            using (Process child = Child("--handshake " + UpdateInstaller.Quote(root) + " wait"))
            {
                long ticks = child.StartTime.ToUniversalTime().Ticks;
                using (Process bound = UpdateInstaller.BindParent(child.Id, ticks, Assembly.GetExecutingAssembly().Location))
                    Check(bound.Id == child.Id, "real parent process handle bound by PID/start time/path");
                Reject(() => { using (Process wrong = UpdateInstaller.BindParent(child.Id, ticks + 1, Assembly.GetExecutingAssembly().Location)) { } }, "wrong start identity rejected");
                Reject(() => { using (Process wrong = UpdateInstaller.BindParent(child.Id, ticks, Path.Combine(root, "other.exe"))) { } }, "wrong executable path rejected");
                UpdateInstallPlan plan = new UpdateInstallPlan { SessionDirectory = root };
                Reject(() => UpdateInstaller.WaitForParent(child, plan, true, 150), "live parent timeout prevents mutation");
                File.WriteAllText(Path.Combine(root, "cancel"), "cancel");
                Check(child.WaitForExit(5000), "synthetic parent exits");
                Reject(() => { using (Process gone = UpdateInstaller.BindParent(child.Id, ticks, Assembly.GetExecutingAssembly().Location)) { } }, "exited parent cannot bind");
            }
        }

        private static void ReparsePaths(string root)
        {
            Fixture f = Make(root); string external = Path.Combine(root, "external"); Directory.CreateDirectory(external);
            string link = Path.Combine(f.Target, "junction");
            using (Process junction = Process.Start(new ProcessStartInfo { FileName = "cmd.exe", Arguments = "/c mklink /J " + UpdateInstaller.Quote(link) + " " + UpdateInstaller.Quote(external),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
            { junction.StandardOutput.ReadToEnd(); junction.StandardError.ReadToEnd(); junction.WaitForExit(); Check(junction.ExitCode == 0, "synthetic junction created"); }
            try
            {
                f.New.Add("junction/new.txt", f.New["a.txt"]); Put(Path.Combine(f.Payload, "junction/new.txt"), "new a");
                Reject(() => UpdateFileTransaction.ValidateTargets(f.Target, f.Payload, f.Old, f.New, new string[0]), "reparse target rejected");
                Check(Directory.GetFiles(external).Length == 0, "junction destination remains untouched");
            }
            finally { Directory.Delete(link); }
        }

        private static UpdateInstallEnvironment EnvironmentFor(string root)
        {
            string scope = Path.GetFileName(root) + "." + Path.GetFileName(Path.GetDirectoryName(root));
            return new UpdateInstallEnvironment { UpdatesDirectory = Path.Combine(root, "updates"), DataDirectory = Path.Combine(root, "data"),
                UpdaterMutex = @"Local\WechatSyntheticUpdater." + scope, EntryMutex = @"Local\WechatSyntheticEntry." + scope,
                Restart = target => {
                    using (Mutex restartedMain = new Mutex(false, @"Local\WechatSyntheticEntry." + scope))
                    {
                        Check(UpdateInstaller.Acquire(restartedMain, 0), "restarted main can acquire entry mutex while updater handle still exists");
                        restartedMain.ReleaseMutex();
                    }
                    if (File.Exists(Path.Combine(root, "fail-first-restart"))) { File.Delete(Path.Combine(root, "fail-first-restart")); throw new IOException("synthetic process start failure"); }
                    File.WriteAllText(Path.Combine(root, "restarted"), AssemblyName.GetAssemblyName(Path.Combine(target, UpdateInstaller.MainName)).Version.ToString());
                }, Notify = text => File.WriteAllText(Path.Combine(root, "notice"), text) };
        }
        private static void CreateVersionedExecutable(string path, string version)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            using (CodeDomProvider compiler = CodeDomProvider.CreateProvider("CSharp"))
            {
                CompilerParameters options = new CompilerParameters { GenerateExecutable = true, OutputAssembly = path, CompilerOptions = "/platform:x64" };
                CompilerResults result = compiler.CompileAssemblyFromSource(options,
                    "using System.Reflection; [assembly: AssemblyVersion(\"" + version + "\")] [assembly: AssemblyFileVersion(\"" + version + "\")] internal static class Synthetic { public static void Main() {} }");
                if (result.Errors.HasErrors) throw new Exception("Synthetic executable compile failed: " + result.Errors[0]);
            }
        }
        private static void WriteManifest(string root)
        {
            string manifest = Path.Combine(root, "SHA256.txt");
            string[] paths = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(path => !UpdateInstaller.SamePath(path, manifest)).ToArray();
            File.WriteAllLines(manifest, paths.Select(path => UpdatePackage.Sha256(path) + "  " + path.Substring(root.Length + 1).Replace('\\', '/')).ToArray(), new UTF8Encoding(false));
        }

        private static void FullHelper(string root, string mode)
        {
            string target = Path.Combine(root, "target"), payload = Path.Combine(root, "payload");
            string session = Path.Combine(root, "updates", "install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(target); Directory.CreateDirectory(session);
            File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(target, UpdateInstaller.MainName));
            File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(target, UpdateInstaller.HelperName));
            foreach (string name in new[] { UpdateInstaller.MainName + ".config", UpdateInstaller.HelperName + ".config" })
                Put(Path.Combine(target, name), "<configuration><startup><supportedRuntime version=\"v4.0\" sku=\".NETFramework,Version=v4.8\" /></startup></configuration>");
            Put(Path.Combine(target, "docs/obsolete.md"), "old synthetic documentation");
            WriteManifest(target);
            Version current = Assembly.GetExecutingAssembly().GetName().Version;
            string next = new Version(current.Major, current.Minor, current.Build + 1, 0).ToString();
            CreateVersionedExecutable(Path.Combine(payload, UpdateInstaller.MainName), next);
            File.Copy(Path.Combine(payload, UpdateInstaller.MainName), Path.Combine(payload, UpdateInstaller.HelperName));
            foreach (string name in new[] { UpdateInstaller.MainName + ".config", UpdateInstaller.HelperName + ".config" })
                File.Copy(Path.Combine(target, name), Path.Combine(payload, name));
            Put(Path.Combine(payload, "reader/WechatMentions.Reader.exe"), "synthetic reader data; never executed");
            Put(Path.Combine(payload, "reader/ffmpeg/ffmpeg.exe"), "synthetic decoder data; never executed");
            Put(Path.Combine(payload, "reader/_internal/base_library.zip"), "synthetic library data; never opened");
            Put(Path.Combine(payload, "docs/new.md"), "new synthetic documentation");
            WriteManifest(payload);
            Put(Path.Combine(target, "backups/photo.jpg"), "synthetic user backup");
            Put(Path.Combine(target, "unmanaged.txt"), "synthetic unknown file");
            File.Copy(Path.Combine(target, UpdateInstaller.HelperName), Path.Combine(session, UpdateInstaller.HelperName));
            File.Copy(Path.Combine(target, UpdateInstaller.HelperName + ".config"), Path.Combine(session, UpdateInstaller.HelperName + ".config"));
            UpdateInstallPlan plan = new UpdateInstallPlan { Schema = 1, SessionDirectory = session, TargetDirectory = target, PayloadDirectory = payload,
                CurrentVersion = current.ToString(), TargetVersion = next, PackageSha256 = new string('a', 64),
                HelperSha256 = UpdatePackage.Sha256(Path.Combine(session, UpdateInstaller.HelperName)),
                HelperConfigSha256 = UpdatePackage.Sha256(Path.Combine(session, UpdateInstaller.HelperName + ".config")),
                ProtectedPaths = new List<string> { Path.Combine(target, "backups") } };
            UpdateInstaller.WriteJson(Path.Combine(session, "plan.json"), plan);
            if (mode == "recover")
            {
                Dictionary<string, string> old = UpdateInstaller.ReadInstalledFiles(target);
                Dictionary<string, string> nextFiles = UpdatePackage.ValidateDirectory(payload, Version.Parse(next));
                UpdateFileTransaction transaction = UpdateFileTransaction.Prepare(target, payload, session, old, nextFiles, plan.ProtectedPaths);
                Reject(() => transaction.Apply(count => { if (count == 1) throw new IOException("synthetic crash before next operation"); }), "full helper recovery fixture interrupted");
                UpdateInstaller.WriteJson(UpdateInstaller.PendingPath(target, EnvironmentFor(root)), new UpdatePendingReference { Schema = 1, SessionDirectory = session, TargetDirectory = target });
            }
            if (mode == "restart-failure") Put(Path.Combine(root, "fail-first-restart"), "once");
            using (Process parent = Child("--synthetic-parent " + UpdateInstaller.Quote(session) + " " + mode, Path.Combine(target, UpdateInstaller.MainName)))
            {
                Check(parent.WaitForExit(45000), "synthetic main exits after real helper handshake: " + mode);
                Check(parent.ExitCode == 0, "synthetic parent accepted helper: " + mode);
            }
            if (mode == "cancel")
            {
                WaitFile(Path.Combine(root, "cancel-completed"));
                Check(!File.Exists(Path.Combine(session, "commit")), "cancelled real helper never committed");
            }
            else WaitFile(Path.Combine(root, "restarted"));
            string expected = mode == "install" ? next : current.ToString();
            Check(AssemblyName.GetAssemblyName(Path.Combine(target, UpdateInstaller.MainName)).Version.ToString() == expected, "helper result has expected actual PE version: " + mode);
            Check(File.ReadAllText(Path.Combine(target, "backups/photo.jpg")) == "synthetic user backup", "real helper preserved nested backup");
            Check(File.ReadAllText(Path.Combine(target, "unmanaged.txt")) == "synthetic unknown file", "real helper preserved unmanaged file");
            Check(!File.Exists(UpdateInstaller.PendingPath(target, EnvironmentFor(root))), "real helper cleared completed pending marker");
            // A restart callback is the helper's last action; wait for process
            // handles to close before fixture cleanup (without killing anything).
            WaitUnlocked(Path.Combine(session, UpdateInstaller.HelperName));
        }

        private static int SyntheticParent(string session, string mode)
        {
            try
            {
                string root = Path.GetDirectoryName(Path.GetDirectoryName(session));
                UpdateInstallEnvironment environment = EnvironmentFor(root);
                string planPath = Path.Combine(session, "plan.json");
                UpdateInstallPlan plan = UpdateInstaller.ReadJson<UpdateInstallPlan>(planPath, 65536);
                if (mode == "recover") return UpdateInstaller.TryRecoverPendingInstall(plan.TargetDirectory, environment) ? 0 : 4;
                using (Process self = Process.GetCurrentProcess())
                {
                    plan.ParentPid = self.Id; plan.ParentStartUtcTicks = self.StartTime.ToUniversalTime().Ticks;
                    plan.ParentExecutable = self.MainModule.FileName;
                }
                UpdateInstaller.WriteJson(planPath, plan);
                using (Mutex entry = new Mutex(false, environment.EntryMutex))
                {
                    Check(UpdateInstaller.Acquire(entry, 1000), "synthetic main holds its isolated entry mutex");
                    try
                    {
                        using (Process helper = Child("--install " + UpdateInstaller.Quote(planPath), Path.Combine(session, UpdateInstaller.HelperName)))
                        using (CancellationTokenSource cancellation = new CancellationTokenSource())
                        {
                            if (mode == "cancel") cancellation.Cancel();
                            try { UpdateInstaller.AwaitReadyAsync(helper, session, cancellation.Token, 30000).GetAwaiter().GetResult(); }
                            catch (OperationCanceledException)
                            {
                                if (mode != "cancel") throw;
                                if (!helper.WaitForExit(30000)) throw new Exception("Synthetic helper did not cancel");
                                File.WriteAllText(Path.Combine(root, "cancel-completed"), "done");
                            }
                            if (mode != "cancel")
                            {
                                // The exact original main still holds the executable
                                // mapping and mutex. No program replacement may occur.
                                Thread.Sleep(150);
                                if (AssemblyName.GetAssemblyName(plan.ParentExecutable).Version.ToString() != plan.CurrentVersion)
                                    throw new Exception("Helper replaced a live parent's executable");
                            }
                        }
                    }
                    finally { entry.ReleaseMutex(); }
                }
                return 0;
            }
            catch (Exception error) { File.WriteAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(session)), "parent-error"), error.ToString()); return 1; }
        }
        private static void WaitUnlocked(string path)
        {
            Stopwatch timeout = Stopwatch.StartNew();
            while (timeout.ElapsedMilliseconds < 10000)
            {
                try { using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { } return; }
                catch (IOException) { Thread.Sleep(25); }
            }
            throw new Exception("Synthetic helper did not release its executable");
        }
    }
}
