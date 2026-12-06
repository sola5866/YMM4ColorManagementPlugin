namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    internal enum FrameStage
    {
        DecodedSourceRgb = 1, CanonicalWorking, PreviewAppearanceLinear, PreviewDeliveryRgb, OutputEncodedRgb, StandardSdrBgra, DecodedSourceRgbFloat32, SourceRgb, ProcessedRgb, WorkingRgb, RequestedRgb
    }
    /// <summary>画素のメモリ表現です。描画の演算精度は DrawPrecision で扱います。</summary>
    public enum PixelFormat
    {
        Bgra8Unorm = 1, Rgba16Float, Rgba32Float
    }
    public enum BitmapBackground
    {
        StandardBlack, Transparent,
    }
    internal enum ColorPrimaries
    {
        Unknown = 0, Bt709 = 1, Bt2020, DisplayProfile, Smpte170M, Bt470Bg, DefinitionBased
    }
    internal enum ColorTransfer
    {
        Unknown = 0, Linear = 1, Srgb, Bt709, Bt1886, Pq, Hlg, Smpte170M, DefinitionBased
    }
    internal enum ColorMatrix
    {
        Unknown = 0, IdentityRgb = 1, Bt709Ncl, Bt2020Ncl, Bt2020Cl, Bt601
    }
    internal enum ColorRange
    {
        Unknown = 0, Full = 1, Limited, FloatUnbounded
    }
    public enum AlphaMode
    {
        Opaque, Straight, Premultiplied
    }
    public enum ImageTransport
    {
        DeferredGraph = 1, MaterializedSurface
    }
    public enum DrawPrecision
    {
        Float16 = 1, Float32
    }
    internal enum SurfaceFormat
    {
        R16G16B16A16Float = 1, R32G32B32A32Float, B8G8R8A8Unorm
    }

    public readonly record struct FrameBounds(float Left, float Top, float Right, float Bottom)
    {
        public bool IsValid => float.IsFinite(Left) && float.IsFinite(Top) && float.IsFinite(Right) &&
            float.IsFinite(Bottom) && Right >= Left && Bottom >= Top;
    }

    internal readonly record struct StorageDimensions(int Width, int Height)
    {
        public bool IsValid => Width > 0 && Height > 0;
    }

    internal readonly record struct TimelineFrameBounds(int Width, int Height)
    {
        public bool IsValid => Width > 0 && Height > 0;
        public System.Numerics.Vector4 CropRectangle => IsValid
            ? new(-Width / 2f, -Height / 2f, Width / 2f, Height / 2f) : System.Numerics.Vector4.Zero;
    }
}
