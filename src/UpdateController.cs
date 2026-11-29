using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace WechatMentions
{
    internal enum UpdateStage { Idle, Checking, Available, Downloading, Ready, PreparingInstall, Installing, Current, Error }

    // Called on the UI synchronization context. Dependencies are injected so tests
    // never access the network, real preferences, or a running installation.
    internal sealed class UpdateController
    {
        private const long DayMilliseconds = 24L * 60 * 60 * 1000;
        private readonly UpdateSettings settings;
        private readonly Func<string> saveSettings;
        private readonly Func<DateTime> utcNow;
        private readonly Func<long> milliseconds;
        private readonly Func<CancellationToken, Task<UpdateRelease>> check;
        private readonly Func<UpdateRelease, IProgress<UpdateProgress>, CancellationToken, Task<PreparedUpdate>> download;
        private readonly Func<PreparedUpdate, CancellationToken, Task> install;
        private readonly Action<PreparedUpdate> cleanup;
        private CancellationTokenSource cancellation;
        private Task activeTask;
        private bool stopped;
        private bool scheduleInitialized;
        private long nextCheck;
        private string remindedVersion;
        private bool checkRequestedManually;
        private PreparedUpdate prepared;

        internal event Action Changed;
        internal event Action ShowRequested;
        internal event Action InstallReady;
        internal Version CurrentVersion { get; private set; }
        internal UpdateRelease Release { get; private set; }
        internal UpdateStage Stage { get; private set; }
        internal string Status { get; private set; }
        internal string SettingsWarning { get; private set; }
        internal string CheckWarning { get; private set; }
        internal UpdateChannel Channel { get { return settings.Channel; } }
        internal UpdateChannel DownloadSource { get; private set; }
        internal bool CanChangeChannel { get { return !stopped && !IsBusy && prepared == null && !InstallationCommitted; } }
        internal UpdateProgress Progress { get; private set; }
        internal bool AutoCheck { get { return settings.AutoCheck; } }
        internal bool IsBusy { get { return activeTask != null; } }
        internal bool InstallationCommitted { get; private set; }

        internal UpdateController(UpdateSettings preferences, Version currentVersion, Func<string> save,
            Func<CancellationToken, Task<UpdateRelease>> checkRelease,
            Func<UpdateRelease, IProgress<UpdateProgress>, CancellationToken, Task<PreparedUpdate>> downloadRelease,
            Func<PreparedUpdate, CancellationToken, Task> installRelease, Action<PreparedUpdate> cleanupRelease,
            Func<DateTime> clock = null, Func<long> elapsedMilliseconds = null)
        {
            settings = preferences;
            CurrentVersion = Normalize(currentVersion);
            saveSettings = save;
            check = checkRelease;
            download = downloadRelease;
            install = installRelease;
            cleanup = cleanupRelease;
            utcNow = clock ?? (() => DateTime.UtcNow);
            Stopwatch watch = Stopwatch.StartNew();
            milliseconds = elapsedMilliseconds ?? (() => watch.ElapsedMilliseconds);
            Status = "可检查 GitHub / Gitee 正式新版本。自动模式同版本优先 Gitee，只有点击更新后才会下载。";
            SettingsWarning = settings.LoadError;
        }

        internal static Version Normalize(Version version)
        { return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)); }

        internal void Tick()
        {
            if (stopped || !settings.AutoCheck || IsBusy || prepared != null || InstallationCommitted) return;
            if (!scheduleInitialized)
            {
                long delay = 0;
                if (settings.LastCheckUtc.HasValue)
                {
                    TimeSpan age = utcNow().ToUniversalTime() - settings.LastCheckUtc.Value.ToUniversalTime();
                    // A clock moved backwards between runs must not defer checks indefinitely.
                    if (age >= TimeSpan.FromMinutes(-5) && age < TimeSpan.FromDays(1))
                        delay = Math.Min(DayMilliseconds, Math.Max(0, DayMilliseconds - (long)age.TotalMilliseconds));
                }
                nextCheck = milliseconds() + delay;
                scheduleInitialized = true;
            }
            if (milliseconds() >= nextCheck) CheckAsync(false);
        }

        internal Task CheckAsync(bool manual)
        {
            if (stopped || InstallationCommitted) return Task.FromResult(0);
            if (manual) { checkRequestedManually = true; Show(); }
            if (IsBusy || prepared != null) return activeTask ?? Task.FromResult(0);
            checkRequestedManually = manual;
            settings.LastCheckUtc = utcNow().ToUniversalTime();
            nextCheck = milliseconds() + DayMilliseconds;
            scheduleInitialized = true;
            SavePreferences();
            Release = null;
            Progress = null;
            CheckWarning = null;
            DownloadSource = UpdateChannel.Auto;
            Stage = UpdateStage.Checking;
            Status = "正在检查正式版本：" + UpdateClient.ChannelName(Channel) + "…";
            return Begin(async token => {
                UpdateRelease candidate = await check(token);
                token.ThrowIfCancellationRequested();
                CheckWarning = candidate == null ? null : candidate.CheckWarning;
                if (candidate == null || candidate.Version == null || Normalize(candidate.Version) <= CurrentVersion)
                {
                    Stage = UpdateStage.Current;
                    Status = String.IsNullOrEmpty(CheckWarning)
                        ? "当前版本 " + DisplayVersion(CurrentVersion) + " 在已检查渠道中无需更新。"
                        : "已完成可用渠道检查，暂未发现更新；还有渠道尚未确认。";
                    return;
                }
                Release = candidate;
                Stage = UpdateStage.Available;
                Status = "发现新版本 " + DisplayVersion(candidate.Version) + "。点击“立即更新”下载；安装重启前还会请你确认。";
                string version = Normalize(candidate.Version).ToString();
                Version skipped;
                bool isSkipped = Version.TryParse(settings.SkippedVersion, out skipped) && Normalize(skipped).ToString() == version;
                if (checkRequestedManually) remindedVersion = version;
                if (!checkRequestedManually && !isSkipped && remindedVersion != version)
                { remindedVersion = version; Show(); }
            });
        }

        internal Task DownloadAsync()
        {
            if (stopped || IsBusy || Release == null || prepared != null || InstallationCommitted)
                return activeTask ?? Task.FromResult(0);
            UpdateRelease release = Release;
            DownloadSource = release.Source;
            Stage = UpdateStage.Downloading;
            Progress = null;
            Status = "正在下载更新，可继续使用其他功能。";
            return Begin(async token => {
                IProgress<UpdateProgress> progress = new Progress<UpdateProgress>(value => {
                    if (stopped || Stage != UpdateStage.Downloading || token.IsCancellationRequested) return;
                    Progress = value;
                    if (value.Source != UpdateChannel.Auto) DownloadSource = value.Source;
                    Status = value.Phase == "verifying" ? "正在校验完整更新包…"
                        : value.Phase == "extracting" ? "正在核对并解压程序文件…"
                        : value.Phase == "switching" ? "正在切换到 " + UpdateClient.SourceName(DownloadSource) + "，重新下载同一版本…"
                        : "正在通过 " + UpdateClient.SourceName(DownloadSource) + " 下载更新，可随时取消。";
                    RaiseChanged();
                });
                prepared = await download(release, progress, token);
                token.ThrowIfCancellationRequested();
                if (prepared == null) throw new InvalidOperationException("未取得完整更新包。");
                if (prepared.Source != UpdateChannel.Auto) DownloadSource = prepared.Source;
                Stage = UpdateStage.Ready;
                Status = "更新已下载并通过校验。点击“安装并重启”，确认后会结束本工具的读取与备份任务，再更新程序。";
            });
        }

        internal Task InstallAsync(bool confirmed)
        {
            if (!confirmed || stopped || IsBusy || prepared == null || InstallationCommitted)
                return activeTask ?? Task.FromResult(0);
            Stage = UpdateStage.PreparingInstall;
            Status = "正在准备安装；准备完成后会保存现有数据并重启本工具。";
            return Begin(async token => {
                await install(prepared, token);
                // StartAsync has committed only after a ready handshake. From this
                // point cancellation must not race the helper or abandon shutdown.
                InstallationCommitted = true;
                Stage = UpdateStage.Installing;
                Status = "正在等待读取与备份任务清理完成，即将安装并重启。";
                RaiseChanged();
                Action handler = InstallReady;
                if (handler != null) handler();
            });
        }

        internal void Cancel()
        { if (!InstallationCommitted && cancellation != null) cancellation.Cancel(); }

        internal void SetAutoCheck(bool enabled)
        {
            if (stopped) return;
            settings.AutoCheck = enabled;
            SavePreferences();
            RaiseChanged();
        }

        internal void SetChannel(UpdateChannel channel)
        {
            if (!CanChangeChannel || !Enum.IsDefined(typeof(UpdateChannel), channel) || settings.Channel == channel) return;
            settings.Channel = channel;
            Release = null;
            Progress = null;
            CheckWarning = null;
            DownloadSource = UpdateChannel.Auto;
            Stage = UpdateStage.Idle;
            Status = "已选择 " + UpdateClient.ChannelName(channel) + "。点击“检查更新”获取该渠道的版本信息。";
            SavePreferences();
            RaiseChanged();
        }

        internal void SkipVersion()
        {
            if (stopped || IsBusy || Release == null || InstallationCommitted) return;
            settings.SkippedVersion = Normalize(Release.Version).ToString();
            remindedVersion = settings.SkippedVersion;
            CleanupPrepared();
            Stage = UpdateStage.Available;
            Status = "已跳过此版本。手动检查仍可查看并下载，后续新版本会继续提醒。";
            SavePreferences();
            RaiseChanged();
        }

        internal async Task StopAsync()
        {
            stopped = true;
            if (!InstallationCommitted) Cancel();
            Task pending = activeTask;
            if (pending != null) await pending;
            if (!InstallationCommitted) CleanupPrepared();
        }

        private Task Begin(Func<CancellationToken, Task> operation)
        {
            var completion = new TaskCompletionSource<int>();
            var source = new CancellationTokenSource();
            cancellation = source;
            activeTask = completion.Task;
            RaiseChanged();
            RunOperation(operation, source, completion);
            return completion.Task;
        }

        private async void RunOperation(Func<CancellationToken, Task> operation, CancellationTokenSource source,
            TaskCompletionSource<int> completion)
        {
            try { await operation(source.Token); }
            catch (OperationCanceledException)
            {
                CleanupPrepared();
                Stage = Release == null ? UpdateStage.Idle : UpdateStage.Available;
                Status = "本次更新操作已取消，现有程序可继续使用。";
            }
            catch (Exception error)
            {
                UpdateException known = error as UpdateException;
                Stage = prepared == null ? UpdateStage.Error : UpdateStage.Ready;
                Status = (known == null ? "更新操作未完成，请稍后重试或检查网络及程序目录权限。" : known.Message)
                    + " 现有程序可继续使用。";
            }
            finally
            {
                if (cancellation == source) { cancellation = null; activeTask = null; }
                source.Dispose();
                if (!stopped) RaiseChanged();
                completion.TrySetResult(0);
            }
        }

        private void CleanupPrepared()
        {
            PreparedUpdate old = prepared;
            prepared = null;
            if (old != null) cleanup(old);
        }

        private void SavePreferences()
        { SettingsWarning = saveSettings(); }
        private void RaiseChanged() { Action handler = Changed; if (handler != null) handler(); }
        private void Show() { Action handler = ShowRequested; if (handler != null) handler(); }
        internal static string DisplayVersion(Version version)
        { Version normalized = Normalize(version); return normalized.Revision > 0 ? normalized.ToString(4) : normalized.ToString(3); }
    }
}
