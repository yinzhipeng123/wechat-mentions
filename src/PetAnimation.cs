using System;

namespace WechatMentions
{
    internal enum PetMotion { None, EnteringNest, LeavingNest }

    internal sealed class PetAnimationSnapshot
    {
        internal PetMotion Motion { get; private set; }
        internal float Progress { get; private set; }
        internal PetAnimationSnapshot(PetMotion motion, float progress)
        {
            Motion = motion;
            Progress = Single.IsNaN(progress) ? 0 : Math.Max(0, Math.Min(1, progress));
        }
    }

    // Monotonic presentation time is separate from the wall-clock work schedule.
    // The schedule remains authoritative, including after suspend or a clock change.
    internal sealed class PetAnimation
    {
        internal const long DurationMilliseconds = 1800;
        private bool initialized;
        private bool sleeping;
        private PetMotion motion;
        private long began;

        internal void Reset(DesktopPetVisualState state)
        {
            initialized = true;
            sleeping = state == DesktopPetVisualState.Sleeping;
            motion = PetMotion.None;
        }

        internal void SetTarget(DesktopPetVisualState state, long now, bool visible)
        {
            bool target = state == DesktopPetVisualState.Sleeping;
            if (!initialized || !visible) { Reset(state); return; }
            if (target == sleeping) return;
            PetAnimationSnapshot previous = Snapshot(now);
            float start = previous.Motion == PetMotion.None ? 0 : 1 - previous.Progress;
            sleeping = target;
            motion = target ? PetMotion.EnteringNest : PetMotion.LeavingNest;
            began = now - (long)(start * DurationMilliseconds);
        }

        internal PetAnimationSnapshot Snapshot(long now)
        {
            if (motion == PetMotion.None) return new PetAnimationSnapshot(PetMotion.None, 1);
            float progress = Math.Max(0, now - began) / (float)DurationMilliseconds;
            if (progress >= 1) { motion = PetMotion.None; return new PetAnimationSnapshot(PetMotion.None, 1); }
            return new PetAnimationSnapshot(motion, progress);
        }
    }
}
