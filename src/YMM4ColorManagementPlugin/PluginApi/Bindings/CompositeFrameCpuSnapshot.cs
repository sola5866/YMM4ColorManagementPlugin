using YMM4ColorManagementPlugin.PluginApi.Frames;
namespace YMM4ColorManagementPlugin.PluginApi.Bindings
{
    /// <summary>行に余白のない独立した RGBA32F の CPU ストレージです。対応する容量予約を一度だけ返却します。</summary>
    internal sealed class CompositeFrameCpuSnapshot : IDisposable
    {
        private readonly object gate = new();
        private byte[]? pixels;
        private Action? release;
        internal CompositeFrameCpuSnapshot(CompositeFrameInfo info, ReadOnlySpan<byte> pixels, Action? release)
        {
            Info = info ?? throw new ArgumentNullException(nameof(info));
            RowStride = checked(info.Info.Storage.Width * 16);
            if (info.Info.PixelFormat != PixelFormat.Rgba32Float || pixels.Length != checked(RowStride * Height))
            {
                throw new ArgumentException("snapshot-shape-mismatch");
            }

            this.pixels = pixels.ToArray();
            this.release = release;
        }
        private CompositeFrameCpuSnapshot(CompositeFrameInfo info, byte[] sharedPixels, Action release)
        {
            Info = info;
            RowStride = checked(info.Info.Storage.Width * 16);
            if (info.Info.PixelFormat != PixelFormat.Rgba32Float || sharedPixels.Length != checked(RowStride * Height))
            {
                throw new ArgumentException("snapshot-shape-mismatch");
            }

            pixels = sharedPixels;
            this.release = release;
        }
        // パイプラインの変更不可の CPU バッファーは、キャッシュや読取り側が参照している間も、
        // プロセス内の同じ容量予約を保持する。従来のコピーを行うコンストラクターは引き続き使える。
        internal static CompositeFrameCpuSnapshot ShareOwnedPixels(CompositeFrameInfo info, byte[] sharedPixels, Action release) => new(info, sharedPixels, release);
        public CompositeFrameInfo Info
        {
            get;
        }
        public int Width => Info.Info.Storage.Width;
        public int Height => Info.Info.Storage.Height;
        public int RowStride
        {
            get;
        }
        public void CopyPixels(Span<byte> destination)
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(pixels is null, this);
                if (destination.Length < pixels.Length)
                {
                    throw new ArgumentException("snapshot-destination-too-small");
                }

                pixels.CopyTo(destination);
            }
        }
        public void Dispose()
        {
            Action? callback;
            lock (gate)
            {
                pixels = null;
                callback = release;
                release = null;
            }
            callback?.Invoke();
        }
    }
}
