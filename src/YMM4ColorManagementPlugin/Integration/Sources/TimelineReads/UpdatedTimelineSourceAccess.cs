using System.Runtime.CompilerServices;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.Integration.Composition;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YukkuriMovieMaker.Player.Video;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    // 合成側が発行済みの同じ更新を照合し、この窓口が借用を公開する。
    internal sealed class UpdatedTimelineSourceAccess(HostComposition host,
        Func<ITimelineSource, (CompositeFrameStatus Status, object? Native)> findUpdatedSource,
        UpdatedTimelineSourceAccess.TryGetCanvas tryGetCanvas,
        Action<object, FrameStamp, ExecutionContextStamp, nint, Func<bool>> requestDeferral) : IColorManagedUpdatedTimelineReads, IColorManagedTimelineDrawReads
    {
        private sealed class Revision
        {
            internal FrameStamp? Frame;
            internal ulong Sequence;
        }
        private readonly ConditionalWeakTable<ITimelineSource, Revision> revisions = new();
        internal delegate bool TryGetCanvas(object native, FrameStamp frame, out TimelineFrameBounds canvas);

        public CompositeFrameStatus TryAcquireUpdated(ITimelineSource source, ID2D1DeviceContext context,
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

        public long HostGeneration => host.Generation;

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

        internal ColorUpdateId Identify(ITimelineSource source, FrameStamp stamp)
        {
            var revision = revisions.GetValue(source, static _ => new Revision());
            lock (revision)
            {
                if (revision.Frame != stamp)
                {
                    revision.Frame = stamp;
                    revision.Sequence = checked(revision.Sequence + 1);
                }
                return new((ulong)stamp.Source.LocalId, revision.Sequence);
            }
        }

        public CompositeFrameStatus TryGetUpdatedDrawFrame(ITimelineSource source, ID2D1DeviceContext context,
            out UpdatedTimelineDrawFrame? frame)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(context);
            frame = null;
            var (status, native) = findUpdatedSource(source);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            var presenter = host.Presenter;
            status = presenter.TryGetCurrentFrame(host.Identities.Get(native!), out var currentFrame);
            if (status != CompositeFrameStatus.Success)
            {
                return status;
            }

            if (!tryGetCanvas(native!, currentFrame!.Info.Frame, out var canvas))
            {
                return CompositeFrameStatus.StaleFrame;
            }

            if (host.Graphics is not { } graphics || !graphics.TryBorrowIssued(currentFrame.Info.Context, out var route, out var use))
            {
                return CompositeFrameStatus.WrongDevice;
            }

            if (!route!.Identity.IsCurrent(context))
            {
                use!.Dispose();
                return CompositeFrameStatus.WrongDevice;
            }
            var stamp = currentFrame.Info.Frame;
            var execution = currentFrame.Info.Context;
            var contextPointer = context.NativePointer;
            frame = new(currentFrame, canvas, route.Identity, context, presenter, use!,
                displayActive => requestDeferral(native!, stamp, execution, contextPointer, displayActive),
                (Action<ICompositeFrameReadScope> consume, out ICompositeFrameSubmission? submission) =>
                    presenter.TryUseCurrentFrameForPresentation(stamp.Source, stamp, execution, consume, out submission),
                Identify(source, stamp));
            return CompositeFrameStatus.Success;
        }
    }
}
