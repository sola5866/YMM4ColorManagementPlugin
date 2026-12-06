// プレーヤーの HWND ごとに表示先と ICC の変化を観測し、最後に描いた状態との比較と標準描画用資源の貸し出しを行う。
using System.Windows.Threading;
using YMM4ColorManagementPlugin.Preview.DisplayState;
using YukkuriMovieMaker.Commons;
using YMM4ColorManagementPlugin.Preview.DisplayState.DisplayConfig;
using YMM4ColorManagementPlugin.Preview.DisplayState.MonitorIcc;
using YMM4ColorManagementPlugin.Preview.Rendering;

namespace YMM4ColorManagementPlugin.Preview.Presentation
{
    internal sealed class PlayerDisplay : IDisposable
    {
        internal static Func<nint, (string Identity, MonitorColorProfileDescriptor? Profile)>? ObserveForTests;

        internal sealed record Display(string Identity, MonitorColorProfileDescriptor? Profile);
        private readonly nint hwnd;
        private readonly DispatcherTimer timer;
        private readonly object resourcesGate = new();
        private readonly StandardIccDrawPool resources = new();
        private object? resourceSource;
        private IGraphicsDevicesAndContext? resourceGraphics;
        private nint resourceContext;
        private Display observation = new("unknown", null);
        private MonitorColorProfileDescriptor? profileRead;
        private Display? lastDrawn;
        private object? lastSource;
        private int closed;
        internal bool Closed => Volatile.Read(ref closed) != 0;
        internal Display Current => Volatile.Read(ref observation);

        internal PlayerDisplay(nint hwnd)
        {
            this.hwnd = hwnd;
            Observe();
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(350) };
            timer.Tick += Tick;
            timer.Start();
        }

        private void Tick(object? sender, EventArgs e) => Observe();

        private void Observe()
        {
            if (Closed || hwnd == 0)
            {
                return;
            }

            var before = WindowsDisplayConfigResolver.Resolve(hwnd);
            var profile = before.ActiveMode == PreviewDisplayModeKind.MonitorIccSdr
                ? PreviewMonitorColorManagement.TryGetCachedMonitorProfileForDisplay(hwnd, before, profileRead) : null;
            var identity = before.GenerationKey;
            if (profile is not null && WindowsDisplayConfigResolver.Resolve(hwnd).GenerationKey != identity)
            {
                return;
            }

            profileRead = profile;
            if (ObserveForTests is { } probe)
            {
                (identity, profile) = probe(hwnd);
            }

            var previous = Current;
            if (previous.Identity != identity || !MonitorColorProfileDescriptor.SameProfile(previous.Profile, profile))
            {
                Volatile.Write(ref observation, new(identity, profile));
            }
        }

        internal bool NeedsRefresh(object? source) => !Closed && source is not null &&
            ReferenceEquals(lastSource, source) && !ReferenceEquals(lastDrawn, Current);

        internal void Complete(object root, Display used)
        {
            lastSource = root;
            lastDrawn = used;
        }

        internal StandardIccDraw? Rent(object root, IGraphicsDevicesAndContext graphics, Display used)
        {
            lock (resourcesGate)
            {
                if (Closed)
                {
                    return null;
                }

                var context = graphics.DeviceContext;
                if (!ReferenceEquals(resourceSource, root) || !ReferenceEquals(resourceGraphics, graphics) ||
                    resourceContext != context.NativePointer)
                {
                    RetireResources();
                    resourceSource = root;
                    resourceGraphics = graphics;
                    resourceContext = context.NativePointer;
                }
                return resources.Rent(context, used.Identity, used.Profile);
            }
        }

        internal void Return(StandardIccDraw draw, bool submitted)
        {
            lock (resourcesGate)
            {
                resources.Complete(draw, submitted);
            }
        }

        internal void RetireSource(object root)
        {
            lock (resourcesGate)
            {
                if (ReferenceEquals(resourceSource, root))
                {
                    RetireResources();
                }

                if (ReferenceEquals(lastSource, root))
                {
                    lastSource = null;
                    lastDrawn = null;
                }
            }
        }

        private void RetireResources()
        {
            resources.Retire();
            resourceSource = null;
            resourceGraphics = null;
            resourceContext = 0;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0)
            {
                return;
            }

            void Stop()
            {
                timer.Stop();
                timer.Tick -= Tick;
            }
            if (timer.Dispatcher.CheckAccess())
            {
                Stop();
            }
            else if (!timer.Dispatcher.HasShutdownStarted)
            {
                timer.Dispatcher.BeginInvoke(Stop);
            }
        }
    }
}
