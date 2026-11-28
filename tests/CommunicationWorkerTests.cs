using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal static class CommunicationWorkerTests
    {
        private static int assertions;
        private static void Check(bool value, string reason)
        { assertions++; if (!value) throw new Exception("FAILED: " + reason); }
        private static void Fails(Action action, string code)
        {
            try { action(); } catch (ReaderException error) { Check(error.Code == code, "expected " + code); return; }
            throw new Exception("Expected failure " + code);
        }
        private static CommunicationResult Sample()
        {
            return new CommunicationResult { accountId = "synthetic-account", accountName = "Synthetic", sourcePid = 1,
                readAt = 1795840000, records = new List<CommunicationRecord> {
                    new CommunicationRecord { conversationId = "peer", peerId = "peer", peerName = "Synthetic peer",
                        pendingSince = 1795000000, lastIncomingAt = 1795100000, state = "pending" }
                }, coverage = new CommunicationCoverage { complete = true, filesRead = 1, filesTotal = 1 } };
        }

        public static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "--helper") return Helper(args[1]);
            try
            {
                CommunicationWorker.ValidateResult(Sample(), "synthetic-account");
                Check(true, "valid summary accepted");
                Fails(() => CommunicationWorker.ValidateResult(Sample(), "other-account"), "ACCOUNT_CHANGED");
                var missing = Sample(); missing.records = null;
                Fails(() => CommunicationWorker.ValidateResult(missing, "synthetic-account"), "INVALID_RESULT");
                var duplicate = Sample(); duplicate.records.Add(duplicate.records[0]);
                Fails(() => CommunicationWorker.ValidateResult(duplicate, "synthetic-account"), "INVALID_RESULT");
                var noStart = Sample(); noStart.records[0].pendingSince = null;
                Fails(() => CommunicationWorker.ValidateResult(noStart, "synthetic-account"), "INVALID_RESULT");
                noStart.records[0].state = "needs_review";
                CommunicationWorker.ValidateResult(noStart, "synthetic-account");
                Check(true, "uncertain start allowed only for review");
                var invalid = Sample(); invalid.readAt = Int64.MaxValue;
                Fails(() => CommunicationWorker.ValidateResult(invalid, "synthetic-account"), "INVALID_RESULT");
                Check(CommunicationWorker.ReadBoundedLine(new StringReader("abc\r\nrest")) == "abc", "CRLF protocol");
                Check(CommunicationWorker.ReadBoundedLine(new StringReader("")) == null, "EOF protocol");
                Fails(() => CommunicationWorker.ReadBoundedLine(new StringReader(new string('x', 16 * 1024 * 1024 + 1))), "INVALID_RESULT");
                TestQueuedCancel();
                TestStartFailure();
                TestProtocol("valid", null);
                TestProtocol("error", "ACCOUNT_CHANGED");
                TestProtocol("duplicate", "INVALID_RESULT");
                TestProtocol("wrong-account", "ACCOUNT_CHANGED");
                TestProtocol("changed-source", "ACCOUNT_CHANGED");
                Console.WriteLine("PASS: " + assertions + " communication worker assertions (synthetic helpers only).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }

        private static ProcessStartInfo Start(string mode)
        {
            return new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--helper " + mode) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
        }
        private static ReaderSource Source(AccountOption account)
        { return new ReaderSource { Root = "synthetic-nonexistent-root", AccountId = account.Id,
            Version = HistoryWorker.SupportedVersion, IdentityStamp = "synthetic", Processes = new List<ReaderProcess>() }; }

        private static void TestQueuedCancel()
        {
            using (ReaderCoordinator.Shared.EnterAsync(false, CancellationToken.None).GetAwaiter().GetResult())
            {
                bool sourceRead = false;
                using (var worker = new CommunicationWorker(account => { sourceRead = true; return Source(account); }, () => Start("valid")))
                {
                    Task<CommunicationResult> task = worker.ReadAsync(new AccountOption { Id = "synthetic-account" }, null);
                    Check(!task.IsCompleted, "foreground waits for active reader");
                    worker.Cancel();
                    Fails(() => task.GetAwaiter().GetResult(), "CANCELLED");
                    Check(!sourceRead, "queued cancellation never reads source or launches helper");
                }
            }
            using (ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None).GetAwaiter().GetResult())
                Check(true, "queue usable after cancelled waiter");
        }

        private static void TestStartFailure()
        {
            using (var worker = new CommunicationWorker(Source, () => new ProcessStartInfo {
                FileName = Path.Combine(Path.GetTempPath(), "missing-communication-reader-" + Guid.NewGuid().ToString("N") + ".exe"),
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            }))
            {
                Task<CommunicationResult> task = worker.ReadAsync(new AccountOption { Id = "synthetic-account" }, null);
                try { task.GetAwaiter().GetResult(); } catch (System.ComponentModel.Win32Exception) { }
                Check(task.IsFaulted, "start failure reported");
                Task<IDisposable> next = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None);
                Check(next.IsCompleted, "start failure releases coordinator"); next.Result.Dispose();
            }
        }

        private static void TestProtocol(string mode, string expected)
        {
            using (var worker = new CommunicationWorker(Source, () => Start(mode)))
            {
                Action run = delegate {
                    CommunicationResult result;
                    if (mode == "changed-source") result = worker.ReadAsync(new AccountOption { Id = "synthetic-account" }, null).GetAwaiter().GetResult();
                    else result = worker.RunProtocol(new Dictionary<string, object> { { "action", "communication_summary" }, { "accountId", "synthetic-account" } }, null);
                    CommunicationWorker.ValidateResult(result, "synthetic-account");
                    Check(result.records[0].pendingSince == 1795000000, "protocol preserves original waiting start");
                };
                if (expected == null) run(); else Fails(run, expected);
            }
            Task<IDisposable> next = ReaderCoordinator.Shared.EnterAsync(true, CancellationToken.None);
            Check(next.IsCompleted, "protocol completion releases coordinator"); next.Result.Dispose();
        }

        private static int Helper(string mode)
        {
            string line = Console.ReadLine();
            var json = new JavaScriptSerializer();
            var request = json.Deserialize<Dictionary<string, object>>(line);
            if ((string)request["action"] != "communication_summary" || (string)request["accountId"] != "synthetic-account") return 9;
            if (mode == "error") Console.WriteLine("{\"type\":\"error\",\"code\":\"ACCOUNT_CHANGED\"}");
            else
            {
                var result = Sample();
                if (mode == "wrong-account") result.accountId = "other-account";
                string output = json.Serialize(new { type = "communication_summary", data = result });
                Console.WriteLine(output);
                if (mode == "duplicate") Console.WriteLine(output);
            }
            return 0;
        }
    }
}
