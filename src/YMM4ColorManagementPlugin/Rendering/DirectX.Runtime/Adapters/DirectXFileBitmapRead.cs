using System.Diagnostics;
using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Execution.Completion;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames.Ownership;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Adapters
{
    /// <summary>不変なファイル画像の借用と、別の描画へ渡す保持を提供します。</summary>
    internal sealed class DirectXFileBitmapRead : IRetainableFileRgbRead
    {
        private readonly int thread = Environment.CurrentManagedThreadId;
        private readonly ID2D1DeviceContext context;
        private readonly ResolvedRgbColor color;
        private readonly Func<IRetainedFileRgbBitmap> retain;
        private IRetainedFileRgbBitmap? own;
        private bool imageAccessed;

        /// <summary>retention は構築成功時に引き取ります。retain は同じ画素の独立した保持を返します。</summary>
        public DirectXFileBitmapRead(ID2D1DeviceContext context, ResolvedRgbColor color,
            IRetainedFileRgbBitmap retention, Func<IRetainedFileRgbBitmap> retain, ColorOrigin origin = ColorOrigin.Known)
        {
            this.context = context ?? throw new ArgumentNullException(nameof(context));
            this.color = color ?? throw new ArgumentNullException(nameof(color));
            this.retain = retain ?? throw new ArgumentNullException(nameof(retain));
            own = retention ?? throw new ArgumentNullException(nameof(retention));
            Origin = origin;
        }

        public ColorOrigin Origin { get; }

        public ID2D1Image Image
        {
            get
            {
                var bitmap = Current.Bitmap;
                imageAccessed = true;
                return bitmap;
            }
        }

        public ResolvedRgbColor Color
        {
            get
            {
                _ = Current;
                return color;
            }
        }

        public IRetainedFileRgbBitmap RetainBitmap()
        {
            _ = Current;
            return retain();
        }

        public void Dispose()
        {
            RequireThread();
            if (own is not { } owned)
            {
                return;
            }

            own = null;
            try
            {
                if (imageAccessed)
                {
                    using var identity = new DirectXFrameIdentityOwner(context);
                    using var marker = DirectXCompletionMarker.Acquire(identity, context);
                    WaitForRead(marker, identity.Stamp);
                }
            }
            catch (Exception primary)
            {
                try
                {
                    owned.Abandon();
                }
                catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                throw;
            }
            owned.Dispose();
        }

        internal static void WaitForRead(DirectXCompletionMarker marker, ExecutionContextStamp context)
        {
            var status = marker.Enqueue(context);
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("The file RGB completion marker was rejected: " + status);
            }

            var start = Stopwatch.GetTimestamp();
            while ((status = marker.Poll(context)) == CompositeFrameStatus.Busy)
            {
                if (Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(10))
                {
                    throw new TimeoutException("The GPU did not finish the file RGB read.");
                }

                Thread.Yield();
            }
            if (status != CompositeFrameStatus.Success)
            {
                throw new InvalidOperationException("The file RGB read could not retire: " + status);
            }
        }

        private IRetainedFileRgbBitmap Current
        {
            get
            {
                RequireThread();
                return own ?? throw new ObjectDisposedException(nameof(DirectXFileBitmapRead));
            }
        }

        private void RequireThread()
        {
            if (thread != Environment.CurrentManagedThreadId)
            {
                throw new InvalidOperationException("The file RGB read belongs to its acquiring thread.");
            }
        }
    }
}
