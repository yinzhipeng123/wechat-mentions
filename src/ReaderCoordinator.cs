using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WechatMentions
{
    // One authenticated source reader at a time. Foreground work takes the next
    // slot after the current reader has cooperatively removed its snapshots.
    internal sealed class ReaderCoordinator
    {
        public static readonly ReaderCoordinator Shared = new ReaderCoordinator();
        private readonly object sync = new object();
        private readonly Queue<Waiter> foreground = new Queue<Waiter>();
        private readonly Queue<Waiter> background = new Queue<Waiter>();
        private bool occupied;

        private sealed class Waiter
        {
            public readonly TaskCompletionSource<IDisposable> Completion = new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token;
            public CancellationTokenRegistration Registration;
        }

        private sealed class Lease : IDisposable
        {
            private ReaderCoordinator owner;
            public Lease(ReaderCoordinator value) { owner = value; }
            public void Dispose()
            {
                ReaderCoordinator current = Interlocked.Exchange(ref owner, null);
                if (current != null) current.Release();
            }
        }

        public Task<IDisposable> EnterAsync(bool isForeground, CancellationToken cancellation)
        {
            lock (sync)
            {
                if (cancellation.IsCancellationRequested)
                {
                    var cancelled = new TaskCompletionSource<IDisposable>();
                    cancelled.SetCanceled();
                    return cancelled.Task;
                }
                if (!occupied)
                {
                    occupied = true;
                    return Task.FromResult<IDisposable>(new Lease(this));
                }
                Waiter waiter = new Waiter { Token = cancellation };
                waiter.Registration = cancellation.Register(() => waiter.Completion.TrySetCanceled());
                (isForeground ? foreground : background).Enqueue(waiter);
                return waiter.Completion.Task;
            }
        }

        private void Release()
        {
            lock (sync)
            {
                while (foreground.Count > 0 || background.Count > 0)
                {
                    Waiter waiter = (foreground.Count > 0 ? foreground : background).Dequeue();
                    waiter.Registration.Dispose();
                    if (waiter.Token.IsCancellationRequested || waiter.Completion.Task.IsCompleted)
                    {
                        waiter.Completion.TrySetCanceled();
                        continue;
                    }
                    if (waiter.Completion.TrySetResult(new Lease(this))) return;
                }
                occupied = false;
            }
        }
    }
}
