using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>変換・読戻し済みの画素を呼出側が所有します。</summary>
    public sealed class ColorManagedBitmap : IDisposable
    {
        private byte[]? pixels;
        private ID2D1Bitmap1? readableBitmap;
        private readonly int rowBytes;

        internal ColorManagedBitmap(byte[] ownedPixels, ID2D1Bitmap1? ownedBitmap, int width, int height,
            int rowBytes, PixelImageDescription description, ColorSpace color, ColorUpdateId? updateId)
        {
            pixels = ownedPixels;
            readableBitmap = ownedBitmap;
            this.rowBytes = rowBytes;
            Width = width;
            Height = height;
            Description = description;
            ColorSpace = color;
            UpdateId = updateId;
        }

        /// <summary>このオブジェクトが保持するネイティブ読戻し面です。</summary>
        public ID2D1Bitmap1? NativeReadableBitmap
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref pixels) is null, this);
                return readableBitmap;
            }
        }

        public PixelImageDescription Description { get; }
        public ColorSpace ColorSpace { get; }
        public ColorUpdateId? UpdateId { get; }
        public int Width { get; }
        public int Height { get; }

        public ColorStatus CopyPixels(Span<byte> destination, int strideBytes)
        {
            var source = Volatile.Read(ref pixels);
            ObjectDisposedException.ThrowIf(source is null, this);
            long required = (long)strideBytes * (Height - 1) + rowBytes;
            if (strideBytes < rowBytes || required > destination.Length)
            {
                return ColorStatus.InvalidPixels;
            }

            for (int row = 0; row < Height; row++)
            {
                source.AsSpan(row * rowBytes, rowBytes).CopyTo(destination.Slice(row * strideBytes, rowBytes));
            }

            return ColorStatus.Success;
        }

        public void Dispose()
        {
            Interlocked.Exchange(ref pixels, null);
            Interlocked.Exchange(ref readableBitmap, null)?.Dispose();
        }
    }
}
