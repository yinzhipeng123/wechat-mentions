using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace WechatMentions
{
    internal sealed class BackupAccountStatus
    {
        public string AccountId { get; set; }
        public string Label { get; set; }
        public string Detail { get; set; }
        public DateTime? LastChecked { get; set; }
        public BackupSummary Summary { get; set; }
    }

    // Driven by the UI timer; an account switch in the mentions panel does not
    // change this queue or its cancellation generation.
    internal sealed class BackupScheduler
    {
        private readonly Queue<string> pending = new Queue<string>();
        private readonly HashSet<string> reconciled = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, BackupAccountStatus> statuses = new Dictionary<string, BackupAccountStatus>(StringComparer.Ordinal);
        private BackupSettings settings;
        private List<AccountOption> accounts = new List<AccountOption>();
        private IBackupScanWorker active;
        private string activeAccountId;
        private readonly Func<IBackupScanWorker> workerFactory;
        private readonly Func<DateTime> utcNow;
        private Task activeTask;
        private DateTime nextCycle = DateTime.MinValue;
        private bool stopped;
        private bool preempted;
        private bool cycle;
        private int generation;
        public event Action Changed;
        public bool IsRunning { get { return active != null; } }
        public IEnumerable<BackupAccountStatus> Statuses { get { return statuses.Values.ToArray(); } }
        public DateTime? NextCheck { get { return settings != null && settings.Enabled && nextCycle > DateTime.MinValue ? (DateTime?)nextCycle : null; } }

        public BackupScheduler(BackupSettings initial) : this(initial, () => new BackupWorker(), () => DateTime.UtcNow) { }
        internal BackupScheduler(BackupSettings initial, Func<IBackupScanWorker> factory, Func<DateTime> clock)
        { settings = initial.Copy(); workerFactory = factory; utcNow = clock; }

        public void SetAccounts(IEnumerable<AccountOption> value)
        {
            accounts = value.ToList();
            foreach (AccountOption account in accounts)
            {
                if (!statuses.ContainsKey(account.Id)) statuses[account.Id] = new BackupAccountStatus { AccountId = account.Id, Label = account.Label, Detail = "尚未检查" };
                else statuses[account.Id].Label = account.Label;
            }
        }

        public void Configure(BackupSettings value)
        {
            generation++;
            settings = value.Copy();
            pending.Clear();
            reconciled.Clear();
            cycle = false;
            nextCycle = DateTime.MinValue;
            if (active != null) active.Cancel();
            Notify();
        }

        public void CheckNow(string accountId)
        {
            IEnumerable<string> selected = String.IsNullOrEmpty(accountId) ? (IEnumerable<string>)settings.AccountIds : new[] { accountId };
            foreach (string id in selected)
            {
                reconciled.Remove(id);
                if (!pending.Contains(id)) pending.Enqueue(id);
            }
            if (pending.Count > 0) cycle = true;
            nextCycle = DateTime.MinValue;
        }

        public void YieldToForeground()
        {
            if (active == null) return;
            preempted = true;
            active.Cancel();
        }

        public void CancelCurrentCycle()
        {
            generation++;
            pending.Clear();
            cycle = settings.Enabled;
            preempted = false;
            nextCycle = DateTime.MinValue;
            if (active != null)
            {
                BackupAccountStatus state;
                if (activeAccountId != null && statuses.TryGetValue(activeAccountId, out state))
                    state.Detail = "本轮检查已取消，已保存副本和记录保留。";
                active.Cancel();
            }
            Notify();
        }

        public void Tick(bool foregroundBusy)
        {
            if (stopped || active != null || foregroundBusy) return;
            if (pending.Count == 0)
            {
                if (cycle)
                {
                    nextCycle = utcNow().AddSeconds(settings.IntervalSeconds);
                    cycle = false;
                    Notify();
                }
                if (!settings.Enabled || utcNow() < nextCycle) return;
                foreach (string id in settings.AccountIds.Distinct()) pending.Enqueue(id);
                cycle = pending.Count > 0;
                if (!cycle) { nextCycle = utcNow().AddSeconds(settings.IntervalSeconds); return; }
            }
            string selectedId = pending.Dequeue();
            AccountOption selected = accounts.FirstOrDefault(account => account.Id == selectedId);
            BackupAccountStatus state;
            if (!statuses.TryGetValue(selectedId, out state))
            {
                state = new BackupAccountStatus { AccountId = selectedId, Label = selectedId };
                statuses[selectedId] = state;
            }
            if (selected == null)
            {
                state.Detail = "当前未找到这个账号的本机来源；已有清单仍可查看。";
                state.LastChecked = DateTime.Now;
                Notify();
                return;
            }
            IBackupScanWorker worker = workerFactory();
            active = worker;
            activeAccountId = selectedId;
            preempted = false;
            int currentGeneration = generation;
            state.Detail = "正在核对历史附件";
            Notify();
            activeTask = RunAsync(worker, selected, state, currentGeneration, settings.Root);
        }

        private async Task RunAsync(IBackupScanWorker worker, AccountOption account, BackupAccountStatus state, int currentGeneration, string root)
        {
            // Capture the UI synchronization context for progress notifications.
            var context = System.Threading.SynchronizationContext.Current;
            try
            {
                BackupResponse result = await worker.ScanAsync(account, root, detail => {
                    if (context != null) context.Post(delegate {
                        if (!stopped && currentGeneration == generation && active == worker)
                        { state.Detail = detail; Notify(); }
                    }, null);
                }, !reconciled.Contains(account.Id));
                if (stopped || currentGeneration != generation) return;
                if (result.summary.sourceComplete && !result.summary.usedCache) reconciled.Add(account.Id);
                state.Summary = result.summary;
                state.LastChecked = DateTime.Now;
                state.Detail = "已备份 " + result.summary.backedUp + " 项，待取得 " + result.summary.pending
                    + " 项，失败 " + result.summary.failed + " 项。";
                if (result.summary.usedCache) state.Detail = "来源未变化，沿用已有清单。" + state.Detail;
                if (!result.summary.sourceComplete || (!result.summary.usedCache && result.summary.filesRead != result.summary.filesTotal)) state.Detail += " 部分来源未完成读取，将重试。";
            }
            catch (Exception error)
            {
                if (stopped || currentGeneration != generation) return;
                ReaderException known = error as ReaderException;
                string code = known == null ? "BACKUP_FAILED" : known.Code;
                state.Detail = code == "CANCELLED" ? (preempted ? "先处理历史面板读取，随后继续备份。" : "已暂停，本次未完成的项目可继续。") : BackupText.Error(code);
                if (code != "CANCELLED") state.LastChecked = DateTime.Now;
                if (preempted && !pending.Contains(account.Id)) pending.Enqueue(account.Id);
            }
            finally
            {
                worker.Dispose();
                if (active == worker) { active = null; activeAccountId = null; }
                Notify();
            }
        }

        public async Task StopAsync()
        {
            stopped = true;
            generation++;
            pending.Clear();
            if (active != null) active.Cancel();
            Task running = activeTask;
            if (running != null) await running;
        }

        private void Notify() { if (!stopped && Changed != null) Changed(); }
    }
}
