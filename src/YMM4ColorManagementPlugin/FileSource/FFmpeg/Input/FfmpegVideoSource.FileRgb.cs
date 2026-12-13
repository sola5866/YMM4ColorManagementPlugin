using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.Contracts;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Publication.VideoOutput;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution
{
    internal sealed partial class FfmpegVideoSource
    {
        public IDisposable ObserveUpdate(bool sourceRgb, Action<TimeSpan, IVideoRgbLease?> publish)
        {
            ArgumentNullException.ThrowIfNull(publish);
            return sourceRgb
                ? session.ObserveSourceRgbUpdate((time, frame) => publish(time, frame is null ? null : new RawLease(frame)))
                : session.ObserveBitmapBrushUpdate((time, frame) => publish(time, frame is null ? null : new BrushLease(frame.Retain())),
                    keepSourceColor: true);
        }

        private sealed class RawLease(RawVideoFrame frame, Action<bool>? finishRead = null) : IVideoRgbLease
        {
            private Action<bool>? finish = finishRead;
            public ID2D1Bitmap1 Bitmap
            {
                get
                {
                    var bitmap = (ID2D1Bitmap1)frame.Pixels;
                    var accepted = frame.GetAcceptedPixels();
                    if (accepted.Bitmap != bitmap.NativePointer.ToInt64() || accepted.ResourceGeneration <= 0 || accepted.FrameSequence <= 0)
                    {
                        throw new InvalidOperationException("The video publication has expired.");
                    }
                    return bitmap;
                }
            }
            public ColorPrimaries Primaries => FfmpegFileRgbColor.ReadPrimaries(frame.Facts.GetPrimaries().Item4);
            public ColorTransfer Transfer => FfmpegFileRgbColor.ReadTransfer(frame.Facts.GetTransfer().Item4);
            public ColorOrigin Origin => frame.Resolution.Primaries.Provenance == SourceRgb.Planning.SourceColorProvenance.AssumedFallback
                || frame.Resolution.Transfer.Provenance == SourceRgb.Planning.SourceColorProvenance.AssumedFallback
                || frame.Resolution.Matrix.Provenance == SourceRgb.Planning.SourceColorProvenance.AssumedFallback
                || frame.Resolution.Range.Provenance == SourceRgb.Planning.SourceColorProvenance.AssumedFallback
                ? ColorOrigin.Assumed : ColorOrigin.Known;

            public IVideoRgbLease Retain() => new RawLease(frame.Retain());
            public void Dispose()
            {
                Interlocked.Exchange(ref finish, null)?.Invoke(true);
                frame.Dispose();
            }

            public void Abandon()
            {
                try { Interlocked.Exchange(ref finish, null)?.Invoke(false); }
                finally { frame.Quarantine(); }
            }
        }

        private sealed class BrushLease(StandardSrgbVideoFrame frame) : IVideoRgbLease
        {
            public ID2D1Bitmap1 Bitmap => frame.Bitmap;
            public ColorPrimaries Primaries => FfmpegFileRgbColor.ReadPrimaries(frame.SourceColor.Primaries);
            public ColorTransfer Transfer => FfmpegFileRgbColor.ReadTransfer(frame.SourceColor.Transfer);
            public ColorOrigin Origin => ColorOrigin.Known;
            public IVideoRgbLease Retain() => new BrushLease(frame.Retain());
            public void Dispose() => frame.Dispose();
            public void Abandon()
            {
                try { frame.Quarantine(); }
                finally { frame.Dispose(); }
            }
        }
    }
}
