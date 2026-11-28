using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    // Opt-in package acceptance. Real identities stay in memory or a deleted test
    // marker file. Never print message content, filenames, paths, or exceptions.
    public sealed class PackagedV040SmokeRunner : MarshalByRefObject
    {
        public override object InitializeLifetimeService() { return null; }

        public int Run(string mode, string backupRoot)
        {
            Stopwatch watch = Stopwatch.StartNew();
            HashSet<string> workBefore = WorkDirectories();
            HashSet<int> helpersBefore = Helpers();
            PeakMemoryTracker memory = new PeakMemoryTracker();
            int code = 0;
            try
            {
                if (mode == "--synthetic") CheckSyntheticMarkers();
                else
                {
                    CheckOffline(backupRoot);
                    if (mode == "--live") CheckLive();
                }
            }
            catch (Exception error)
            {
                ReaderException known = error as ReaderException;
                Console.Error.WriteLine("packaged_v040_smoke=FAIL code=" + SafeCode(known == null ? "SMOKE_FAILED" : known.Code));
                code = 1;
            }
            finally
            {
                memory.Dispose();
                Console.WriteLine("test_peak_rss_mb=" + memory.TestPeakMb.ToString("F1", CultureInfo.InvariantCulture)
                    + " helper_peak_rss_mb=" + memory.HelperPeakMb.ToString("F1", CultureInfo.InvariantCulture)
                    + " helpers_observed=" + memory.HelpersObserved + " memory_probe_errors=" + memory.Errors);
                try
                {
                    int workLeft = WorkDirectories().Except(workBefore).Count();
                    int helpersLeft = Helpers().Except(helpersBefore).Count();
                    Console.WriteLine("new_work_directories_remaining=" + workLeft + " new_helpers_remaining=" + helpersLeft);
                    if (workLeft != 0 || helpersLeft != 0) { Console.Error.WriteLine("packaged_v040_smoke=FAIL code=CLEANUP_INCOMPLETE"); code = 1; }
                }
                catch { Console.Error.WriteLine("packaged_v040_smoke=FAIL code=CLEANUP_UNVERIFIED"); code = 1; }
            }
            if (code == 0) Console.WriteLine("packaged_v040_smoke=PASS mode=" + mode.Substring(2) + " elapsed_seconds=" + watch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture));
            return code;
        }

        private static void CheckLive()
        {
            AccountCatalog catalog = HistoryWorker.ListAccountsAsync().GetAwaiter().GetResult();
            Check(catalog.Accounts != null && catalog.Accounts.Count >= 2, "TWO_ACCOUNTS_REQUIRED");
            Check(catalog.Accounts.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() == catalog.Accounts.Count, "DUPLICATE_ACCOUNT");
            Console.WriteLine("live_account_count=" + catalog.Accounts.Count);
            HashSet<string> identities = new HashSet<string>(StringComparer.Ordinal);
            int index = 0;
            foreach (AccountOption account in catalog.Accounts)
            {
                index++;
                int progressEvents = 0;
                long lastReport = 0;
                Stopwatch watch = Stopwatch.StartNew();
                HistoryResult result;
                using (HistoryWorker worker = new HistoryWorker(account))
                {
                    result = worker.ReadAsync(delegate {
                        Interlocked.Increment(ref progressEvents);
                        long seconds = watch.ElapsedMilliseconds / 1000;
                        if (seconds - Interlocked.Read(ref lastReport) >= 15)
                        {
                            Interlocked.Exchange(ref lastReport, seconds);
                            Console.WriteLine("live_account_index=" + index + " reading=true elapsed_seconds=" + seconds);
                        }
                    }).GetAwaiter().GetResult();
                }
                Check(result.AccountId == account.Id && result.SourcePid > 0, "ACCOUNT_BINDING_FAILED");
                Check(result.Records != null, "MISSING_RECORDS");
                Check(!String.IsNullOrEmpty(result.ReplyCoverage) && result.ReplyCoverage != "回复证据覆盖未确认。", "REPLY_COVERAGE_MISSING");
                Check(result.Records.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() == result.Records.Count, "DUPLICATE_MENTION_ID");
                foreach (HistoryRecord row in result.Records)
                {
                    Check(IsHash(row.Id), "MENTION_ID_INVALID");
                    if (!ReplyStateStore.CanPersist(row))
                        Check((row.IdentityType == "unverified" || row.IdentityType == "conflict") && String.IsNullOrEmpty(row.IdentityScope) && String.IsNullOrEmpty(row.IdentityFingerprint), "PERSISTENT_IDENTITY_INVALID");
                    Check(identities.Add(row.Id), "CROSS_ACCOUNT_MENTION_ID");
                    Check(new[] { "none", "subsequent-self-message", "same-second-uncertain", "identity-conflict" }.Contains(row.ReplyEvidence), "REPLY_EVIDENCE_INVALID");
                    Check(row.ReplyTime.HasValue == (row.ReplyEvidence == "subsequent-self-message"), "REPLY_TIME_EVIDENCE_MISMATCH");
                    if (row.ReplyTime.HasValue) Check(row.ReplyTime.Value > row.Timestamp && row.ReplyState == "automatic", "REPLY_NOT_STRICTLY_LATER");
                }
                List<HistoryRecord> all = HistoryFilter.Filter(result.Records, null, null, null, true, "all");
                int automatic = HistoryFilter.Filter(result.Records, null, null, null, true, "automatic").Count;
                int unseen = HistoryFilter.Filter(result.Records, null, null, null, true, "unseen").Count;
                Check(all.Count == result.Records.Count && all.Count == automatic + unseen, "REPLY_FILTER_PARTITION_INVALID");
                Console.WriteLine("live_account_index=" + index + " records=" + all.Count + " automatic=" + automatic + " unseen=" + unseen + " persistable=" + all.Count(ReplyStateStore.CanPersist) + " scanned=" + result.ScannedCount + " progress_events=" + progressEvents + " complete=" + Bool(result.Complete) + " reply_coverage_present=true elapsed_seconds=" + watch.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture));
                if (automatic == 0) Console.WriteLine("live_account_index=" + index + " automatic_reply_sample=UNVERIFIED_NO_SAMPLE");
                HistoryRecord sample = result.Records.FirstOrDefault(r => r.ReplyState == "automatic" && ReplyStateStore.CanPersist(r)) ?? result.Records.FirstOrDefault(ReplyStateStore.CanPersist);
                if (sample == null) Console.WriteLine("live_account_index=" + index + " manual_marker_sample=UNVERIFIED_NO_SAMPLE");
                else
                {
                    string other = catalog.Accounts.First(a => a.Id != account.Id).Id;
                    CheckManualMarkers(account.Id, other, sample);
                    Console.WriteLine("live_account_index=" + index + " manual_marker_restart=true cross_account_isolation=true undo_persisted=true isolated_test_store=true");
                }
            }
        }

        private static void CheckOffline(string root)
        {
            // These requests intentionally omit source root, processes, version,
            // and source authentication. Catalog/query are read-only operations.
            BackupResponse catalog = Offline(root, "backup_catalog", "", null, 1);
            Check(catalog.accounts != null && catalog.conversations != null, "OFFLINE_CATALOG_MISSING");
            Check(catalog.accounts.All(a => !String.IsNullOrEmpty(a.account_id)), "OFFLINE_ACCOUNT_ID_MISSING");
            HashSet<string> accounts = new HashSet<string>(catalog.accounts.Select(a => a.account_id), StringComparer.Ordinal);
            Check(accounts.Count == catalog.accounts.Count, "OFFLINE_DUPLICATE_ACCOUNT");
            Check(catalog.conversations.All(c => accounts.Contains(c.account_id) && !String.IsNullOrEmpty(c.conversation_id)), "OFFLINE_CONVERSATION_OWNER_INVALID");
            Console.WriteLine("offline_accounts=" + accounts.Count + " offline_conversations=" + catalog.conversations.Count + " unreadable_accounts=" + Count(catalog.failures) + " source_authentication_supplied=false");
            BackupPage combined = Query(root, "", null, 1);
            CheckPage(combined, null, accounts);
            long total = 0;
            int index = 0;
            foreach (BackupAccount account in catalog.accounts)
            {
                index++;
                BackupPage page = Query(root, account.account_id, null, 1);
                CheckPage(page, account.account_id, accounts);
                total += page.total;
                BackupResponse selected = Offline(root, "backup_catalog", account.account_id, null, 1);
                Check(selected.conversations != null && selected.conversations.All(c => c.account_id == account.account_id), "OFFLINE_CONVERSATION_ACCOUNT_LEAK");
                int filterChecks = 0;
                if (page.pages > 1)
                {
                    BackupPage last = Query(root, account.account_id, null, page.pages);
                    CheckPage(last, account.account_id, accounts);
                    Check(last.page == page.pages && last.total == page.total, "OFFLINE_LAST_PAGE_INVALID");
                    Check(!last.records.Select(r => r.event_id).Intersect(page.records.Select(r => r.event_id)).Any(), "OFFLINE_PAGE_OVERLAP");
                }
                if (page.records.Count > 0)
                {
                    BackupRecord sample = page.records[0];
                    foreach (KeyValuePair<string, string> filter in new Dictionary<string, string> {
                        { "conversation_id", sample.conversation_id }, { "direction", sample.direction },
                        { "kind", sample.kind }, { "status", sample.status }, { "event_id", sample.event_id }
                    })
                    {
                        BackupPage filtered = Query(root, account.account_id, new Dictionary<string, object> { { filter.Key, filter.Value } }, 1);
                        CheckPage(filtered, account.account_id, accounts);
                        Check(filtered.total > 0 && filtered.records.All(r => Field(r, filter.Key) == filter.Value), "OFFLINE_FILTER_INVALID");
                        if (filter.Key == "event_id") Check(filtered.total == 1, "OFFLINE_EVENT_NOT_UNIQUE");
                        filterChecks++;
                    }
                    if (sample.timestamp.HasValue)
                    {
                        BackupPage filtered = Query(root, account.account_id, new Dictionary<string, object> {
                            { "from_time", sample.timestamp.Value }, { "to_time", sample.timestamp.Value }
                        }, 1);
                        CheckPage(filtered, account.account_id, accounts);
                        Check(filtered.total > 0 && filtered.records.All(r => r.timestamp == sample.timestamp), "OFFLINE_DATE_FILTER_INVALID");
                        filterChecks++;
                    }
                }
                else Console.WriteLine("offline_account_index=" + index + " record_sample=UNVERIFIED_NO_SAMPLE");
                Console.WriteLine("offline_account_index=" + index + " total=" + page.total + " page_rows=" + page.records.Count + " pages=" + page.pages + " filters_checked=" + filterChecks + " account_bound=true");
            }
            Check(total == combined.total, "OFFLINE_ACCOUNT_TOTAL_MISMATCH");
            Console.WriteLine("offline_query_total=" + combined.total + " catalog_query_consistent=true");
            if (accounts.Count == 0) Console.WriteLine("offline_existing_backup_sample=UNVERIFIED_NO_MANIFEST");
        }

        private static BackupResponse Offline(string root, string action, string account, Dictionary<string, object> filters, int page)
        {
            using (BackupWorker worker = new BackupWorker())
            {
                BackupResponse response = worker.OfflineAsync(new Dictionary<string, object> {
                    { "action", action }, { "backupRoot", root }, { "accountId", account },
                    { "filters", filters ?? new Dictionary<string, object>() }, { "page", page }, { "pageSize", 7 }
                }).GetAwaiter().GetResult();
                Check(response != null && response.type == action, "OFFLINE_RESPONSE_INVALID");
                return response;
            }
        }

        private static BackupPage Query(string root, string account, Dictionary<string, object> filters, int page)
        {
            BackupResponse response = Offline(root, "backup_query", account, filters, page);
            Check(response.page != null, "OFFLINE_PAGE_MISSING");
            return response.page;
        }

        private static void CheckPage(BackupPage page, string account, HashSet<string> accounts)
        {
            Check(page.records != null && page.total >= 0 && page.page >= 1 && page.page <= page.pages && page.page_size == 7, "OFFLINE_PAGE_SHAPE_INVALID");
            Check(page.pages == Math.Max(1, (page.total + page.page_size - 1) / page.page_size), "OFFLINE_PAGE_COUNT_INVALID");
            Check(page.records.Count == Math.Min(page.page_size, page.total - (page.page - 1) * page.page_size), "OFFLINE_PAGE_LENGTH_INVALID");
            Check(page.records.Select(r => r.account_id + "\n" + r.event_id).Distinct(StringComparer.Ordinal).Count() == page.records.Count, "OFFLINE_DUPLICATE_EVENT");
            foreach (BackupRecord row in page.records)
            {
                Check(accounts.Contains(row.account_id) && (account == null || row.account_id == account), "OFFLINE_ACCOUNT_LEAK");
                Check(IsHash(row.event_id), "OFFLINE_EVENT_ID_INVALID");
                Check(new[] { "file", "photo" }.Contains(row.kind), "OFFLINE_KIND_INVALID");
                Check(new[] { "sent", "received", "unknown" }.Contains(row.direction), "OFFLINE_DIRECTION_INVALID");
                Check(new[] { "original", "complete-compressed", "preview", "unknown" }.Contains(row.quality), "OFFLINE_QUALITY_INVALID");
                Check(new[] { "discovered", "pending", "missing", "preview_only", "unsupported", "ambiguous", "copying", "backed_up", "failed", "target_missing", "target_modified", "cancelled" }.Contains(row.status), "OFFLINE_STATUS_INVALID");
                if (row.status == "backed_up")
                    Check(!String.IsNullOrEmpty(row.relative_path) && !Path.IsPathRooted(row.relative_path) && IsHash(row.sha256) && row.size.HasValue && row.size >= 0 && row.backup_time.HasValue && row.quality != "preview" && row.quality != "unknown", "OFFLINE_COMPLETED_FIELDS_INVALID");
            }
        }

        private static string Field(BackupRecord row, string name)
        {
            if (name == "conversation_id") return row.conversation_id;
            if (name == "direction") return row.direction;
            if (name == "kind") return row.kind;
            if (name == "status") return row.status;
            return row.event_id;
        }

        private static void CheckSyntheticMarkers()
        {
            foreach (bool automatic in new[] { false, true })
            {
                HistoryRecord row = new HistoryRecord { Id = new string('a', 64), IdentityType = "server",
                    IdentityScope = new string('b', 64), IdentityFingerprint = new string('c', 64),
                    Timestamp = 100, ReplyTime = automatic ? (long?)101 : null,
                    ReplyEvidence = automatic ? "subsequent-self-message" : "none" };
                CheckManualMarkers("synthetic-account-a", "synthetic-account-b", row);
            }
            Console.WriteLine("synthetic_marker_cases=2 restart_processes=6 account_isolation=true undo_restores_evidence=true real_data_read=false");
        }

        private static void CheckManualMarkers(string account, string otherAccount, HistoryRecord source)
        {
            string temporary = Path.Combine(Path.GetTempPath(), "WechatMentionsPackagedSmoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            try
            {
                string path = Path.Combine(temporary, "reply-state.json");
                string probePath = Path.Combine(temporary, "probe.json");
                HistoryRecord row = IdentityCopy(source);
                string automaticState = row.ReplyState;
                ReplyStateStore store = new ReplyStateStore(path);
                string error;
                Check(store.TrySet(account, row, true, out error), "MANUAL_SAVE_FAILED");
                ProbeInNewProcess(probePath, path, account, row, "manual");
                ProbeInNewProcess(probePath, path, otherAccount, row, automaticState);
                Check(new ReplyStateStore(path).TrySet(account, row, false, out error), "MANUAL_UNDO_FAILED");
                ProbeInNewProcess(probePath, path, account, row, automaticState);
            }
            finally { Directory.Delete(temporary, true); }
        }

        private static HistoryRecord IdentityCopy(HistoryRecord source)
        {
            return new HistoryRecord { Id = source.Id, IdentityType = source.IdentityType, IdentityScope = source.IdentityScope,
                IdentityFingerprint = source.IdentityFingerprint, Timestamp = source.Timestamp, ReplyTime = source.ReplyTime,
                ReplyEvidence = source.ReplyEvidence };
        }

        private static void ProbeInNewProcess(string probePath, string markerPath, string account, HistoryRecord row, string expected)
        {
            File.WriteAllText(probePath, new JavaScriptSerializer().Serialize(new MarkerProbe {
                Path = markerPath, Account = account, Record = IdentityCopy(row), Expected = expected
            }), new UTF8Encoding(false));
            ProcessStartInfo start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--marker-probe \"" + probePath + "\"") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (Process child = Process.Start(start))
            {
                child.ErrorDataReceived += delegate { };
                child.BeginErrorReadLine();
                string result = child.StandardOutput.ReadToEnd();
                child.WaitForExit();
                Check(child.ExitCode == 0 && result.Trim() == "marker_probe=PASS", "MANUAL_RESTART_PROBE_FAILED");
            }
        }

        internal sealed class MarkerProbe
        {
            public string Path { get; set; }
            public string Account { get; set; }
            public HistoryRecord Record { get; set; }
            public string Expected { get; set; }
        }

        internal static int MarkerProbeMain(string path)
        {
            try
            {
                MarkerProbe probe = new JavaScriptSerializer().Deserialize<MarkerProbe>(File.ReadAllText(path, Encoding.UTF8));
                ReplyStateStore store = new ReplyStateStore(probe.Path);
                Check(store.Error == null && ReplyStateStore.CanPersist(probe.Record), "MANUAL_RESTART_LOAD_FAILED");
                store.Apply(new HistoryResult { AccountId = probe.Account, Records = new List<HistoryRecord> { probe.Record } });
                Check(probe.Record.ReplyState == probe.Expected, "MANUAL_RESTART_STATE_FAILED");
                Check(probe.Record.ManuallyReplied == !String.IsNullOrEmpty(probe.Record.ManualMarkedAt), "MANUAL_TIMESTAMP_MISSING");
                Console.WriteLine("marker_probe=PASS");
                return 0;
            }
            catch { Console.Error.WriteLine("marker_probe=FAIL"); return 1; }
        }

        private static HashSet<string> WorkDirectories()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WechatMentions", "work");
            return new HashSet<string>(Directory.Exists(root) ? Directory.GetDirectories(root, "read-*", SearchOption.TopDirectoryOnly) : new string[0], StringComparer.OrdinalIgnoreCase);
        }
        private static HashSet<int> Helpers()
        {
            HashSet<int> result = new HashSet<int>();
            foreach (Process process in Process.GetProcessesByName("WechatMentions.Reader")) using (process) result.Add(process.Id);
            return result;
        }

        // Ownership comes from the OS process tree, then an exact executable
        // path match. Other readers and unrelated process memory are excluded.
        private sealed class PeakMemoryTracker : IDisposable
        {
            private readonly ManualResetEvent stopping = new ManualResetEvent(false);
            private readonly Thread thread;
            private readonly int owner;
            private readonly DateTime started;
            private readonly string helperPath;
            private readonly HashSet<string> observed = new HashSet<string>(StringComparer.Ordinal);
            private long testPeak;
            private long helperPeak;
            private int errors;
            public double TestPeakMb { get { return testPeak / (1024.0 * 1024.0); } }
            public double HelperPeakMb { get { return helperPeak / (1024.0 * 1024.0); } }
            public int HelpersObserved { get { return observed.Count; } }
            public int Errors { get { return errors; } }

            public PeakMemoryTracker()
            {
                using (Process process = Process.GetCurrentProcess()) { owner = process.Id; started = process.StartTime.ToUniversalTime(); }
                helperPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "reader", "WechatMentions.Reader.exe"));
                thread = new Thread(Monitor) { IsBackground = true, Name = "AnonymousSmokeMemory" };
                thread.Start();
            }

            private void Monitor()
            {
                do
                {
                    try
                    {
                        using (Process process = Process.GetCurrentProcess()) testPeak = Math.Max(testPeak, process.PeakWorkingSet64);
                        Dictionary<int, int> parents = Parents();
                        foreach (Process process in Process.GetProcessesByName("WechatMentions.Reader"))
                        {
                            using (process)
                            {
                                try
                                {
                                    if (!DescendsFrom(process.Id, owner, parents) || process.StartTime.ToUniversalTime() < started) continue;
                                    if (!String.Equals(Path.GetFullPath(process.MainModule.FileName), helperPath, StringComparison.OrdinalIgnoreCase)) continue;
                                    observed.Add(process.Id.ToString(CultureInfo.InvariantCulture) + ":" + process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
                                    helperPeak = Math.Max(helperPeak, process.PeakWorkingSet64);
                                }
                                catch (InvalidOperationException) { }
                                catch (System.ComponentModel.Win32Exception) { }
                            }
                        }
                    }
                    catch { errors++; }
                } while (!stopping.WaitOne(100));
            }

            private static bool DescendsFrom(int id, int ancestor, Dictionary<int, int> parents)
            {
                HashSet<int> visited = new HashSet<int>();
                while (visited.Add(id))
                {
                    int parent;
                    if (!parents.TryGetValue(id, out parent)) return false;
                    if (parent == ancestor) return true;
                    if (parent == 0 || parent == id) return false;
                    id = parent;
                }
                return false;
            }

            private static Dictionary<int, int> Parents()
            {
                IntPtr snapshot = CreateToolhelp32Snapshot(2, 0);
                if (snapshot == new IntPtr(-1)) throw new InvalidOperationException();
                try
                {
                    Dictionary<int, int> result = new Dictionary<int, int>();
                    ProcessEntry entry = new ProcessEntry { Size = (uint)Marshal.SizeOf(typeof(ProcessEntry)) };
                    if (!Process32First(snapshot, ref entry)) throw new InvalidOperationException();
                    do { result[(int)entry.ProcessId] = (int)entry.ParentProcessId; } while (Process32Next(snapshot, ref entry));
                    return result;
                }
                finally { CloseHandle(snapshot); }
            }

            public void Dispose() { stopping.Set(); thread.Join(); stopping.Dispose(); }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct ProcessEntry
            {
                public uint Size, Usage, ProcessId;
                public IntPtr DefaultHeapId;
                public uint ModuleId, Threads, ParentProcessId;
                public int BasePriority;
                public uint Flags;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
            }
            [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);
            [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr handle);
        }
        private static int Count<T>(List<T> list) { return list == null ? 0 : list.Count; }
        private static bool IsHash(string value) { return value != null && Regex.IsMatch(value, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant); }
        private static string Bool(bool value) { return value ? "true" : "false"; }
        private static string SafeCode(string code) { return !String.IsNullOrEmpty(code) && code.Length < 64 && Regex.IsMatch(code, "\\A[A-Z_]+\\z") ? code : "SMOKE_FAILED"; }
        private static void Check(bool condition, string code) { if (!condition) throw new ReaderException(code); }
    }

    internal static class PackagedV040Smoke
    {
        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--marker-probe") return PackagedV040SmokeRunner.MarkerProbeMain(args[1]);
            if (args.Length == 1 && args[0] == "--synthetic") return new PackagedV040SmokeRunner().Run(args[0], null);
            if (args.Length != 3 || (args[0] != "--offline" && args[0] != "--live"))
            {
                Console.Error.WriteLine("Usage: PackagedV040Smoke.exe --synthetic OR (--offline | --live) <release-directory> <backup-root>");
                return 2;
            }
            try
            {
                string release = Path.GetFullPath(args[1]);
                if (!File.Exists(Path.Combine(release, "reader", "WechatMentions.Reader.exe"))) { Console.Error.WriteLine("code=HELPER_MISSING"); return 2; }
                AppDomain domain = AppDomain.CreateDomain("WechatMentions.PackagedV040Smoke", null, new AppDomainSetup { ApplicationBase = release });
                try
                {
                    PackagedV040SmokeRunner runner = (PackagedV040SmokeRunner)domain.CreateInstanceFromAndUnwrap(Assembly.GetExecutingAssembly().Location, typeof(PackagedV040SmokeRunner).FullName);
                    return runner.Run(args[0], Path.GetFullPath(args[2]));
                }
                finally { AppDomain.Unload(domain); }
            }
            catch { Console.Error.WriteLine("packaged_v040_smoke=FAIL code=HARNESS_START_FAILED"); return 1; }
        }
    }
}
