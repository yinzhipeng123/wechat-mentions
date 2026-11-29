using System;
using System.Drawing;
using System.IO;
using System.Linq;

namespace WechatMentions
{
    internal static class DesktopPetTests
    {
        private static int assertions;

        private static void Assert(bool condition, string name)
        {
            assertions++;
            if (!condition) throw new Exception("FAILED: " + name);
        }

        public static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "WechatDesktopPetTests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                TestSettings(root);
                TestFirstRunAndRestart(root);
                TestSchedule();
                TestRemindersAndGreeting();
                TestPersistentProgressAndClock(root);
                TestConfigurationAndStop();
                Console.WriteLine("PASS: " + assertions + " desktop pet assertions (settings, schedule, reminders, greeting).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
                return 1;
            }
            finally
            {
                try { Directory.Delete(root, true); } catch (IOException) { }
            }
        }

        private static void TestSettings(string root)
        {
            string path = Path.Combine(root, "pet-settings.json");
            AppSettings legacy = new AppSettings { AlwaysVisible = false, ButtonPosition = new Point(123, 456) };
            PetSettings defaults = PetSettings.Load(path, legacy);
            Assert(defaults.Enabled && defaults.Visibility == PetVisibility.WhenWeChat, "legacy visibility migration");
            Assert(defaults.WorkStart == new TimeSpan(9, 0, 0) && defaults.SleepStart == new TimeSpan(17, 0, 0), "default work schedule");
            Assert(defaults.FeedTimes.SequenceEqual(new[] { new TimeSpan(10, 30, 0), new TimeSpan(15, 0, 0) }), "default feed times");
            Assert(defaults.CompanionSeconds == 300, "default companion duration");
            defaults.Enabled = false;
            defaults.Visibility = PetVisibility.Hidden;
            defaults.FeedTimes = new System.Collections.Generic.List<TimeSpan> { new TimeSpan(8, 5, 0), new TimeSpan(19, 45, 0) };
            string error;
            Assert(defaults.Save(path, out error), "pet settings save");
            PetSettings restored = PetSettings.Load(path);
            Assert(!restored.Enabled && restored.Visibility == PetVisibility.Hidden, "pet settings round trip");
            Assert(restored.FeedTimes.SequenceEqual(defaults.FeedTimes), "feed times round trip");
            File.WriteAllText(path, "{\"Version\":1,\"Visibility\":\"bad\"}");
            PetSettings corrupt = PetSettings.Load(path);
            Assert(corrupt.LoadError != null && !corrupt.Enabled && corrupt.Visibility == PetVisibility.Always, "corrupt settings fallback keeps new-install default off");
            AppSettings loadedLegacy = AppSettings.Load(Path.Combine(root, "missing-legacy.ini"));
            loadedLegacy.ButtonPosition = legacy.ButtonPosition;
            loadedLegacy.AlwaysVisible = true;
            PetSettings migrated = PetSettings.FromLegacy(loadedLegacy);
            Assert(migrated.Visibility == PetVisibility.Always, "legacy always-visible migration");
            Assert(loadedLegacy.ButtonPosition == new Point(123, 456), "legacy position remains separate");
            PetSettings fresh = PetSettings.Load(Path.Combine(root, "fresh-settings.json"));
            Assert(!fresh.Enabled && fresh.Visibility == PetVisibility.Always, "new install is disabled until explicitly enabled");
            string legacyPath = Path.Combine(root, "legacy.ini");
            File.WriteAllText(legacyPath, "alwaysVisible=false\nx=45\ny=99\n");
            AppSettings realLegacy = AppSettings.Load(legacyPath);
            PetSettings migratedLegacy = PetSettings.Load(Path.Combine(root, "migrated.json"), realLegacy);
            Assert(migratedLegacy.Visibility == PetVisibility.WhenWeChat && realLegacy.ButtonPosition == new Point(45, 99), "real old settings preserve position and visibility");
            string blocked = Path.Combine(root, "target-is-directory");
            Directory.CreateDirectory(blocked);
            Assert(!fresh.Save(blocked, out error), "settings write failure returned");
            Assert(!Directory.GetFiles(root, "target-is-directory.*.tmp").Any(), "settings failed-save temporary file removed");
            fresh.WorkStart = new TimeSpan(18, 0, 0);
            Assert(!fresh.Save(path, out error) && error.Contains("时间"), "invalid schedule rejected without overwriting");
        }

        private static void TestSchedule()
        {
            PetSettings settings = new PetSettings { Enabled = true };
            DesktopPetController controller = new DesktopPetController(settings);
            DateTime fridayBefore = new DateTime(2026, 11, 27, 8, 59, 59, DateTimeKind.Local);
            DesktopPetSnapshot snapshot = controller.Tick(fridayBefore);
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping && snapshot.VisualState == DesktopPetVisualState.Sleeping, "before work sleeps");
            snapshot = controller.Tick(fridayBefore.Date.AddHours(9));
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Working && snapshot.VisualState == DesktopPetVisualState.Working, "work start wakes");
            snapshot = controller.Tick(fridayBefore.Date.AddHours(16).AddMinutes(59).AddSeconds(59));
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Working, "before sleep remains working");
            snapshot = controller.Tick(fridayBefore.Date.AddHours(17));
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping, "sleep start returns nest");
            snapshot = controller.Tick(new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Local));
            Assert(snapshot.IsWeekend && snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping, "weekend sleeps");
        }

        private static void TestFirstRunAndRestart(string root)
        {
            // Use independent files to model first install, a later position
            // write by the legacy settings owner, and the next application run.
            string appPath = Path.Combine(root, "new-install-settings.ini");
            string petPath = Path.Combine(root, "new-install-pet-settings.json");
            AppSettings app = AppSettings.Load(appPath);
            PetSettings first = PetSettings.Load(petPath, null);
            string error;
            Assert(!first.Enabled && first.Visibility == PetVisibility.Always && first.Save(petPath, out error),
                "first install immediately persists disabled desktop pet preferences");
            app.ButtonPosition = new Point(87, 212);
            Assert(app.Save(appPath), "first drag persists a legacy position");
            AppSettings secondApp = AppSettings.Load(appPath);
            PetSettings second = PetSettings.Load(petPath, secondApp);
            Assert(second.Visibility == PetVisibility.Always && secondApp.ButtonPosition == new Point(87, 212),
                "persisted pet preference survives first drag and restart despite legacy default");

            string fallbackPet = Path.Combine(root, "unwritten-initial-pet.json");
            secondApp.AlwaysVisible = first.Visibility == PetVisibility.Always;
            Assert(secondApp.Save(appPath), "synchronized legacy fallback persists");
            Assert(PetSettings.Load(fallbackPet, AppSettings.Load(appPath)).Visibility == PetVisibility.Always,
                "synced legacy fallback retains desktop visibility if initial pet save was unavailable");

            string migratedPet = Path.Combine(root, "old-install-pet.json");
            AppSettings oldApp = new AppSettings { AlwaysVisible = false, ButtonPosition = new Point(92, 47) };
            PetSettings oldPet = PetSettings.Load(migratedPet, oldApp);
            Assert(oldPet.Save(migratedPet, out error), "old-install migration persists pet preferences");
            Assert(PetSettings.Load(migratedPet).Visibility == PetVisibility.WhenWeChat && oldApp.ButtonPosition == new Point(92, 47),
                "old-install first-run migration retains original visibility and position");

            DateTime feedingTime = new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Local);
            using (DesktopPetController pet = new DesktopPetController(new PetSettings { Enabled = true }, () => feedingTime))
            {
                int reminders = 0;
                pet.ReminderRaised += delegate { reminders++; };
                DesktopPetSnapshot fed = pet.Feed();
                Assert(fed.Overlay == DesktopPetOverlay.Feeding && !fed.IsHungry && reminders == 0,
                    "direct tray feeding at a due slot never emits a stale hunger notification");
                pet.Tick();
                Assert(reminders == 0, "next timer tick cannot remind for a directly fed meal");
            }
        }

        private static void TestRemindersAndGreeting()
        {
            PetSettings settings = new PetSettings { Enabled = true, CompanionSeconds = 300 };
            DesktopPetController controller = new DesktopPetController(settings);
            int reminders = 0;
            controller.ReminderRaised += delegate { reminders++; };
            DateTime morning = new DateTime(2026, 11, 27, 10, 29, 59, DateTimeKind.Local);
            DesktopPetSnapshot snapshot = controller.Tick(morning);
            Assert(!snapshot.IsHungry && reminders == 0, "before feed slot quiet");
            snapshot = controller.Tick(morning.AddSeconds(1));
            Assert(snapshot.IsHungry && snapshot.Overlay == DesktopPetOverlay.Hungry && reminders == 1, "feed reminder once");
            controller.Tick(morning.AddMinutes(1));
            Assert(reminders == 1, "repeated ticks do not duplicate reminder");
            snapshot = controller.Feed(morning.AddMinutes(2));
            Assert(!snapshot.IsHungry && snapshot.Overlay == DesktopPetOverlay.Feeding, "feeding clears pending slot");
            controller.Tick(morning.AddMinutes(3));
            Assert(!controller.Current.IsHungry, "feeding animation expires without hunger");
            DateTime afternoon = new DateTime(2026, 11, 27, 15, 0, 0, DateTimeKind.Local);
            controller.Tick(afternoon);
            Assert(reminders == 2 && controller.Current.IsHungry, "second slot reminds independently");
            DateTime nextDay = new DateTime(2026, 11, 28, 10, 30, 0, DateTimeKind.Local);
            controller.Tick(nextDay);
            Assert(reminders == 3, "next date can remind again");

            DateTime sleeping = new DateTime(2026, 11, 27, 18, 0, 0, DateTimeKind.Local);
            snapshot = controller.Click(sleeping);
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping && snapshot.Overlay == DesktopPetOverlay.Greeting &&
                snapshot.VisualState == DesktopPetVisualState.Greeting && snapshot.GreetingUntil == sleeping.AddSeconds(300), "sleeping click draws awake greeting");
            snapshot = controller.Tick(sleeping.AddMinutes(4));
            Assert(snapshot.Overlay == DesktopPetOverlay.Greeting, "greeting remains during companion time");
            snapshot = controller.Tick(sleeping.AddMinutes(5));
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping && snapshot.Overlay != DesktopPetOverlay.Greeting, "greeting returns to nest");

            DateTime work = new DateTime(2026, 11, 27, 11, 0, 0, DateTimeKind.Local);
            snapshot = controller.Click(work);
            Assert(snapshot.ScheduleMode == DesktopPetScheduleMode.Working && snapshot.Overlay != DesktopPetOverlay.Greeting, "working click does not change schedule");
        }

        private static void TestPersistentProgressAndClock(string root)
        {
            DateTime now = new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Local);
            PetSettings settings = new PetSettings { Enabled = true };
            string path = Path.Combine(root, "pet-state.json");
            PetActivityState activity = PetActivityState.Load(path);
            DesktopPetController first = new DesktopPetController(settings, () => now, activity);
            int reminders = 0;
            int mutations = 0;
            first.ReminderRaised += delegate { reminders++; };
            first.StateChanged += delegate { mutations++; string error; Assert(activity.Save(path, out error), "activity saved atomically"); };
            Assert(reminders == 0, "constructor does not fire reminders before subscription");
            first.Tick();
            Assert(reminders == 1 && mutations == 1, "first subscribed tick delivers current reminder");
            first.Feed();
            DateTime? animationUntil = first.Current.FeedingUntil;
            int mutationsAfterFeed = mutations;
            first.Feed();
            Assert(mutations == mutationsAfterFeed && first.Current.FeedingUntil == animationUntil, "repeated feed is idempotent including animation");
            first.Dispose();
            DesktopPetController restarted = new DesktopPetController(settings, () => now, PetActivityState.Load(path));
            int restartedReminders = 0;
            restarted.ReminderRaised += delegate { restartedReminders++; };
            restarted.Tick();
            Assert(!restarted.Current.IsHungry && restartedReminders == 0, "restart preserves fed meal and does not remind again");
            now = now.Date.AddHours(16).AddMinutes(49).AddSeconds(59);
            restarted.Tick();
            Assert(restartedReminders == 0 && restarted.Current.IsHungry, "resume keeps missed food pending without stale bubbles");
            now = now.AddSeconds(1);
            restarted.Tick();
            Assert(restartedReminders == 1, "bedtime reminder fires ten minutes before sleep");
            restarted.Tick();
            Assert(restartedReminders == 1, "bedtime reminder repeated tick deduplicated");
            string savedError;
            Assert(restarted.Activity.Save(path, out savedError), "bedtime progress persists");
            DesktopPetController bedtimeRestart = new DesktopPetController(settings, () => now, PetActivityState.Load(path));
            int bedtimeAgain = 0;
            bedtimeRestart.ReminderRaised += delegate { bedtimeAgain++; };
            bedtimeRestart.Tick();
            Assert(bedtimeAgain == 0, "bedtime restart does not repeat reminder");
            now = now.AddHours(2);
            bedtimeRestart.Click();
            Assert(bedtimeRestart.Current.VisualState == DesktopPetVisualState.Greeting, "evening wake visual visible");
            now = now.AddHours(-1);
            bedtimeRestart.Tick();
            Assert(bedtimeRestart.Current.VisualState == DesktopPetVisualState.Sleeping, "backwards clock ends temporary wake safely");

            now = new DateTime(2026, 11, 30, 9, 30, 0, DateTimeKind.Local);
            DesktopPetController resume = new DesktopPetController(settings, () => now);
            int resumeReminders = 0;
            resume.ReminderRaised += delegate { resumeReminders++; };
            resume.Tick();
            now = now.Date.AddHours(18);
            resume.Tick();
            Assert(resumeReminders == 0 && resume.Current.PendingFeedTimes.Count == 2, "long suspension never bursts missed reminders");
            now = now.Date.AddHours(10).AddMinutes(30);
            resume.Tick();
            Assert(resumeReminders == 0, "clock rollback does not replay an elapsed time slot");
            now = now.AddDays(1);
            resume.Tick();
            Assert(resumeReminders == 1, "next day has independent feed slot");

            string blocked = Path.Combine(root, "state-target-is-directory");
            Directory.CreateDirectory(blocked);
            Assert(!activity.Save(blocked, out savedError), "activity save failure reported");
            Assert(!Directory.GetFiles(root, "state-target-is-directory.*.tmp").Any(), "activity failure removes only own temporary file");
            File.WriteAllText(path, "{\"Version\":1,\"FedSlots\":[\"a-private-unexpected-value\"]}");
            Assert(PetActivityState.Load(path).LoadError != null, "activity validates restricted time-slot document");
            restarted.Dispose();
            bedtimeRestart.Dispose();
            resume.Dispose();
        }

        private static void TestConfigurationAndStop()
        {
            DateTime now = new DateTime(2026, 11, 27, 10, 30, 0, DateTimeKind.Local);
            PetSettings settings = new PetSettings { Enabled = false };
            DesktopPetController controller = new DesktopPetController(settings, () => now);
            int reminders = 0;
            int changes = 0;
            controller.ReminderRaised += delegate { reminders++; };
            controller.StateChanged += delegate { changes++; };
            controller.Tick();
            controller.Feed();
            controller.Click();
            Assert(reminders == 0 && changes == 0, "disabled pet does not remind or mutate daily feeding state");
            settings.Enabled = true;
            controller.Configure(settings);
            controller.Tick();
            Assert(reminders == 1, "reenabled current time slot can remind once");
            controller.Feed();
            settings.CompanionSeconds = 60;
            controller.Configure(settings);
            controller.Tick();
            Assert(!controller.Current.IsHungry && reminders == 1, "configuration preserves same-day progress");
            controller.ReturnToNest();
            Assert(controller.Current.VisualState == DesktopPetVisualState.Sleeping, "manual nest switches to sleeping");
            controller.Click();
            Assert(controller.Current.VisualState == DesktopPetVisualState.Greeting, "manual nap can be woken");
            now = now.AddMinutes(1);
            controller.Tick();
            Assert(controller.Current.VisualState == DesktopPetVisualState.Sleeping, "manual nap resumes after companion time");
            now = new DateTime(2026, 11, 30, 9, 0, 0, DateTimeKind.Local);
            controller.Tick();
            Assert(controller.Current.ScheduleMode == DesktopPetScheduleMode.Working, "manual nest expires for next work session");
            controller.Stop();
            int remindersBeforeStop = reminders;
            int changesBeforeStop = changes;
            now = now.Date.AddHours(15);
            controller.Tick();
            controller.Click();
            controller.Feed();
            controller.ReturnToNest();
            controller.Configure(settings);
            Assert(reminders == remindersBeforeStop && changes == changesBeforeStop, "stopped controller never dispatches events");
            controller.Dispose();
            controller.Dispose();
            Assert(true, "dispose is idempotent");
        }
    }
}
