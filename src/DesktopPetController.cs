using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WechatMentions
{
    internal enum DesktopPetScheduleMode
    {
        Working,
        Sleeping
    }

    internal enum DesktopPetOverlay
    {
        Normal,
        Hungry,
        Greeting,
        Feeding
    }

    internal enum DesktopPetVisualState
    {
        Working,
        Sleeping,
        Hungry,
        Greeting,
        Feeding
    }

    internal enum PetReminderKind
    {
        Feed,
        Bedtime
    }

    internal sealed class PetReminderEventArgs : EventArgs
    {
        public DateTime When { get; private set; }
        public TimeSpan FeedTime { get; private set; }
        public string Message { get; private set; }
        public PetReminderKind Kind { get; private set; }

        public PetReminderEventArgs(DateTime when, TimeSpan feedTime, string message, PetReminderKind kind)
        {
            When = when;
            FeedTime = feedTime;
            Message = message;
            Kind = kind;
        }
    }

    internal sealed class DesktopPetSnapshot
    {
        public DateTime Now { get; private set; }
        public DesktopPetScheduleMode ScheduleMode { get; private set; }
        public DesktopPetOverlay Overlay { get; private set; }
        public DesktopPetVisualState VisualState { get; private set; }
        public bool IsWeekend { get; private set; }
        public bool IsHungry { get; private set; }
        public DateTime? GreetingUntil { get; private set; }
        public DateTime? FeedingUntil { get; private set; }
        public IReadOnlyList<TimeSpan> PendingFeedTimes { get; private set; }

        internal DesktopPetSnapshot(DateTime now, DesktopPetScheduleMode mode, DesktopPetOverlay overlay,
            bool weekend, bool hungry, DateTime? greetingUntil, DateTime? feedingUntil, IEnumerable<TimeSpan> pending)
        {
            Now = now;
            ScheduleMode = mode;
            Overlay = overlay;
            IsWeekend = weekend;
            IsHungry = hungry;
            GreetingUntil = greetingUntil;
            FeedingUntil = feedingUntil;
            PendingFeedTimes = new List<TimeSpan>(pending ?? Enumerable.Empty<TimeSpan>()).AsReadOnly();
            VisualState = overlay == DesktopPetOverlay.Feeding ? DesktopPetVisualState.Feeding :
                overlay == DesktopPetOverlay.Greeting ? DesktopPetVisualState.Greeting :
                mode == DesktopPetScheduleMode.Sleeping ? DesktopPetVisualState.Sleeping :
                overlay == DesktopPetOverlay.Hungry ? DesktopPetVisualState.Hungry :
                DesktopPetVisualState.Working;
        }
    }

    // Pure time/state logic. It does not depend on WinForms, WeChat data, or a
    // worker thread; the host can call Tick from its existing UI timer.
    internal sealed class DesktopPetController : IDisposable
    {
        private PetSettings settings;
        private readonly Func<DateTime> clock;
        private readonly PetActivityState activity;
        private DateTime? greetingUntil;
        private DateTime? feedingUntil;
        private DateTime? lastTick;
        private bool stopped;
        private DesktopPetSnapshot snapshot;

        public event EventHandler<PetReminderEventArgs> ReminderRaised;
        public event EventHandler StateChanged;
        public DesktopPetSnapshot Current { get { return snapshot; } }
        public PetActivityState Activity { get { return activity; } }

        public DesktopPetController(PetSettings settings)
            : this(settings, delegate { return DateTime.Now; }) { }

        public DesktopPetController(PetSettings settings, Func<DateTime> clock)
            : this(settings, clock, new PetActivityState()) { }

        public DesktopPetController(PetSettings settings, PetActivityState activity)
            : this(settings, delegate { return DateTime.Now; }, activity) { }

        public DesktopPetController(PetSettings settings, Func<DateTime> clock, PetActivityState activity)
        {
            this.settings = (settings ?? new PetSettings()).Copy();
            this.settings.Validate();
            this.clock = clock ?? delegate { return DateTime.Now; };
            this.activity = activity ?? new PetActivityState();
            // Initial visuals are available immediately, but reminders are left
            // for the first Tick so the host can subscribe before they fire.
            snapshot = BuildSnapshot(this.clock());
        }

        public DesktopPetSnapshot Tick()
        {
            return Tick(clock());
        }

        public DesktopPetSnapshot Tick(DateTime now)
        {
            return Advance(now, true);
        }

        private DesktopPetSnapshot Advance(DateTime now, bool raiseReminders)
        {
            if (stopped) return snapshot;
            now = DateTime.SpecifyKind(now, DateTimeKind.Local);
            if (lastTick.HasValue && (now < lastTick.Value || now.Date != lastTick.Value.Date))
            {
                // A backwards clock correction never extends a temporary
                // greeting indefinitely; persisted time-slot keys stay intact.
                greetingUntil = null;
                feedingUntil = null;
            }
            lastTick = now;
            if (greetingUntil.HasValue && now >= greetingUntil.Value) greetingUntil = null;
            if (feedingUntil.HasValue && now >= feedingUntil.Value) feedingUntil = null;
            bool changed = activity.Prune(now);
            if (activity.ManualNestUntil.HasValue && now >= activity.ManualNestUntil.Value)
            { activity.ManualNestUntil = null; changed = true; }
            if (changed) NotifyStateChanged();
            if (raiseReminders && settings.Enabled) RaiseDueReminders(now);
            snapshot = BuildSnapshot(now);
            return snapshot;
        }

        public DesktopPetSnapshot Configure(PetSettings proposed)
        {
            if (stopped) return snapshot;
            PetSettings next = (proposed ?? new PetSettings()).Copy();
            next.Validate();
            settings = next;
            if (!settings.Enabled) { greetingUntil = null; feedingUntil = null; }
            return Advance(clock(), false);
        }

        public DesktopPetSnapshot Click()
        {
            return Click(clock());
        }

        public DesktopPetSnapshot Click(DateTime now)
        {
            if (stopped || !settings.Enabled) return snapshot;
            Advance(now, false);
            if (snapshot.ScheduleMode == DesktopPetScheduleMode.Sleeping)
            {
                greetingUntil = now.AddSeconds(settings.CompanionSeconds);
                // An explicit wake lasts for one companion session. Keep a
                // manual nap deadline so the pet goes back to that nest later.
            }
            snapshot = BuildSnapshot(now);
            return snapshot;
        }

        public DesktopPetSnapshot Feed()
        {
            return Feed(clock());
        }

        public DesktopPetSnapshot Feed(DateTime now)
        {
            if (stopped || !settings.Enabled) return snapshot;
            Advance(now, false);
            List<TimeSpan> pending = PendingFeedTimes(now);
            foreach (TimeSpan slot in pending)
            {
                activity.FedSlots.Add(SlotKey(now.Date, slot));
                activity.RemindedSlots.Add(SlotKey(now.Date, slot));
            }
            if (pending.Count > 0)
            {
                feedingUntil = now.AddSeconds(2);
                NotifyStateChanged();
            }
            snapshot = BuildSnapshot(now);
            return snapshot;
        }

        public DesktopPetSnapshot ReturnToNest()
        {
            return ReturnToNest(clock());
        }

        public DesktopPetSnapshot ReturnToNest(DateTime now)
        {
            if (stopped || !settings.Enabled) return snapshot;
            Advance(now, false);
            activity.ManualNestUntil = now.Date.AddDays(1).Add(settings.WorkStart);
            greetingUntil = null;
            feedingUntil = null;
            NotifyStateChanged();
            snapshot = BuildSnapshot(now);
            return snapshot;
        }

        private void RaiseDueReminders(DateTime now)
        {
            bool changed = false;
            TimeSpan? latest = null;
            foreach (TimeSpan slot in settings.FeedTimes.OrderBy(value => value))
            {
                if (now.TimeOfDay < slot) continue;
                string key = SlotKey(now.Date, slot);
                if (activity.FedSlots.Contains(key) || activity.RemindedSlots.Contains(key)) continue;
                changed |= activity.RemindedSlots.Add(key);
                // Computer sleep/resume and late startup do not create a burst
                // of stale bubbles. The food bowl still shows pending meals.
                if (now.TimeOfDay - slot < TimeSpan.FromMinutes(5)) latest = slot;
            }
            bool bedtime = false;
            string today = now.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            TimeSpan reminderTime = settings.SleepStart - TimeSpan.FromMinutes(10);
            if (!IsWeekend(now) && reminderTime >= TimeSpan.Zero && now.TimeOfDay >= reminderTime &&
                !activity.BedtimeRemindedDates.Contains(today))
            {
                changed |= activity.BedtimeRemindedDates.Add(today);
                bedtime = now.TimeOfDay < settings.SleepStart;
            }
            if (changed) NotifyStateChanged();
            if (latest.HasValue) RaiseReminder(new PetReminderEventArgs(now, latest.Value,
                "小猫该吃饭啦：" + latest.Value.ToString(@"hh\:mm", CultureInfo.InvariantCulture), PetReminderKind.Feed));
            if (bedtime) RaiseReminder(new PetReminderEventArgs(now, settings.SleepStart,
                "快下班啦，小猫准备回窝了。也记得收拾好工作，休息一下。", PetReminderKind.Bedtime));
        }

        private List<TimeSpan> PendingFeedTimes(DateTime now)
        {
            List<TimeSpan> result = new List<TimeSpan>();
            if (settings.FeedTimes == null) return result;
            foreach (TimeSpan slot in settings.FeedTimes.OrderBy(value => value))
                if (now.TimeOfDay >= slot && !activity.FedSlots.Contains(SlotKey(now.Date, slot))) result.Add(slot);
            return result;
        }

        private DesktopPetSnapshot BuildSnapshot(DateTime now)
        {
            bool weekend = IsWeekend(now);
            bool forcedNest = activity.ManualNestUntil.HasValue && now < activity.ManualNestUntil.Value;
            bool working = !weekend && !forcedNest && now.TimeOfDay >= settings.WorkStart && now.TimeOfDay < settings.SleepStart;
            DesktopPetScheduleMode mode = working ? DesktopPetScheduleMode.Working : DesktopPetScheduleMode.Sleeping;
            List<TimeSpan> pending = PendingFeedTimes(now);
            bool hungry = pending.Count > 0;
            DesktopPetOverlay overlay = DesktopPetOverlay.Normal;
            if (feedingUntil.HasValue && now < feedingUntil.Value) overlay = DesktopPetOverlay.Feeding;
            else if (greetingUntil.HasValue && now < greetingUntil.Value) overlay = DesktopPetOverlay.Greeting;
            else if (hungry) overlay = DesktopPetOverlay.Hungry;
            return new DesktopPetSnapshot(now, mode, overlay, weekend, hungry, greetingUntil, feedingUntil, pending);
        }

        private static string SlotKey(DateTime date, TimeSpan slot)
        {
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "|" +
                slot.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
        }

        private static bool IsWeekend(DateTime now)
        {
            return now.DayOfWeek == DayOfWeek.Saturday || now.DayOfWeek == DayOfWeek.Sunday;
        }

        private void RaiseReminder(PetReminderEventArgs args)
        {
            EventHandler<PetReminderEventArgs> handler = ReminderRaised;
            if (!stopped && settings.Enabled && handler != null) handler(this, args);
        }

        private void NotifyStateChanged()
        {
            EventHandler handler = StateChanged;
            if (!stopped && handler != null) handler(this, EventArgs.Empty);
        }

        public void Stop()
        {
            stopped = true;
            greetingUntil = null;
            feedingUntil = null;
        }

        public void Dispose()
        {
            Stop();
            ReminderRaised = null;
            StateChanged = null;
        }
    }
}
