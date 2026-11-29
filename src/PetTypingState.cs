using System;
using System.Collections.Generic;

namespace WechatMentions
{
    // A frame contains only current key positions, never typed text or a sequence.
    internal sealed class PetTypingSnapshot
    {
        public bool Enabled { get; private set; }
        public IReadOnlyList<int> PressedKeys { get; private set; }

        internal PetTypingSnapshot(bool enabled, IEnumerable<int> keys)
        {
            Enabled = enabled;
            var unique = new SortedSet<int>();
            if (enabled && keys != null)
                foreach (int key in keys)
                    if (PetTypingState.IsSupportedKey(key)) unique.Add(key);
            PressedKeys = new List<int>(unique).AsReadOnly();
        }

        public bool IsPressed(int key)
        {
            foreach (int pressed in PressedKeys) if (pressed == key) return true;
            return false;
        }
    }

    // UI-thread state driven by a monotonic clock supplied by the host. A brief
    // release pulse makes a tap visible between animation frames. No input is
    // translated into characters, queued, persisted or sent anywhere.
    internal sealed class PetTypingState
    {
        internal const int NumberPadEnterKey = 256;
        internal const int FeedbackMilliseconds = 120;
        private const int KeyCount = NumberPadEnterKey + 1;
        private readonly bool[] held = new bool[KeyCount];
        private readonly long[] releaseUntil = new long[KeyCount];
        private long lastTime = -1;

        internal static bool IsSupportedKey(int key)
        { return key > 0 && key < 255 || key == NumberPadEnterKey; }

        internal void Accept(int key, bool down, long now)
        {
            if (!PrepareClock(now) || !IsSupportedKey(key)) return;
            // Pause commonly has no break packet. Treat it as a short tap so
            // a single press can never leave a paw held down indefinitely.
            if (key == 0x13 && down)
            {
                held[key] = false;
                releaseUntil[key] = Deadline(now);
                return;
            }
            if (down)
            {
                held[key] = true;
                releaseUntil[key] = 0;
            }
            else if (held[key])
            {
                held[key] = false;
                releaseUntil[key] = Deadline(now);
            }
        }

        internal PetTypingSnapshot Snapshot(long now, bool enabled)
        {
            if (!enabled || !PrepareClock(now))
            {
                Clear();
                return new PetTypingSnapshot(enabled, null);
            }
            var keys = new List<int>();
            for (int key = 1; key < KeyCount; key++)
            {
                if (held[key] || now < releaseUntil[key]) keys.Add(key);
                else releaseUntil[key] = 0;
            }
            return new PetTypingSnapshot(true, keys);
        }

        internal void Clear()
        {
            Array.Clear(held, 0, held.Length);
            Array.Clear(releaseUntil, 0, releaseUntil.Length);
            lastTime = -1;
        }

        private bool PrepareClock(long now)
        {
            if (now < 0) { Clear(); return false; }
            if (lastTime > now) Clear();
            lastTime = now;
            return true;
        }

        private static long Deadline(long now)
        { return now > Int64.MaxValue - FeedbackMilliseconds ? Int64.MaxValue : now + FeedbackMilliseconds; }
    }
}
