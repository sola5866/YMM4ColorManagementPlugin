using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi
{
    /// <summary>変換後の色、出力画素形式、アルファを指定します。</summary>
    public sealed record ColorConversionPlan
    {
        private ColorConversionPlan(ColorSpace target, ColorMapping mapping, ColorSpace? interpretInputAs,
            PixelFormat pixelFormat, AlphaMode alphaMode)
        {
            Target = target;
            Mapping = mapping;
            InterpretInputAs = interpretInputAs;
            PixelFormat = pixelFormat;
            AlphaMode = alphaMode;
        }

        public ColorSpace Target { get; }
        public ColorSpace? InterpretInputAs { get; }
        public ColorMapping Mapping { get; }
        public PixelFormat PixelFormat { get; }
        public AlphaMode AlphaMode { get; }

        public static ColorConversionPlan ForImage(ColorSpace target, ColorMapping? mapping = null,
            ColorSpace? interpretInputAs = null, PixelFormat pixelFormat = PixelFormat.Rgba32Float,
            AlphaMode alphaMode = AlphaMode.Premultiplied)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (!Enum.IsDefined(pixelFormat))
            {
                throw new ArgumentOutOfRangeException(nameof(pixelFormat));
            }

            if (!Enum.IsDefined(alphaMode))
            {
                throw new ArgumentOutOfRangeException(nameof(alphaMode));
            }

            return new(target, mapping ?? ColorMapping.None, interpretInputAs, pixelFormat, alphaMode);
        }
    }

    /// <summary>数値 RGB または ICC を変換先に指定します。</summary>
    public sealed record FrameColorConversionPlan
    {
        private FrameColorConversionPlan(FrameColor target, ColorMapping mapping, PixelFormat pixelFormat, AlphaMode alphaMode)
        {
            Target = target;
            Mapping = mapping;
            PixelFormat = pixelFormat;
            AlphaMode = alphaMode;
        }

        public FrameColor Target { get; }
        public ColorMapping Mapping { get; }
        public PixelFormat PixelFormat { get; }
        public AlphaMode AlphaMode { get; }

        public static FrameColorConversionPlan ForImage(FrameColor target, ColorMapping? mapping = null,
            PixelFormat pixelFormat = PixelFormat.Rgba32Float, AlphaMode alphaMode = AlphaMode.Premultiplied)
        {
            ArgumentNullException.ThrowIfNull(target);
            if (target is not (RgbFrameColor or IccRgbFrameColor))
            {
                throw new ArgumentException("数値 RGB または RGB ICC の変換先を指定してください。", nameof(target));
            }

            if (!Enum.IsDefined(pixelFormat))
            {
                throw new ArgumentOutOfRangeException(nameof(pixelFormat));
            }

            if (!Enum.IsDefined(alphaMode))
            {
                throw new ArgumentOutOfRangeException(nameof(alphaMode));
            }

            return new(target, mapping ?? ColorMapping.None, pixelFormat, alphaMode);
        }
    }

    /// <summary>CPU から読み取れるビットマップへ変換する要求です。</summary>
    public sealed record BitmapConversionPlan
    {
        private BitmapConversionPlan(ColorConversionPlan conversion) => Conversion = conversion;

        public ColorConversionPlan Conversion { get; }

        public static BitmapConversionPlan ForReadback(ColorSpace target, ColorMapping? mapping = null,
            ColorSpace? interpretInputAs = null, PixelFormat pixelFormat = PixelFormat.Bgra8Unorm,
            AlphaMode alphaMode = AlphaMode.Premultiplied)
            => new(ColorConversionPlan.ForImage(target, mapping, interpretInputAs, pixelFormat, alphaMode));
    }
}
