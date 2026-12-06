namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>画像を解釈する画素形式、DIP 範囲、精度および面の情報です。</summary>
    public readonly record struct PixelImageDescription
    {
        public PixelImageDescription(PixelFormat pixelFormat, AlphaMode alphaMode, FrameBounds drawingBounds,
            ImageTransport transport, DrawPrecision drawPrecision, PixelFormat? surfaceFormat, float dpiX, float dpiY)
        {
            if (!Enum.IsDefined(pixelFormat) || !Enum.IsDefined(alphaMode) ||
                !Enum.IsDefined(transport) || !Enum.IsDefined(drawPrecision) ||
                surfaceFormat is { } surface && !Enum.IsDefined(surface))
            {
                throw new ArgumentException("画像の形式、アルファ、搬送形式、描画精度を定義してください。");
            }

            if (!drawingBounds.IsValid)
            {
                throw new ArgumentOutOfRangeException(nameof(drawingBounds));
            }

            if (transport == ImageTransport.MaterializedSurface ? surfaceFormat is null : surfaceFormat is not null)
            {
                throw new ArgumentException("面形式は確定済みの画像だけに指定してください。", nameof(surfaceFormat));
            }

            if (!float.IsFinite(dpiX) || dpiX <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(dpiX));
            }

            if (!float.IsFinite(dpiY) || dpiY <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(dpiY));
            }

            PixelFormat = pixelFormat;
            AlphaMode = alphaMode;
            DrawingBounds = drawingBounds;
            Transport = transport;
            DrawPrecision = drawPrecision;
            SurfaceFormat = surfaceFormat;
            DpiX = dpiX;
            DpiY = dpiY;
        }

        public PixelFormat PixelFormat { get; }
        public AlphaMode AlphaMode { get; }
        public FrameBounds DrawingBounds { get; }
        public ImageTransport Transport { get; }
        public DrawPrecision DrawPrecision { get; }
        public PixelFormat? SurfaceFormat { get; }
        public float DpiX { get; }
        public float DpiY { get; }

        internal bool IsInitialized => PixelFormat != 0;
    }

    /// <summary>画像の色定義が判明しているか、仮定したかを示します。</summary>
    public enum ColorOrigin
    {
        Known,
        Assumed,
        Unknown,
    }
}
