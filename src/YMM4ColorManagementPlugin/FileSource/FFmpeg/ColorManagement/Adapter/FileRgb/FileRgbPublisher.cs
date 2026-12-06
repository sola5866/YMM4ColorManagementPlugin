using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.FileSource.FFmpeg.Execution;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Adapters;
using YukkuriMovieMaker.Plugin.FileSource;
using VideoBitmap = (Vortice.Direct2D1.ID2D1Bitmap1 Bitmap, System.Func<object> Retain, System.Action Abandon, int Primaries, int Transfer, bool Assumed);

namespace YMM4ColorManagementPlugin.FileSource.FFmpeg.ColorManagement.Adapter.FileRgb
{
    /// <summary>同梱 FFmpeg の選択済みソースを SDK のファイル RGB 契約に接続します。</summary>
    internal sealed class FileRgbPublisher(
        ID2D1DeviceContext deviceContext,
        Func<Action<TimeSpan, object?>, IDisposable> observeUpdate,
        Func<Action<TimeSpan, object?>, IDisposable> observeSourceUpdate,
        Func<object, VideoBitmap> describeFrame)
        : IColorManagedVideoFileRgbPublisher
    {
        private readonly ID2D1DeviceContext context = deviceContext;
        private readonly Func<Action<TimeSpan, object?>, IDisposable> observe = observeUpdate;
        private readonly Func<object, VideoBitmap> describe = describeFrame;

        internal static FileRgbPublisher? TryAttach(IVideoFileSource source, ID2D1DeviceContext context)
            => source is FfmpegVideoSource video
                ? new(context, video.ObserveFileRgbUpdate, video.ObserveSourceRgbUpdate, video.DescribeFileRgbFrame)
                : null;

        public IColorManagedVideoFileRgbUpdate BeginUpdate(TimeSpan sourceTime) => new Update(this, sourceTime, observe);
        public IColorManagedVideoFileRgbUpdate BeginColorUpdate(TimeSpan sourceTime) => new Update(this, sourceTime, observeSourceUpdate);
        public void Dispose()
        {
        }

        private sealed class Update : IColorManagedVideoFileRgbUpdate
        {
            private readonly FileRgbPublisher publisher;
            private readonly TimeSpan sourceTime;
            private readonly IDisposable observation;
            private IDisposable? frame;
            private bool published, acquired, disposed;

            internal Update(FileRgbPublisher publisher, TimeSpan sourceTime, Func<Action<TimeSpan, object?>, IDisposable> observe)
            {
                this.publisher = publisher;
                this.sourceTime = sourceTime;
                observation = observe(Publish);
            }

            private void Publish(TimeSpan time, object? owned)
            {
                var returned = (IDisposable?)owned;
                try
                {
                    if (disposed || published || time != sourceTime)
                    {
                        throw new InvalidOperationException("FFmpeg published for a different or repeated file video update.");
                    }

                    frame = returned;
                    returned = null;
                    published = true;
                }
                finally { returned?.Dispose(); }
            }

            public IGpuRgbRead? Acquire()
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!published || acquired)
                {
                    throw new InvalidOperationException("FFmpeg did not publish the requested file video update.");
                }

                acquired = true;
                if (frame is not { } current)
                {
                    return null;
                }

                var own = new Retention(current, publisher.describe);
                var read = new DirectXFileBitmapRead(publisher.context, own.Color, own, own.Retain, own.Origin);
                frame = null;
                return read;
            }

            public void Dispose()
            {
                if (disposed)
                {
                    return;
                }

                disposed = true;
                try
                {
                    observation.Dispose();
                }
                finally { frame?.Dispose(); frame = null; }
            }
        }

        private sealed class Retention : IRetainedFileRgbBitmap
        {
            private readonly IDisposable owner;
            private readonly Func<object, VideoBitmap> describe;
            private readonly Func<object> retain;
            private readonly Action abandon;

            internal Retention(IDisposable owner, Func<object, VideoBitmap> describe)
            {
                this.owner = owner;
                this.describe = describe;
                int primaries, transfer;
                bool assumed;
                (Bitmap, retain, abandon, primaries, transfer, assumed) = describe(owner);
                Origin = assumed ? ColorOrigin.Assumed : ColorOrigin.Known;
                Color = SourceRgbDescriptionResolver.CreateVideo(FfmpegFileRgbColor.ReadPrimaries(primaries),
                    FfmpegFileRgbColor.ReadTransfer(transfer)).Resolved
                    ?? throw new InvalidOperationException("FFmpeg file RGB color was not resolved.");
            }

            public ID2D1Bitmap1 Bitmap
            {
                get;
            }
            internal ColorOrigin Origin { get; }
            internal ResolvedRgbColor Color
            {
                get;
            }

            internal IRetainedFileRgbBitmap Retain()
            {
                var clone = (IDisposable)retain();
                try
                {
                    return new Retention(clone, describe);
                }
                catch { clone.Dispose(); throw; }
            }

            public void Dispose() => owner.Dispose();
            public void Abandon()
            {
                try
                {
                    abandon();
                }
                finally { owner.Dispose(); }
            }
        }
    }
}
