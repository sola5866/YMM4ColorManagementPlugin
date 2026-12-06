using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Preview;
using YMM4ColorManagementPlugin.PluginApi.FileWriter;
using System.Diagnostics;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter;
using YMM4ColorManagementPlugin.Preview.Presentation;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Managed.Delivery;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using System.Numerics;
using YMM4ColorManagementPlugin.Preview.Settings;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Preview.Planning.Routes;
using YMM4ColorManagementPlugin.Preview.Ymm4Connections.InternalHooks.RenderTargets;
namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Adapter.Presentation
{
    internal enum WindowsPreviewOwnerStatus
    {
        Inactive, Preparing, Active, Unavailable, Restoring, StandardRestored, RestartRequired, RestartToActivate
    }
    internal sealed partial class WindowsPreviewOwner : IPreparedColorPreview, INativePreviewDisplay
    {
        private static readonly object sharedGate = new(); private static WindowsPreviewOwner? current;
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
        internal static bool SupportsNativePreview(long hostGeneration)
        {
            var owner = Current;
            if (owner is null)
            {
                return false;
            }

            lock (owner.gate)
            {
                if (!owner.committed || owner.closing || owner.hostGeneration != hostGeneration)
                {
                    return false;
                }
            }

            return owner.activation?.Presenter is IPreviewNativeDrawAdmission { IsNativeDrawCurrent: true };
        }
        internal static bool HasConfirmedDraw => Current is { } owner && owner.HasConfirmation(null);
        internal static bool HasConfirmedColorDraw(IColorManagementHost? host, IReadOnlyList<FrameStamp> frames) =>
         Current is { } owner && ReferenceEquals(owner.host, host) && owner.HasConfirmation(frames);
        internal static bool HasAvailableTarget(IColorManagementHost? host)
        {
            var owner = Current;
            if (owner is null || !ReferenceEquals(owner.host, host))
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
        private readonly bool startObservationPolling;
        private bool HasConfirmation(IReadOnlyList<FrameStamp>? frames)
        {
            object[] snapshot;
            lock (gate)
            {
                if (!committed || closing)
                {
                    return false;
                }

                snapshot = targets.ToArray();
            }
            var preferences = CapturePreferences();
            var settingsGeneration = preferences.Generation;
            var feature = preferences.FeatureSnapshot;
            if (!feature.Preferences.ColorDisplayEnabled)
            {
                return false;
            }

            var revision = Volatile.Read(ref observationRevision);
            return snapshot.Any(target => NativeDisplayTargets.Get(target) is { } binding &&
             Volatile.Read(ref binding.Confirmation) is { } confirmation && confirmation.ObservationRevision == revision &&
             confirmation.SettingsGeneration == settingsGeneration && confirmation.FeatureRevision == feature.Revision && confirmation.TargetGeneration == binding.Actual?.TargetGeneration &&
             confirmation.DisplayGeneration == binding.Decision.Generation && (frames is null || frames.Contains(confirmation.Frame)));
        }
        private readonly object gate = new(); private readonly IColorManagementHost host; private readonly PreviewOwnerActivation? activation; private readonly IWindowsDisplaySnapshotProvider snapshots;
        private readonly HashSet<object> targets = new(ReferenceEqualityComparer.Instance); private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously); private readonly TaskCompletionSource<PreviewOwnerTerminalResult> terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WindowsDisplayNotificationService? notifications; private readonly Dictionary<object, IDisposable> windows = new(ReferenceEqualityComparer.Instance); private INativePreviewTargetRegistration? nativeTargets; private INativePreviewDisplayRegistration? shared; private bool prepared, committed, closing, finishing, terminalRequested, startupRejected; private int calls; private readonly List<Exception> failures = []; private readonly List<object> unconfirmed = [];
        private static long directOwnerGeneration;
        private readonly long hostGeneration, ownerGeneration;
        private readonly Action? directRefresh;

        internal WindowsPreviewOwner(IColorManagementHost host, PreviewOwnerActivation? activation, IWindowsDisplaySnapshotProvider? snapshots = null,
            PreviewSettingsService? settings = null, bool startObservationPolling = true, Action? directRefresh = null)
        {
            this.host = host;
            this.activation = activation;
            this.directRefresh = directRefresh;
            hostGeneration = activation?.HostGeneration ?? ((IColorManagedTimelineDrawReads)host).HostGeneration;
            ownerGeneration = activation?.OwnerGeneration ?? Interlocked.Increment(ref directOwnerGeneration);
            this.snapshots = snapshots ?? new WindowsDisplaySnapshotProvider();
#if INTEGRATION_PREVIEW
            preferences = settings ?? new PreviewSettingsService();
#else
            preferences = settings ?? PreviewSettingsService.Current;
#endif
            Settings = preferences;
            this.startObservationPolling = startObservationPolling;
        }
        internal INativePreviewTargetRegistration NativeTargets =>
            nativeTargets ?? throw new InvalidOperationException("Native preview target registration is unavailable.");
        internal ManagedPresentationCreate CreatePresentation =>
            (snapshots as PreviewDisplayObservations)?.CreatePresentation ?? ManagedPresentationSlot.Create;
        private readonly PreviewSettingsService preferences;
        internal PreviewFeatureSettingsService Features => preferences.Features;
        internal PreviewCommittedSettings CapturePreferences() => preferences.Snapshot;
        internal void TraceStartup(string stage, string detail) => PreviewStartupTrace.Record(stage, hostGeneration, ownerGeneration, detail);
        public IPreviewSettingsService Settings
        {
            get;
        }
        public Task Completion => completion.Task; public Task<PreviewOwnerTerminalResult> TerminalCompletion => terminal.Task;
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
        bool INativePreviewDisplay.IsClosing => IsClosing;
        bool INativePreviewDisplay.SupportsNativePreview(long hostGeneration) => SupportsNativePreview(hostGeneration);
        bool INativePreviewDisplay.DeferPendingObservation(object player) => DeferPendingObservation(player);
        void INativePreviewDisplay.RestoreClosingTarget(object player) => Pulse(player);
        void INativePreviewDisplay.EnsureStandardTarget(object player) => EnsureStockFallback(player);
        bool INativePreviewDisplay.TryPrepare(HostObjectId source, ICompositeFramePresenter presenter,
            CompositeFrameInfo frame, TimelineFrameBounds bounds, object identity, IGraphicsDevicesAndContext devices,
            object player, Action<ID2D1Image, Action, Action> publish, DirectXCompositeFrameAcquire? nativeAcquire)
            => Prepare(source, presenter, frame, bounds, identity, devices, player, publish, nativeAcquire);
        void INativePreviewDisplay.DrawShadow(ID2D1DeviceContext6 context, ID2D1Bitmap1 target, ID2D1Image shadow,
            Vector2 offset, InterpolationMode interpolation) => DrawShadow(context, target, shadow, offset, interpolation);
        internal bool Prepare(out string reason)
        {
            try
            {
                if (directRefresh is null && activation?.Presenter is not IPreviewOwnerStartup { CanStartBeforeFirstPlayer: true })
                {
                    startupRejected = true;
                    Status = WindowsPreviewOwnerStatus.RestartToActivate;
                    reason = "display-requires-before-first-player";
                    return false;
                }
                lock (sharedGate)
                {
                    if (current is not null)
                    {
                        throw new InvalidOperationException("Previous display owner has not terminated.");
                    }

                    current = this;
                }
                Status = WindowsPreviewOwnerStatus.Preparing;
                var callbacks = new NativeDisplayTargets.Callbacks(this);
                if (directRefresh is not null)
                {
                    nativeTargets = new NativePreviewTargetConnection(callbacks, RequireDirectStartup);
                }
                else
                {
                    shared = (host as INativePreviewDrawHost ?? throw new NotSupportedException("Native preview drawing is unavailable.")).AttachDisplay(activation!, this);
                    nativeTargets = (host as INativePreviewTargetHost
                        ?? throw new NotSupportedException("Native preview targets are unavailable."))
                        .RegisterTargets(activation!, callbacks);
                }
                nativeTargets.Install();
                notifications = new WindowsDisplayNotificationService(new RefreshSource(this), snapshots, startPolling: startObservationPolling, settings: Settings as PreviewSettingsService, features: Features);
                prepared = true;
                reason = "display-owner-prepared";
                return true;
            }
            catch (Exception error) { reason = "display-owner-prepare-failed:" + error.GetType().Name; Fail(error); return false; }
        }
        private void RequireDirectStartup()
        {
            if (directRefresh is null || hostGeneration <= 0 || IsClosing)
            {
                throw new InvalidOperationException("Direct preview startup is no longer available.");
            }
        }

        public bool Commit(out string reason)
        {
            lock (gate)
            {
                if (!prepared || closing)
                {
                    reason = "display-owner-not-prepared";
                    return false;
                }
                if (directRefresh is null && activation?.Presenter is not IPreviewOwnerStartup { CanStartBeforeFirstPlayer: true })
                {
                    reason = "display-startup-changed";
                    return false;
                }
                committed = true;
                Status = WindowsPreviewOwnerStatus.Active;
                reason = "display-owner-active";
                return true;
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
        internal int CallsForTests
        {
            get
            {
                lock (gate)
                {
                    return calls;
                }
            }
        }
        private sealed class Use(WindowsPreviewOwner owner) : IDisposable
        {
            private WindowsPreviewOwner? held = owner; public void Dispose()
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

            completion.TrySetException(error);
            Close(false);
        }
        public void Abort() => Close(true);
        public void Revoke() => Close(true);
        // Fail は新規受付を直ちに止める。Prepare が返る前に例外が起きた場合も、
        // 終了を示す証拠の発行は、呼び出し側が Abort または Revoke を行った後に限る。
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

                shared?.RequestRefresh();
                directRefresh?.Invoke();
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
            if (b is null || !b.Owner.IsClosing)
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
        private sealed class RefreshSource(WindowsPreviewOwner owner) : IPreviewRefreshSource
        {
            public PreviewRefreshResult RequestRefresh(PreviewRefreshRequest request)
            {
                lock (owner.gate)
                {
                    if (owner.closing)
                    {
                        return PreviewRefreshResult.SourceInactive;
                    }
                }

                Interlocked.Increment(ref owner.observationRevision);
                owner.shared?.RequestRefresh();
                owner.directRefresh?.Invoke();
                return PreviewRefreshResult.Published;
            }
        }
        internal static void EnsureStockFallback(object player)
        {
            var target = Current?.nativeTargets?.TryGetTarget(player);
            if (target is not null && NativeDisplayTargets.Get(target) is not null)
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
            _ = Finish();
        }
        private async Task Finish()
        {
            try
            {
                notifications?.Dispose();
                nativeTargets?.Dispose();
                if (shared is not null)
                {
                    await shared.Close().ConfigureAwait(false);
                }

                lock (sharedGate)
                {
                    if (ReferenceEquals(current, this))
                    {
                        current = null;
                    }
                }

                Exception[] errors;
                lock (gate)
                {
                    errors = failures.ToArray();
                }

                if (errors.Length != 0)
                {
                    Status = WindowsPreviewOwnerStatus.RestartRequired;
                    terminal.TrySetResult(new(hostGeneration, ownerGeneration, PreviewOwnerTerminalOutcome.Isolated, "native-display-storage-isolated"));
                    completion.TrySetException(new AggregateException(errors));
                    return;
                }
                Status = startupRejected ? WindowsPreviewOwnerStatus.RestartToActivate : WindowsPreviewOwnerStatus.StandardRestored;
                terminal.TrySetResult(new(hostGeneration, ownerGeneration, PreviewOwnerTerminalOutcome.Completed, "stock-targets-restored"));
                completion.TrySetResult();
            }
            catch (Exception error) { Status = WindowsPreviewOwnerStatus.RestartRequired; terminal.TrySetResult(new(hostGeneration, ownerGeneration, PreviewOwnerTerminalOutcome.Unconfirmed, "display-terminal-unconfirmed")); completion.TrySetException(error); }
        }
    }
}
