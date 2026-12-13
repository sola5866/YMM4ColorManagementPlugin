using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.RenderTargets;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal enum WindowsPreviewOwnerStatus
    {
        Inactive, Preparing, Active, Unavailable, Restoring, StandardRestored, RestartRequired, RestartToActivate
    }
    internal sealed partial class WindowsPreviewOwner
    {
        private static readonly object sharedGate = new();
        private static WindowsPreviewOwner? current;
        internal static WindowsPreviewOwner? Current
        {
            get
            {
                lock (sharedGate)
                {
                    return current;
                }
            }
        }
        internal static WindowsPreviewOwnerStatus Status
        {
            get; private set;
        }
        internal static bool HasAvailableTarget()
        {
            var owner = Current;
            if (owner is null)
            {
                return false;
            }

            lock (owner.gate)
            {
                return owner.committed && !owner.closing && owner.targets.Any(target =>
                    NativeDisplayTargets.Get(target) is { } binding && binding.Actual is not null && binding.Decision.IsAvailable);
            }
        }
        private long observationRevision;
        private readonly object gate = new();
        private readonly IWindowsDisplaySnapshotProvider snapshots = new WindowsDisplaySnapshotProvider();
        private readonly HashSet<object> targets = new(ReferenceEqualityComparer.Instance);
        private readonly TaskCompletionSource terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WindowsDisplayNotificationService? notifications;
        private readonly Dictionary<object, IDisposable> windows = new(ReferenceEqualityComparer.Instance);
        private INativePreviewTargetRegistration? nativeTargets;
        private bool committed, closing, finishing, terminalRequested;
        private int calls;
        private readonly List<Exception> failures = [];
        private readonly List<object> unconfirmed = [];
        private readonly Action refreshDisplay;

        internal WindowsPreviewOwner(Action refreshDisplay) => this.refreshDisplay = refreshDisplay;

        internal INativePreviewTargetRegistration NativeTargets =>
            nativeTargets ?? throw new InvalidOperationException("Native preview target registration is unavailable.");
        internal PreviewCommittedSettings CapturePreferences() => PreviewSettingsService.Current.Snapshot;
        internal Task TerminalCompletion => terminal.Task;
        internal bool ImageFailed
        {
            get
            {
                lock (gate)
                {
                    return failures.Count != 0;
                }
            }
        }
        internal bool IsClosing
        {
            get
            {
                lock (gate)
                {
                    return closing;
                }
            }
        }
        internal bool Start(out string reason)
        {
            try
            {
                lock (sharedGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Previous display owner has not terminated.");
                    }

                    current = this;
                }
                Status = WindowsPreviewOwnerStatus.Preparing;
                nativeTargets = new NativePreviewTargetConnection(new NativeDisplayTargets.Callbacks(this), RequireStartup);
                nativeTargets.Install();
                notifications = new WindowsDisplayNotificationService(Refresh, snapshots);
                lock (gate)
                {
                    RequireStartup();
                    committed = true;
                    Status = WindowsPreviewOwnerStatus.Active;
                    reason = "display-owner-active";
                    return true;
                }
            }
            catch (Exception error)
            {
                reason = "display-owner-prepare-failed:" + error.GetType().Name;
                Fail(error);
                Revoke();
                return false;
            }
        }
        private void RequireStartup()
        {
            if (IsClosing)
            {
                throw new InvalidOperationException("Direct preview startup is no longer available.");
            }
        }

        internal IDisposable? Enter(bool restoration)
        {
            lock (gate)
            {
                if (finishing || closing && !restoration)
                {
                    return null;
                }

                calls++;
                return new Use(this);
            }
        }
        private sealed class Use(WindowsPreviewOwner owner) : IDisposable
        {
            private WindowsPreviewOwner? held = owner;
            public void Dispose()
            {
                var value = Interlocked.Exchange(ref held, null);
                if (value is null)
                {
                    return;
                }

                lock (value.gate)
                {
                    value.calls--;
                }

                value.TryFinish();
            }
        }
        internal void PollDisplayForTests() => notifications!.PollForTests();
        internal PreviewDisplayRouteDecision Observe(IntPtr hwnd) => PreviewDisplayRoutePlanner.Resolve(snapshots.ReadLatest(hwnd));
        internal static bool DeferPendingObservation(object player)
        {
            var owner = Current;
            if (owner is null || owner.IsClosing)
            {
                return false;
            }

            var target = owner.nativeTargets?.TryGetTarget(player);
            if (target is null || NativeDisplayTargets.Get(target) is not { } binding || !ReferenceEquals(binding.Owner, owner))
            {
                return false;
            }

            var decision = owner.Observe(binding.Hwnd);
            binding.CapturePreferences();
            if (!binding.Preferences.Features.ColorDisplayEnabled)
            {
                binding.Decision = decision;
                Volatile.Write(ref binding.Confirmation, null);
                return false;
            }
            if (decision.Snapshot.Reason != WindowsDisplayObservation.PendingReason)
            {
                binding.Decision = decision;
                return false;
            }
            Volatile.Write(ref binding.Confirmation, null);
            return true;
        }
        internal void Track(object target)
        {
            lock (gate)
            {
                if (targets.Add(target) && NativeDisplayTargets.Get(target) is { } b && notifications is not null)
                {
                    windows.Add(target, notifications.RegisterWindow(b.Hwnd));
                }
            }
        }
        internal void RetainUnconfirmed(params object?[] resources)
        {
            lock (gate)
            {
                unconfirmed.AddRange(resources.OfType<object>());
            }
        }
        internal void Fail(Exception error)
        {
            lock (gate)
            {
                failures.Add(error);
            }

            Close(false);
        }
        public void Revoke() => Close(true);
        // 失敗時は新規受付だけを止め、終了通知を受けてから登録を解く。
        private void Close(bool requestTerminal)
        {
            var refresh = false;
            lock (gate)
            {
                terminalRequested |= requestTerminal;
                if (!closing)
                {
                    closing = true;
                    Interlocked.Increment(ref observationRevision);
                    Status = WindowsPreviewOwnerStatus.Restoring;
                    refresh = true;
                }
            }
            if (refresh)
            {
                refreshDisplay();
            }
            TryFinish();
        }
        internal static void Pulse(object player)
        {
            var target = Current?.nativeTargets?.TryGetTarget(player);
            if (target is null)
            {
                return;
            }

            var b = NativeDisplayTargets.Get(target);
            if (b is null)
            {
                return;
            }

            if (!b.Owner.IsClosing)
            {
                return;
            }

            using var use = b.Owner.Enter(true);
            if (use is null)
            {
                return;
            }

            try
            {
                NativeDisplayTargets.RestoreStock(target);
                b.Owner.Forget(target);
            }
            catch (Exception error) { b.Owner.Fail(error); throw; }
        }
        internal static void TargetDisposed(object target)
        {
            if (NativeDisplayTargets.Get(target) is { } binding)
            {
                binding.Owner.Forget(target);
            }
        }
        private void Forget(object target)
        {
            NativeDisplayTargets.Forget(target);
            IDisposable? window = null;
            lock (gate)
            {
                targets.Remove(target);
                if (windows.Remove(target, out var value))
                {
                    window = value;
                }
            }
            window?.Dispose();
            TryFinish();
        }
        private void Refresh()
        {
            if (!IsClosing)
            {
                Interlocked.Increment(ref observationRevision);
                refreshDisplay();
            }
        }
        internal static void EnsureStockFallback(object player)
        {
            var target = Current?.nativeTargets?.TryGetTarget(player);
            if (target is not null && NativeDisplayTargets.Get(target) is { ForceStock: false })
            {
                NativeDisplayTargets.RestoreStock(target);
            }
        }
        private void TryFinish()
        {
            lock (gate)
            {
                if (!terminalRequested || !closing || calls != 0 || targets.Count != 0 || finishing || unconfirmed.Count != 0)
                {
                    return;
                }

                finishing = true;
            }
            try
            {
                notifications?.Dispose();
                nativeTargets?.Dispose();
                lock (sharedGate)
                {
                    if (ReferenceEquals(current, this))
                    {
                        current = null;
                    }
                }

                Status = ImageFailed ? WindowsPreviewOwnerStatus.RestartRequired : WindowsPreviewOwnerStatus.StandardRestored;
                terminal.TrySetResult();
            }
            catch (Exception error)
            {
                Status = WindowsPreviewOwnerStatus.RestartRequired;
                terminal.TrySetException(error);
            }
        }
    }
}
