using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorPipeline.Frames.State;
using YMM4ColorManagementPlugin.Integration.Composition.Timeline;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    // 合成側が発行済みの同じ更新を照合し、この窓口が借用を公開する。
    internal sealed class UpdatedTimelineSourceAccess(HostComposition host,
        Func<ITimelineSource, (CompositeFrameStatus Status, object? Native)> findUpdatedSource,
        UpdatedTimelineSourceAccess.TryGetCanvas tryGetCanvas,
        Action<object, Exception> protectItemGraph, Func<object, FrameStamp, bool> queueOrderedGraph)
        : IColorManagedUpdatedTimelineReads
    {
        internal delegate bool TryGetCanvas(object native, FrameStamp frame, out TimelineFrameBounds canvas);
        private readonly ConditionalWeakTable<object, List<WeakReference<GraphReaderRegistration>>> graphReaders = new();

        internal IDisposable? RegisterGraphReader(ITimelineSource source, ColorGraphicsSession session, TimelineRgbSpace space)
        {
            if (space != TimelineRgbSpace.Timeline || NativeTimelineCompositionConnection.FindNativeTimeline(source) is not { } native)
            {
                return null;
            }

            var readers = graphReaders.GetOrCreateValue(native);
            lock (readers)
            {
                var registration = new GraphReaderRegistration(readers, session);
                readers.Add(new(registration));
                return registration;
            }
        }

        internal bool HasGraphReader(object native, ID2D1DeviceContext context)
        {
            if (!graphReaders.TryGetValue(native, out var readers))
            {
                return false;
            }

            lock (readers)
            {
                readers.RemoveAll(static registration => !registration.TryGetTarget(out _));
                foreach (var reader in readers)
                {
                    if (reader.TryGetTarget(out var registration) && registration.Session.DeviceContext.NativePointer == context.NativePointer)
                    {
                        try
                        {
                            if (registration.Session.CheckAccess() == ColorStatus.Success)
                            {
                                return true;
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            // 接続が残っていても破棄済みの描画セッションにはグラフを発行しない。
                        }
                    }
                }
                return false;
            }
        }

        private sealed class GraphReaderRegistration(List<WeakReference<GraphReaderRegistration>> readers, ColorGraphicsSession session)
            : IDisposable
        {
            internal ColorGraphicsSession Session { get; } = session;

            public void Dispose()
            {
                lock (readers)
                {
                    readers.RemoveAll(registration => !registration.TryGetTarget(out var reader) || ReferenceEquals(reader, this));
                }
            }
        }

        public CompositeFrameStatus TryReadCurrentRgb(ITimelineSource source, ID2D1DeviceContext context,
            out IUpdatedTimelineRgbRead? read, TimelineRgbSpace space, FrameStamp? expected)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(context);
            if (!Enum.IsDefined(space))
            {
                throw new ArgumentOutOfRangeException(nameof(space));
            }

            read = null;
            var (status, native) = findUpdatedSource(source);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            return UpdatedTimelineReader.TryAcquire(host, native!, context, space, expected, out read);
        }

        private static readonly EncodingReference stockSrgb = SharedColorPresetCatalog.GetBuiltIn()
            .GetDocument("bt709-d65-srgb").Reference(DefinitionScope.Catalog);

        internal ColorStatus TryBorrowForDraw(ITimelineSource source, ColorGraphicsSession session,
            ColorUpdateId? expected, bool externalDraw, out ColorDrawSourceBorrow? borrowed)
        {
            borrowed = null;
            var (found, native) = findUpdatedSource(source);
            if (found != CompositeFrameStatus.Success)
            {
                return ReadStatus(found);
            }

            var evaluation = TimelineEvaluationGate.For(native!).TryEnterRead();
            if (evaluation is null)
            {
                return ColorStatus.Busy;
            }

            IDisposable? routeUse = null;
            FrameSourceRead? reader = null;
            DirectXTransformOutputLease? lease = null;
            ID2D1Image? image = null;
            try
            {
                var sourceId = host.Identities.Get(native!);
                var nativeObservation = host.Frames.ObserveNativeGraph(sourceId);
                var observation = nativeObservation ?? host.Frames.ObserveComposite(sourceId);
                if (observation is null)
                {
                    return ColorStatus.NotUpdated;
                }

                var header = observation.Info.Info;
                var update = Identify(header.Frame);
                if (expected is { } exact && exact != update)
                {
                    return exact.SourceId == update.SourceId ? ColorStatus.StaleUpdate : ColorStatus.WrongSource;
                }

                if (observation.OwnerThread != Environment.CurrentManagedThreadId)
                {
                    return ColorStatus.WrongThread;
                }

                if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(header.Context, out var route, out routeUse)
                    || !route!.Identity.IsCurrent(session.DeviceContext))
                {
                    return ColorStatus.WrongDevice;
                }

                if (observation.Root is not DirectXTransformOutputLease output || header.Stage != FrameStage.WorkingRgb)
                {
                    return ColorStatus.Unsupported;
                }

                if (!host.Frames.TryBeginRead(observation.Source, header.Frame, header.Context, out reader, allowUnavailable: true))
                {
                    return ColorStatus.Busy;
                }

                using var retained = reader!.RetainPublishedInput(output.Use, header, out _);
                lease = (DirectXTransformOutputLease)retained.TakeLease();
                lease.CompleteQueuedRoot();
                image = lease.RetainNativeImage(session.DeviceContext);
                var info = DescribeImage(header);
                var queueOrdered = lease.HasIndependentWorkingPixels(session.DeviceContext)
                    || queueOrderedGraph(native!, header.Frame);
                var graph = new ColorGraphInfo(info, update);
                var frame = observation.Info;
                ColorTimelineInfo? timeline = tryGetCanvas(native!, header.Frame, out var canvas)
                    ? new(graph, canvas.Width, canvas.Height, frame.ProjectOutput, frame.ProjectHdrPeakNits,
                        frame.ProjectOutputProfile, frame.ProjectSdrWhiteNits, frame.ProjectHdrPeakNits, frame.MustNotReExpand,
                        frame.ContentFingerprint, frame.ContentPeakNits, header.ColorOrNull?.Encoding.Definition == stockSrgb, frame.Time)
                    : null;

                borrowed = new TimelineDrawBorrow(session, evaluation, routeUse!, reader, lease, image, graph, queueOrdered,
                    externalDraw, header, timeline,
                    error =>
                    {
                        if (nativeObservation is not null)
                        {
                            protectItemGraph(native!, error);
                        }
                        host.Frames.CloseSource(observation.Source);
                    });
                evaluation = routeUse = null;
                reader = null;
                lease = null;
                image = null;
                return ColorStatus.Success;
            }
            finally
            {
                try
                {
                    try { image?.Dispose(); }
                    finally { lease?.Dispose(); }
                }
                finally
                {
                    try { reader?.Dispose(); }
                    finally
                    {
                        try { routeUse?.Dispose(); }
                        finally { evaluation?.Dispose(); }
                    }
                }
            }
        }

        internal ColorStatus UseOutput(ITimelineSource source, ColorGraphicsSession session, TimelineRgbSpace space,
            ColorUpdateId? expected, ColorOutputAction action)
        {
            var (found, native) = findUpdatedSource(source);
            if (found != CompositeFrameStatus.Success)
            {
                return ReadStatus(found);
            }

            using var evaluation = TimelineEvaluationGate.For(native!).TryEnterRead();
            if (evaluation is null)
            {
                return ColorStatus.Busy;
            }

            var status = UpdatedTimelineReader.GetCurrent(host, host.Identities.Get(native!), out var frame, out var nativeFrame);
            if (status != CompositeFrameStatus.Success)
            {
                return ReadStatus(status);
            }

            var update = Identify(frame!.Info.Frame);
            if (expected is { } exact && exact != update)
            {
                return exact.SourceId == update.SourceId ? ColorStatus.StaleUpdate : ColorStatus.WrongSource;
            }

            if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(frame.Info.Context, out var route, out var routeUse))
            {
                return ColorStatus.WrongDevice;
            }

            using (routeUse)
            {
                var context = session.DeviceContext;
                if (!route!.Identity.IsCurrent(context))
                {
                    return ColorStatus.WrongDevice;
                }

                status = UpdatedTimelineReader.TryAcquirePublished(host.Presenter, frame, nativeFrame, context, space, out var read);
                if (status != CompositeFrameStatus.Success)
                {
                    return ReadStatus(status);
                }

                // 読取りは GPU 完了後に返す。次の Update は評価ゲートを取るまでネイティブ入力に触れない。
                using var graph = read!;
                var header = graph.Info;
                var info = DescribeImage(header);
                return action(new(graph.Image, new(info, update), () =>
                {
                    try { graph.AbortDraw(); }
                    finally
                    {
                        if (nativeFrame)
                        {
                            protectItemGraph(native!, new InvalidOperationException("Timeline draw submission is unknown."));
                        }
                    }
                }, drawSession: session));
            }
        }

        private static ColorImageInfo DescribeImage(ColorFrameInfo header)
        {
            var color = header.ColorOrNull is { } rgb ? PublicRgbDescription.TryDescribe(rgb) : null;
            return new ColorImageInfo(color is null ? null : new RgbFrameColor(color),
                color is null ? ColorOrigin.Unknown : ColorOrigin.Known, header.Encoding.Alpha, header.Precision)
            {
                // 相対輝度には nit 値を補わない。出力意図の目標ピークと画素の参照ピークを区別する。
                ReferencePeakNits = header.Encoding.NominalPeakNits
            };
        }

        internal CompositeFrameStatus GetCurrent(ITimelineSource source, out ColorFrameInfo? frame)
        {
            frame = null;
            var (status, native) = findUpdatedSource(source);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            status = UpdatedTimelineReader.GetCurrent(host, host.Identities.Get(native!), out var current, out _);
            frame = current?.Info;
            return status;
        }

        private static ColorStatus ReadStatus(CompositeFrameStatus status) => status switch
        {
            CompositeFrameStatus.Success => ColorStatus.Success,
            CompositeFrameStatus.Unavailable => ColorStatus.NotUpdated,
            CompositeFrameStatus.StaleFrame => ColorStatus.StaleUpdate,
            CompositeFrameStatus.WrongSource => ColorStatus.WrongSource,
            CompositeFrameStatus.Busy => ColorStatus.Busy,
            CompositeFrameStatus.ResourceLimit => ColorStatus.ResourceLimit,
            CompositeFrameStatus.Cancelled => ColorStatus.Cancelled,
            CompositeFrameStatus.Timeout => ColorStatus.TimedOut,
            CompositeFrameStatus.SourceDisposed or CompositeFrameStatus.ProviderStopped => ColorStatus.Stopped,
            CompositeFrameStatus.InvalidPixels => ColorStatus.InvalidPixels,
            CompositeFrameStatus.WrongThread => ColorStatus.WrongThread,
            CompositeFrameStatus.WrongDevice => ColorStatus.WrongDevice,
            CompositeFrameStatus.DeviceLost => ColorStatus.DeviceLost,
            CompositeFrameStatus.UnsupportedStage => ColorStatus.Unsupported,
            _ => ColorStatus.Failed,
        };

        internal static ColorUpdateId Identify(FrameStamp stamp)
            => new((ulong)stamp.Source.LocalId, (ulong)stamp.Generation);

        internal bool IsCurrentSrgb(ITimelineSource source, ID2D1DeviceContext context)
        {
            var (status, native) = findUpdatedSource(source);
            if (status != CompositeFrameStatus.Success ||
                UpdatedTimelineReader.GetCurrent(host, host.Identities.Get(native!), out var frame, out _) != CompositeFrameStatus.Success ||
                frame!.Info.ColorOrNull?.Encoding.Definition != stockSrgb ||
                host.Graphics is not { } graphics || !graphics.TryBorrowIssued(frame.Info.Context, out var route, out var borrow))
            {
                return false;
            }

            using (borrow)
            {
                return route!.Identity.IsCurrent(context);
            }
        }
    }
}
