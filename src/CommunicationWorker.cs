using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal interface ICommunicationWorker : IDisposable
    {
        Task<CommunicationResult> ReadAsync(AccountOption account, Action<string> progress);
        void Cancel();
    }

    internal sealed class CommunicationWorker : ICommunicationWorker
    {
        private const int MaxMessageLength = 16 * 1024 * 1024;
        private readonly object sync = new object();
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly Func<AccountOption, ReaderSource> sourceFactory;
        private readonly Func<ProcessStartInfo> startFactory;
        private Process child;

        public CommunicationWorker() : this(HistoryWorker.PrepareSource, HistoryWorker.StartInfo) { }
        internal CommunicationWorker(Func<AccountOption, ReaderSource> sourceProvider, Func<ProcessStartInfo> startProvider)
        { sourceFactory = sourceProvider; startFactory = startProvider; }

        public async Task<CommunicationResult> ReadAsync(AccountOption account, Action<string> progress)
        {
            if (account == null || String.IsNullOrEmpty(account.Id)) throw new ReaderException("ACCOUNT_UNKNOWN");
            try
            {
                if (progress != null) progress("等待当前读取完成，随后统计所选账号的私聊");
                using (await ReaderCoordinator.Shared.EnterAsync(true, cancellation.Token))
                {
                    return await Task.Run(() => {
                        cancellation.Token.ThrowIfCancellationRequested();
                        ReaderSource source = sourceFactory(account);
                        var request = new Dictionary<string, object> {
                            { "action", "communication_summary" }, { "root", source.Root },
                            { "accountId", account.Id }, { "version", source.Version }, { "processes", source.Processes }
                        };
                        CommunicationResult result = RunProtocol(request, progress);
                        ValidateResult(result, account.Id);
                        if (source.AccountId != account.Id || source.IdentityStamp == null ||
                            source.IdentityStamp != HistoryWorker.SourceStamp(source))
                            throw new ReaderException("ACCOUNT_CHANGED");
                        HistoryWorker.RememberSource(source, result.sourcePid, account.Id);
                        cancellation.Token.ThrowIfCancellationRequested();
                        return result;
                    });
                }
            }
            catch (OperationCanceledException) { throw new ReaderException("CANCELLED"); }
        }

        internal static void ValidateResult(CommunicationResult result, string accountId)
        {
            if (result == null || result.records == null || result.coverage == null ||
                result.readAt <= 0 || result.readAt > 253402300799L || result.sourcePid <= 0 ||
                result.records.Count > 100000) throw new ReaderException("INVALID_RESULT");
            if (result.accountId != accountId) throw new ReaderException("ACCOUNT_CHANGED");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (CommunicationRecord record in result.records)
            {
                if (record == null || String.IsNullOrEmpty(record.conversationId) || record.conversationId.Length > 2048 ||
                    String.IsNullOrEmpty(record.peerId) || record.peerId.Length > 2048 || !ids.Add(record.conversationId) ||
                    (record.state != "pending" && record.state != "needs_review") ||
                    (record.state == "pending" && (!record.pendingSince.HasValue || !record.lastIncomingAt.HasValue)) ||
                    (record.peerName != null && record.peerName.Length > 4096))
                    throw new ReaderException("INVALID_RESULT");
            }
        }

        // Also used by synthetic protocol tests; production always validates the
        // selected account, authenticated source stamp and live process afterward.
        internal CommunicationResult RunProtocol(Dictionary<string, object> request, Action<string> progress)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = MaxMessageLength, RecursionLimit = 32 };
            CommunicationResult result = null;
            string error = null;
            using (Process process = new Process { StartInfo = startFactory() })
            {
                bool started = false;
                try
                {
                    lock (sync)
                    {
                        if (cancellation.IsCancellationRequested) throw new ReaderException("CANCELLED");
                        child = process;
                        process.Start();
                        started = true;
                        process.ErrorDataReceived += delegate { };
                        process.BeginErrorReadLine();
                        process.StandardInput.WriteLine(json.Serialize(request));
                        process.StandardInput.Flush();
                    }
                    string line;
                    int messages = 0;
                    while ((line = ReadBoundedLine(process.StandardOutput)) != null)
                    {
                        if (++messages > 100000) throw new ReaderException("INVALID_RESULT");
                        WorkerEvent message;
                        try { message = json.Deserialize<WorkerEvent>(line); }
                        catch (ArgumentException) { throw new ReaderException("INVALID_RESULT"); }
                        catch (InvalidOperationException) { throw new ReaderException("INVALID_RESULT"); }
                        if (message == null) throw new ReaderException("INVALID_RESULT");
                        if (message.type == "progress")
                        {
                            if (progress != null) progress(message.stage == "snapshot" ?
                                "正在读取消息分库 " + message.current + "/" + message.total :
                                message.stage == "communication" || message.stage == "scan" ?
                                "正在汇总私聊的未回复轮次" : "正在验证所选账号的消息来源");
                        }
                        else if (message.type == "error" || message.type == "cancelled")
                            error = message.code ?? (message.type == "cancelled" ? "CANCELLED" : "READ_FAILED");
                        else if (message.type == "communication_summary")
                        {
                            if (result != null || message.data == null) throw new ReaderException("INVALID_RESULT");
                            result = message.data;
                        }
                        else throw new ReaderException("INVALID_RESULT");
                    }
                    process.WaitForExit();
                    if (cancellation.IsCancellationRequested) throw new ReaderException("CANCELLED");
                    if (error != null) throw new ReaderException(error);
                    if (process.ExitCode != 0 || result == null) throw new ReaderException("READ_FAILED");
                    return result;
                }
                finally
                {
                    lock (sync)
                    {
                        child = null;
                        if (started) HistoryWorker.CloseWorkerInput(process);
                    }
                    // Keep the coordinator lease until the helper has removed its
                    // temporary snapshots, including malformed output/cancel paths.
                    if (started) HistoryWorker.WaitForWorkerCleanup(process);
                }
            }
        }

        internal static string ReadBoundedLine(TextReader reader)
        {
            var line = new StringBuilder();
            int value;
            while ((value = reader.Read()) >= 0)
            {
                if (value == '\n') return line.ToString().TrimEnd('\r');
                if (line.Length >= MaxMessageLength) throw new ReaderException("INVALID_RESULT");
                line.Append((char)value);
            }
            return line.Length == 0 ? null : line.ToString();
        }

        public void Cancel()
        {
            cancellation.Cancel();
            lock (sync)
            {
                if (child == null) return;
                try { child.StandardInput.WriteLine("cancel"); child.StandardInput.Flush(); }
                catch (IOException) { } catch (InvalidOperationException) { }
            }
        }
        public void Dispose() { Cancel(); }

        private sealed class WorkerEvent
        {
            public string type { get; set; }
            public string code { get; set; }
            public string stage { get; set; }
            public int current { get; set; }
            public int total { get; set; }
            public CommunicationResult data { get; set; }
        }
    }
}
