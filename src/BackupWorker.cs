using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WechatMentions
{
    internal interface IBackupScanWorker : IDisposable
    {
        Task<BackupResponse> ScanAsync(AccountOption account, string root, Action<string> progress, bool forceFullScan = false);
        void Cancel();
    }

    internal sealed class BackupWorker : IBackupScanWorker
    {
        private readonly object sync = new object();
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly Func<ProcessStartInfo> startFactory;
        private Process child;

        public BackupWorker() : this(HistoryWorker.StartInfo) { }
        internal BackupWorker(Func<ProcessStartInfo> startProvider) { startFactory = startProvider; }

        public async Task<BackupResponse> ScanAsync(AccountOption account, string root, Action<string> progress, bool forceFullScan = false)
        {
            try
            {
                using (await ReaderCoordinator.Shared.EnterAsync(false, cancellation.Token))
                {
                    return await Task.Run(() => {
                        cancellation.Token.ThrowIfCancellationRequested();
                        ReaderSource source = HistoryWorker.PrepareSource(account);
                        var request = new Dictionary<string, object> {
                            { "action", "backup_scan" }, { "backupRoot", root }, { "root", source.Root },
                            { "accountId", account.Id }, { "version", source.Version }, { "processes", source.Processes },
                            { "forceFullScan", forceFullScan }
                        };
                        BackupResponse result = Run(request, progress);
                        if (source.IdentityStamp != HistoryWorker.SourceStamp(source) || result.summary == null || result.summary.accountId != account.Id)
                            throw new ReaderException("ACCOUNT_CHANGED");
                        HistoryWorker.RememberSource(source, result.summary.sourcePid, account.Id);
                        return result;
                    });
                }
            }
            catch (OperationCanceledException) { throw new ReaderException("CANCELLED"); }
        }

        public async Task<BackupResponse> OfflineAsync(Dictionary<string, object> request)
        {
            try
            {
                string action = (string)request["action"];
                if (action == "backup_verify" || action == "backup_retry" || action == "backup_directory")
                {
                    using (await ReaderCoordinator.Shared.EnterAsync(false, cancellation.Token))
                        return await Task.Run(() => Run(request, null));
                }
                return await Task.Run(() => Run(request, null));
            }
            catch (OperationCanceledException) { throw new ReaderException("CANCELLED"); }
        }

        private BackupResponse Run(Dictionary<string, object> request, Action<string> progress)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024, RecursionLimit = 32 };
            BackupResponse result = null;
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
                    while ((line = process.StandardOutput.ReadLine()) != null)
                    {
                        BackupResponse message = json.Deserialize<BackupResponse>(line);
                        if (message == null) continue;
                        if (message.type == "progress")
                        {
                            if (progress != null) progress(message.stage == "snapshot" ? "正在读取历史消息 " + message.current + "/" + message.total :
                                message.stage == "backup" ? "正在备份文件与照片 " + message.current + "/" + message.total :
                                message.stage == "attachments" ? "正在整理文件与照片的收发记录" : "正在验证账号来源");
                        }
                        else if (message.type == "error" || message.type == "cancelled") error = message.code ?? "BACKUP_FAILED";
                        else if (message.type == (string)request["action"]) result = message;
                    }
                    process.WaitForExit();
                    if (cancellation.IsCancellationRequested) throw new ReaderException("CANCELLED");
                    if (error != null) throw new ReaderException(error);
                    if (process.ExitCode != 0 || result == null) throw new ReaderException("BACKUP_FAILED");
                    return result;
                }
                finally
                {
                    lock (sync)
                    {
                        child = null;
                        if (started) HistoryWorker.CloseWorkerInput(process);
                    }
                    if (started) HistoryWorker.WaitForWorkerCleanup(process);
                }
            }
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
    }
}
