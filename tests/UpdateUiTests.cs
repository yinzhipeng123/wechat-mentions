using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace WechatMentions
{
    // All providers, preferences, releases and packages are synthetic. This test
    // entry never constructs MentionsContext or touches local WeChat state.
    internal static class UpdateUiTests
    {
        private static int assertions;
        private static void Check(bool condition, string message)
        { assertions++; if (!condition) throw new Exception("FAILED: " + message); }

        private sealed class Harness
        {
            internal readonly UpdateSettings Settings = new UpdateSettings();
            internal DateTime Now = new DateTime(2026, 11, 29, 1, 0, 0, DateTimeKind.Utc);
            internal long Milliseconds;
            internal int Checks, Downloads, Installs, Cleanups, Shows, Ready, Saves;
            internal string SaveError;
            internal UpdateRelease Latest = Release("0.7.0");
            internal Func<CancellationToken, Task<UpdateRelease>> Checking;
            internal Func<CancellationToken, Task<PreparedUpdate>> Downloading;
            internal Func<CancellationToken, Task> Installing;
            internal UpdateController Controller;

            internal void Start()
            {
                Controller = new UpdateController(Settings, new Version(0, 6, 0, 0),
                    delegate { Saves++; return SaveError; },
                    token => { Checks++; return Checking == null ? Task.FromResult(Latest) : Checking(token); },
                    (release, progress, token) => {
                        Downloads++;
                        progress.Report(new UpdateProgress { Phase = "downloading", Completed = 25, Total = 100 });
                        return Downloading == null ? Task.FromResult(Package()) : Downloading(token);
                    },
                    (package, token) => { Installs++; return Installing == null ? Task.FromResult(0) : Installing(token); },
                    package => { Cleanups++; }, () => Now, () => Milliseconds);
                Controller.ShowRequested += delegate { Shows++; };
                Controller.InstallReady += delegate { Ready++; };
            }
        }

        private static UpdateRelease Release(string version)
        {
            return new UpdateRelease { Version = new Version(version), Tag = "v" + version,
                Notes = "合成版本说明：新增功能与问题修复。\r\n仅用于测试，不含聊天内容。",
                PageUrl = "https://github.com/synthetic/example/releases/tag/v" + version,
                Package = new UpdateAsset { Name = "synthetic.zip", Size = 12345678 } };
        }

        private static PreparedUpdate Package()
        { return new PreparedUpdate { DirectoryPath = "synthetic-no-files", SessionDirectory = "synthetic-session", Version = new Version(0, 7, 0) }; }

        private static void Wait(Task task)
        {
            Stopwatch deadline = Stopwatch.StartNew();
            while (!task.IsCompleted && deadline.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(1); }
            Check(task.IsCompleted, "synthetic operation completed without deadlock");
            task.GetAwaiter().GetResult();
            Application.DoEvents();
        }

        [STAThread]
        public static int Main()
        {
            string directory = Path.Combine(Path.GetTempPath(), "WechatSyntheticUpdateUi-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                TestSettings(directory);
                TestSchedule();
                TestManualAndSkip();
                TestFailuresAndConcurrency();
                TestDownloadAndInstall();
                TestDownloadCancellation();
                TestChannels();
                TestForm();
                Console.WriteLine("PASS: " + assertions + " update UI/settings/controller assertions (synthetic providers only).");
                return 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
            finally { Directory.Delete(directory, true); }
        }

        private static void TestSettings(string directory)
        {
            string path = Path.Combine(directory, "update-settings.json");
            UpdateSettings settings = UpdateSettings.Load(path);
            Check(settings.AutoCheck && settings.LastCheckUtc == null && settings.Channel == UpdateChannel.Auto, "missing preferences enable automatic checks and auto source");
            settings.AutoCheck = false;
            settings.Channel = UpdateChannel.Gitee;
            settings.SkippedVersion = "0.7.0.0";
            settings.LastCheckUtc = new DateTime(2026, 11, 29, 1, 2, 3, DateTimeKind.Utc);
            string error;
            Check(settings.Save(path, out error) && error == null, "preferences save");
            UpdateSettings loaded = UpdateSettings.Load(path);
            Check(!loaded.AutoCheck && loaded.SkippedVersion == settings.SkippedVersion
                && loaded.LastCheckUtc == settings.LastCheckUtc && loaded.Channel == UpdateChannel.Gitee, "preferences roundtrip in UTC with channel");
            settings.AutoCheck = true;
            Check(settings.Save(path, out error) && UpdateSettings.Load(path).AutoCheck, "atomic replacement updates existing preferences");
            Check(Directory.GetFiles(directory, "*.tmp").Length == 0, "atomic writes leave no temporary settings");
            File.WriteAllText(path, "{\"Version\":1,\"AutoCheck\":true,\"SkippedVersion\":\"0.7.1.0\"}");
            loaded = UpdateSettings.Load(path);
            Check(loaded.AutoCheck && loaded.Channel == UpdateChannel.Auto && loaded.SkippedVersion == "0.7.1.0" && loaded.LoadError == null,
                "old preferences without channel migrate to auto without losing choices");
            File.WriteAllText(path, "{\"Version\":1,\"AutoCheck\":true,\"Channel\":\"Untrusted\"}");
            loaded = UpdateSettings.Load(path);
            Check(!loaded.AutoCheck && loaded.Channel == UpdateChannel.Auto && loaded.LoadError != null, "invalid saved channel fails closed");
            File.WriteAllText(path, "{bad synthetic JSON");
            loaded = UpdateSettings.Load(path);
            Check(!loaded.AutoCheck && !String.IsNullOrEmpty(loaded.LoadError), "corrupt settings pause auto checks with warning");
            Check(!settings.Save(directory, out error) && !String.IsNullOrEmpty(error), "save failure is reported without throwing");
            Check(File.ReadAllText(path) == "{bad synthetic JSON", "failed unrelated save preserves original file");
        }

        private static void TestSchedule()
        {
            Harness h = new Harness(); h.Start(); h.Controller.Tick();
            Check(h.Checks == 1 && h.Shows == 1 && h.Downloads == 0, "due startup check prompts without downloading");
            h.Controller.Tick();
            Check(h.Checks == 1, "repeated timer ticks do not duplicate checks");
            h.Now = h.Now.AddYears(2); h.Milliseconds += 1000; h.Controller.Tick();
            Check(h.Checks == 1, "forward wall clock jump does not cause repeated checks");
            h.Now = h.Now.AddYears(-4); h.Milliseconds += 24L * 60 * 60 * 1000; h.Controller.Tick();
            Check(h.Checks == 2 && h.Shows == 1, "monotonic daily check survives clock rollback without repeat reminder");
            h.Controller.SetAutoCheck(false); h.Milliseconds += 24L * 60 * 60 * 1000; h.Controller.Tick();
            Check(h.Checks == 2, "disabled automatic checking is silent");
            Wait(h.Controller.StopAsync());

            Harness recent = new Harness(); recent.Settings.LastCheckUtc = recent.Now.AddHours(-23); recent.Start(); recent.Controller.Tick();
            Check(recent.Checks == 0, "restart within a day respects persisted check time");
            recent.Milliseconds += 60L * 60 * 1000; recent.Controller.Tick();
            Check(recent.Checks == 1, "remaining daily interval is honored");
            Wait(recent.Controller.StopAsync());

            Harness future = new Harness(); future.Settings.LastCheckUtc = future.Now.AddDays(7); future.Start(); future.Controller.Tick();
            Check(future.Checks == 1, "future persisted timestamp cannot block checks forever");
            Wait(future.Controller.StopAsync());
        }

        private static void TestManualAndSkip()
        {
            Harness h = new Harness(); h.Settings.SkippedVersion = "0.7.0"; h.Start(); h.Controller.Tick();
            Check(h.Checks == 1 && h.Shows == 0 && h.Downloads == 0, "skipped version does not automatically prompt or download");
            h.Controller.SetAutoCheck(false); Wait(h.Controller.CheckAsync(true));
            Check(h.Shows == 1 && h.Checks == 2 && h.Controller.Release != null, "manual check ignores skip and automatic disable");
            h.Controller.SkipVersion();
            Check(h.Settings.SkippedVersion == "0.7.0.0", "skip persists normalized version");
            Wait(h.Controller.StopAsync());
            foreach (string version in new[] { "0.5.3", "0.6.0", "0.6.0.0" })
            {
                Harness old = new Harness(); old.Latest = Release(version); old.Start(); old.Controller.Tick();
                Check(old.Controller.Stage == UpdateStage.Current && old.Controller.Release == null && old.Shows == 0,
                    "same or old stable version has no downgrade and no automatic prompt");
                Wait(old.Controller.CheckAsync(true));
                Check(old.Shows == 1 && old.Controller.Status.Contains("无需更新"), "manual no-update result is visible");
                Wait(old.Controller.StopAsync());
            }
        }

        private static void TestFailuresAndConcurrency()
        {
            Harness failed = new Harness(); failed.SaveError = "synthetic save error";
            failed.Checking = token => { throw new UpdateException("SYNTHETIC_OFFLINE", "合成网络不可用"); };
            failed.Start(); failed.Controller.Tick(); failed.Controller.Tick();
            Check(failed.Checks == 1 && failed.Shows == 0 && failed.Controller.Stage == UpdateStage.Error,
                "background network failure is silent and throttled");
            Check(failed.Controller.SettingsWarning == failed.SaveError, "preference failure remains visible without request loop");
            Wait(failed.Controller.CheckAsync(true));
            Check(failed.Checks == 2 && failed.Shows == 1, "manual retry is allowed after network failure");
            Wait(failed.Controller.StopAsync());

            Harness pending = new Harness(); var response = new TaskCompletionSource<UpdateRelease>();
            pending.Checking = token => response.Task; pending.Start(); pending.Controller.Tick();
            Task manual = pending.Controller.CheckAsync(true); pending.Controller.Tick();
            Check(pending.Checks == 1 && pending.Controller.IsBusy && pending.Shows == 1, "manual and background share one in-flight check");
            response.SetResult(pending.Latest); Wait(manual);
            Check(!pending.Controller.IsBusy, "completed check releases busy state");
            Check(pending.Shows == 1, "manual viewing of in-flight background check prevents duplicate prompt");
            Wait(pending.Controller.StopAsync());
        }

        private static void TestDownloadAndInstall()
        {
            Harness h = new Harness(); h.Start(); Wait(h.Controller.CheckAsync(true));
            Wait(h.Controller.InstallAsync(true));
            Check(h.Installs == 0 && h.Downloads == 0, "checking alone never starts install or download");
            Wait(h.Controller.DownloadAsync());
            Check(h.Downloads == 1 && h.Installs == 0 && h.Controller.Stage == UpdateStage.Ready,
                "explicit download ends at confirmation-ready state");
            Wait(h.Controller.InstallAsync(false));
            Check(h.Installs == 0 && h.Ready == 0, "declined restart cannot invoke installer");
            var ready = new TaskCompletionSource<int>(); h.Installing = token => ready.Task;
            Task installing = h.Controller.InstallAsync(true);
            Check(h.Installs == 1 && h.Ready == 0 && !h.Controller.InstallationCommitted, "shutdown waits for helper-ready handshake");
            ready.SetResult(0); Wait(installing);
            Check(h.Ready == 1 && h.Controller.InstallationCommitted, "successful helper handoff triggers one graceful shutdown");
            Wait(h.Controller.StopAsync());
            Check(h.Cleanups == 0, "committed installer retains its staging package");
        }

        private static void TestDownloadCancellation()
        {
            Harness h = new Harness(); var response = new TaskCompletionSource<PreparedUpdate>();
            CancellationToken observed = CancellationToken.None;
            h.Downloading = token => { observed = token; return response.Task; };
            h.Start(); Wait(h.Controller.CheckAsync(true)); Task downloading = h.Controller.DownloadAsync();
            h.Controller.Cancel();
            Check(observed.IsCancellationRequested && !downloading.IsCompleted, "cancel signals downloader and waits cleanup");
            response.SetResult(Package()); Wait(downloading);
            Check(h.Cleanups == 1 && h.Installs == 0 && h.Controller.Stage == UpdateStage.Available,
                "late completed canceled package is cleaned and never installed");
            Wait(h.Controller.StopAsync());

            Harness exit = new Harness(); var pending = new TaskCompletionSource<PreparedUpdate>();
            exit.Downloading = token => pending.Task; exit.Start(); Wait(exit.Controller.CheckAsync(true)); exit.Controller.DownloadAsync();
            Task stopping = exit.Controller.StopAsync();
            Check(!stopping.IsCompleted, "application exit waits pending network task");
            pending.SetResult(Package()); Wait(stopping);
            Check(exit.Cleanups == 1 && exit.Ready == 0, "exit cleans downloaded package without installer handoff");
        }

        private static IEnumerable<Control> Descendants(Control parent)
        { foreach (Control child in parent.Controls) { yield return child; foreach (Control nested in Descendants(child)) yield return nested; } }

        private static void TestChannels()
        {
            Harness h = new Harness(); h.Latest.Source = UpdateChannel.Gitee; h.Start();
            h.Controller.SetChannel(UpdateChannel.Gitee);
            Check(h.Settings.Channel == UpdateChannel.Gitee && h.Saves == 1 && h.Checks == 0, "channel saves without implicit request or download");
            Wait(h.Controller.CheckAsync(true));
            h.Controller.SetChannel(UpdateChannel.GitHub);
            Check(h.Controller.Release == null && h.Controller.Stage == UpdateStage.Idle && h.Controller.Progress == null,
                "changing source discards stale available release until recheck");
            h.Controller.SetChannel((UpdateChannel)999);
            Check(h.Controller.Channel == UpdateChannel.GitHub, "invalid channel cannot alter controller");
            var checkedRelease = new TaskCompletionSource<UpdateRelease>();
            h.Checking = token => checkedRelease.Task;
            Task checking = h.Controller.CheckAsync(true);
            h.Controller.SetChannel(UpdateChannel.Gitee);
            Check(!h.Controller.CanChangeChannel && h.Controller.Channel == UpdateChannel.GitHub, "source cannot change during in-flight check");
            checkedRelease.SetResult(h.Latest); Wait(checking);
            Wait(h.Controller.DownloadAsync());
            h.Controller.SetChannel(UpdateChannel.Gitee);
            Check(!h.Controller.CanChangeChannel && h.Controller.Channel == UpdateChannel.GitHub, "source cannot change after package prepared");
            Wait(h.Controller.StopAsync());

            foreach (Version version in new Version[] { null, new Version(0, 5, 3) })
            {
                Harness partial = new Harness();
                partial.Latest = new UpdateRelease { Version = version, CheckWarning = "合成 Gitee 尚未确认", Source = UpdateChannel.GitHub };
                partial.Start(); Wait(partial.Controller.CheckAsync(true));
                Check(partial.Controller.Release == null && partial.Controller.CheckWarning == partial.Latest.CheckWarning
                    && partial.Controller.Status.Contains("尚未确认") && !partial.Controller.Status.Contains("已是最新"),
                    "partial metadata failures never claim a globally latest version");
                Wait(partial.Controller.StopAsync());
            }
        }

        private static void TestForm()
        {
            Harness h = new Harness(); h.Start(); Wait(h.Controller.CheckAsync(true));
            using (UpdateForm form = new UpdateForm(h.Controller))
            {
                TextBox notes = Descendants(form).OfType<TextBox>().Single(control => control.AccessibleName == "更新版本说明");
                TextBox status = Descendants(form).OfType<TextBox>().Single(control => control.AccessibleName == "更新状态");
                form.Show(); Application.DoEvents();
                foreach (Size size in new[] { form.Size, form.MinimumSize })
                {
                    form.Size = size; form.PerformLayout(); Application.DoEvents();
                    Rectangle notesBounds = notes.RectangleToScreen(notes.ClientRectangle);
                    Rectangle statusBounds = status.RectangleToScreen(status.ClientRectangle);
                    Check(notesBounds.Bottom <= statusBounds.Top && notes.ClientSize.Height >= notes.Font.Height * 2,
                        "release notes retain two readable lines without overlapping status at normal/minimum size");
                    foreach (Button button in Descendants(form).OfType<Button>().Where(value => value.Visible))
                    {
                        Rectangle actual = button.RectangleToScreen(button.ClientRectangle), visible = actual;
                        for (Control parent = button.Parent; parent != null; parent = parent.Parent)
                            visible = Rectangle.Intersect(visible, parent.RectangleToScreen(parent.ClientRectangle));
                        Check(actual.Width <= visible.Width + 1 && actual.Height <= visible.Height + 1,
                            "update action fully reachable at normal/minimum size: " + button.Text);
                        Check(button.Font.SizeInPoints >= 10, "update actions use clear scalable font");
                    }
                }
                Check(notes.ReadOnly && notes.Multiline && notes.ScrollBars == ScrollBars.Vertical
                    && notes.ContextMenuStrip != null && notes.Text.Contains("合成版本说明"),
                    "release notes remain scrollable, selectable and copyable");
                notes.Select(2, 5);
                h.Controller.SetAutoCheck(false);
                Check(notes.SelectionStart == 2 && notes.SelectionLength == 5, "unrelated render preserves selected release-note text");
                h.Controller.SetAutoCheck(true);
                Check(Descendants(form).OfType<CheckBox>().Single().Checked, "automatic check switch reflects settings");
                ComboBox channels = Descendants(form).OfType<ComboBox>().Single(control => control.AccessibleName == "更新渠道");
                Check(channels.Items.Count == 3 && channels.SelectedIndex == (int)UpdateChannel.Auto && channels.Enabled,
                    "source selector offers automatic and two explicit sources");
                channels.SelectedIndex = (int)UpdateChannel.Gitee; Application.DoEvents();
                Check(h.Controller.Channel == UpdateChannel.Gitee && h.Controller.Release == null, "source selector saves and clears stale release");
                var pending = new TaskCompletionSource<UpdateRelease>(); h.Checking = token => pending.Task;
                Task checking = h.Controller.CheckAsync(true);
                Check(!channels.Enabled, "source selector disabled during request");
                h.Latest.Source = UpdateChannel.Gitee; pending.SetResult(h.Latest); Wait(checking);
                TextBox version = Descendants(form).OfType<TextBox>().Single(control => control.AccessibleName == "更新版本与大小");
                Check(channels.Enabled && version.Text.Contains("Gitee"), "version panel reports checked source");
                Wait(h.Controller.DownloadAsync());
                Check(!channels.Enabled, "source selector stays disabled for prepared update");
                form.AllowClose = true; form.Close();
            }
            Wait(h.Controller.StopAsync());
        }
    }
}
