using YMM4ColorManagementPlugin.PluginApi;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Presentation;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>完了したネイティブ更新を同じデバイス上の表示処理へ渡す任意の SDK 機能です。</summary>
    internal interface IColorManagedTimelineDrawReads
    {
        long HostGeneration
        {
            get;
        }
        CompositeFrameStatus TryGetUpdatedDrawFrame(ITimelineSource source, ID2D1DeviceContext context,
            out UpdatedTimelineDrawFrame? frame);
    }

    // 同梱 Preview の Draw は BeginDraw の前に、必要な場合だけ標準 Output を取得する。
    internal sealed class NativePreviewUpdateBoundary(long hostGeneration, Func<ITimelineSource, bool> trackSource) : IDisposable
    {
        private static NativePreviewUpdateBoundary? active;
        private long HostGeneration => hostGeneration;

        internal static NativePreviewUpdateBoundary Register(long hostGeneration, Func<ITimelineSource, bool> trackSource)
        {
            var boundary = new NativePreviewUpdateBoundary(hostGeneration, trackSource);
            if (Interlocked.CompareExchange(ref active, boundary, null) is not null)
            {
                throw new InvalidOperationException("The native preview Update boundary already has an owner.");
            }
            return boundary;
        }

        internal static bool Owns(long generation, object source)
            => Volatile.Read(ref active) is { } boundary && boundary.HostGeneration == generation
                && source is ITimelineSource timeline && boundary.Track(timeline);

        private bool Track(ITimelineSource source) => trackSource(source);

        public void Dispose() => Interlocked.CompareExchange(ref active, null, this);
    }

    /// <summary>直前の更新と描画コンテキストの短い借用です。画像を使用する場合は別途提出の寿命を閉じます。</summary>
    internal sealed class UpdatedTimelineDrawFrame : IDisposable
    {
        private readonly object gate = new();
        private readonly ID2D1DeviceContext context;
        private readonly ICompositeFramePresenter presenter;
        private readonly DirectXCompositeFrameAcquire? acquireForPresentation;
        private readonly int thread = Environment.CurrentManagedThreadId;
        private IDisposable? use;

        internal UpdatedTimelineDrawFrame(CompositeFrameInfo frame, TimelineFrameBounds canvas,
            DirectXFrameIdentityOwner identity, ID2D1DeviceContext context, ICompositeFramePresenter presenter, IDisposable use,
            Action<Func<bool>>? deferStandardOutputForNextUpdate = null, DirectXCompositeFrameAcquire? acquireForPresentation = null,
            ColorUpdateId? publicUpdateId = null)
        {
            Frame = frame;
            Canvas = canvas;
            Identity = identity;
            this.context = context;
            this.presenter = presenter;
            this.acquireForPresentation = acquireForPresentation;
            this.use = use;
            DeferStandardOutputForNextUpdate = deferStandardOutputForNextUpdate;
            PublicUpdateId = publicUpdateId;
        }

        internal ColorUpdateId? PublicUpdateId { get; }

        public CompositeFrameInfo Frame
        {
            get;
        }
        public TimelineFrameBounds Canvas
        {
            get;
        }
        // 同梱 Preview がこのフレームの描画を提出できたときにだけ使用する。
        internal Action<Func<bool>>? DeferStandardOutputForNextUpdate { get; }
        internal DirectXFrameIdentityOwner Identity
        {
            get;
        }
        /// <summary>
        /// この更新のタイムライン色の FP32 画像を取得します。元の描画スレッドとコンテキストを使い、
        /// 次の Update より前に CompleteDraw または AbortDraw で返してください。
        /// </summary>
        public CompositeFrameStatus TryAcquireRgb(out IUpdatedTimelineRgbDrawRead? read)
            => TryAcquireRgb(out read, forPresentation: false);
        internal CompositeFrameStatus TryAcquireRgbForPresentation(out IUpdatedTimelineRgbDrawRead? read)
            => TryAcquireRgb(out read, forPresentation: true);
        private CompositeFrameStatus TryAcquireRgb(out IUpdatedTimelineRgbDrawRead? read, bool forPresentation)
        {
            read = null;
            if (thread != Environment.CurrentManagedThreadId)
            {
                return CompositeFrameStatus.WrongThread;
            }

            lock (gate)
            {
                if (use is null)
                {
                    return CompositeFrameStatus.ProviderStopped;
                }

                if (!Identity.IsCurrent(context))
                {
                    return CompositeFrameStatus.WrongDevice;
                }

                var acquire = forPresentation && acquireForPresentation is not null ? acquireForPresentation : Acquire;
                var status = DirectXCompositeRgbRead.TryAcquire(Frame, context, acquire, TimelineRgbSpace.Timeline, out var result);
                read = result;
                return status;
            }
            CompositeFrameStatus Acquire(Action<ICompositeFrameReadScope> consumer, out ICompositeFrameSubmission? submission)
                => presenter.TryUseCurrentFrame(Frame.Info.Frame.Source, Frame.Info.Frame, Frame.Info.Context, consumer, out submission);
        }

        public void Dispose()
        {
            IDisposable? returned;
            lock (gate)
            {
                returned = use;
                use = null;
            }
            returned?.Dispose();
        }
    }
}
