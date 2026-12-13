using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX
{
    /// <summary>変換・読戻し済みの画素を呼出側が所有します。</summary>
    public sealed class ColorManagedBitmap : IDisposable
    {
        private byte[]? pixels;
        private readonly int rowBytes;

        internal ColorManagedBitmap(byte[] ownedPixels, int rowBytes, ColorSurfaceDescription description, ColorGraphInfo info)
        {
            pixels = ownedPixels;
            this.rowBytes = rowBytes;
            Description = description;
            Info = info;
        }

        /// <summary>物理画素数、格納形式、DPI、および DIP での描画範囲です。</summary>
        public ColorSurfaceDescription Description { get; }

        public ColorGraphInfo Info { get; }

        public ColorStatus CopyPixels(Span<byte> destination, int strideBytes)
        {
            var source = Volatile.Read(ref pixels);
            ObjectDisposedException.ThrowIf(source is null, this);
            long required = (long)strideBytes * (Description.Height - 1) + rowBytes;
            if (strideBytes < rowBytes || required > destination.Length)
            {
                return ColorStatus.InvalidPixels;
            }

            for (int row = 0; row < Description.Height; row++)
            {
                source.AsSpan(row * rowBytes, rowBytes).CopyTo(destination.Slice(row * strideBytes, rowBytes));
            }

            return ColorStatus.Success;
        }

        public void Dispose() => Interlocked.Exchange(ref pixels, null);
    }
}
