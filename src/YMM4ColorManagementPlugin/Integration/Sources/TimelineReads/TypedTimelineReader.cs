using SharpGen.Runtime;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Player.Video;
using AlphaMode = YMM4ColorManagementPlugin.PluginApi.Frames.AlphaMode;

namespace YMM4ColorManagementPlugin.Integration.Sources.TimelineReads
{
    internal sealed class TypedTimelineReader(ColorGraphicsSession session, ITimelineSource source,
        UpdatedTimelineSourceAccess access) : ITimelineColorReader
    {
        private FrameLease? timeline, projectOutput;
        private FrameStamp? cached;
        private bool disposed;

        public ColorResult<FrameLease> TryAcquireUpdated(TimelineRgbSpace space = TimelineRgbSpace.Timeline,
            ColorUpdateId? expected = null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!Enum.IsDefined(space))
            {
                throw new ArgumentOutOfRangeException(nameof(space));
            }
            var ready = session.CheckAccess();
            if (ready != ColorStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(ready);
            }

            var status = access.GetCurrent(source, out var current);
            if (status != CompositeFrameStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(ReadStatus(status));
            }

            var stamp = current!.Frame;
            var update = access.Identify(source, stamp);
            if (expected is { } exact && exact != update)
            {
                return ColorResult<FrameLease>.FromStatus(exact.SourceId == update.SourceId ?
                    ColorStatus.StaleUpdate : ColorStatus.WrongSource);
            }
            if (cached != stamp)
            {
                ClearSnapshots();
                cached = stamp;
            }
            ref var slot = ref (space == TimelineRgbSpace.Timeline ? ref timeline : ref projectOutput);
            if (slot is not null)
            {
                return ColorResult<FrameLease>.Ok(slot.Share());
            }
            if (session.IsDrawOpen)
            {
                return ColorResult<FrameLease>.FromStatus(ColorStatus.Busy);
            }

            status = access.TryAcquireUpdated(source, session.DeviceContext, out var read, space, stamp);
            if (status != CompositeFrameStatus.Success)
            {
                return ColorResult<FrameLease>.FromStatus(ReadStatus(status));
            }

            using (read!)
            {
                var color = read!.Info.ColorOrNull is { } value ? PublicRgbDescription.TryDescribe(value) : null;
                try
                {
                    slot = TimelineSnapshot.Capture(session, read, color, update);
                    return ColorResult<FrameLease>.Ok(slot.Share());
                }
                catch (SharpGenException error)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
                }
                catch (TimeoutException error)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.TimedOut, error.Message);
                }
                catch (NotSupportedException error)
                {
                    return ColorResult<FrameLease>.FromStatus(ColorStatus.Unsupported, error.Message);
                }
            }
        }

        public ColorResult<ColorManagedBitmap> RenderBitmap(TimelineRgbSpace space,
            PixelFormat pixelFormat = PixelFormat.Bgra8Unorm,
            BitmapBackground background = BitmapBackground.StandardBlack, ColorUpdateId? expected = null)
        {
            if (!Enum.IsDefined(background))
            {
                throw new ArgumentOutOfRangeException(nameof(background));
            }
            if (session.IsDrawOpen)
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(ColorStatus.Busy);
            }
            var result = TryAcquireUpdated(space, expected);
            if (!result.TryGet(out var lease))
            {
                return ColorResult<ColorManagedBitmap>.FromStatus(result.Status, result.Detail);
            }

            using (lease)
            {
                if (lease.Frame.ColorSpace is not { } color)
                {
                    return ColorResult<ColorManagedBitmap>.FromStatus(ColorStatus.UnknownColor);
                }
                var alpha = background == BitmapBackground.StandardBlack ? AlphaMode.Opaque : AlphaMode.Premultiplied;
                var plan = ColorConversionPlan.ForImage(color, pixelFormat: pixelFormat, alphaMode: alpha);
                try
                {
                    return ColorResult<ColorManagedBitmap>.Ok(PublicBitmapReadback.Copy(session.DeviceContext, lease, plan));
                }
                catch (SharpGenException error)
                {
                    return ColorResult<ColorManagedBitmap>.FromStatus(ColorGraphicsSession.FromNativeError(error.HResult), error.Message);
                }
                catch (Exception error) when (error is OverflowException or OutOfMemoryException)
                {
                    return ColorResult<ColorManagedBitmap>.FromStatus(ColorStatus.ResourceLimit, error.Message);
                }
            }
        }

        private static ColorStatus ReadStatus(CompositeFrameStatus status) => status switch
        {
            CompositeFrameStatus.Unavailable => ColorStatus.NotUpdated,
            CompositeFrameStatus.StaleFrame => ColorStatus.StaleUpdate,
            CompositeFrameStatus.WrongSource => ColorStatus.WrongSource,
            CompositeFrameStatus.Busy => ColorStatus.Busy,
            CompositeFrameStatus.ResourceLimit => ColorStatus.ResourceLimit,
            CompositeFrameStatus.Cancelled => ColorStatus.Cancelled,
            CompositeFrameStatus.Timeout => ColorStatus.TimedOut,
            CompositeFrameStatus.SourceDisposed => ColorStatus.Stopped,
            CompositeFrameStatus.InvalidPixels => ColorStatus.InvalidPixels,
            _ => ColorDrawScope.Result(status),
        };

        private void ClearSnapshots()
        {
            try { timeline?.Dispose(); }
            finally { projectOutput?.Dispose(); }
            timeline = projectOutput = null;
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                ClearSnapshots();
            }
        }
    }
}
