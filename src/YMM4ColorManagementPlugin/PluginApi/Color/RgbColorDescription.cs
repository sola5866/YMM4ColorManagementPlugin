using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.PluginApi.Color
{
    /// <summary>確定した RGB 座標系と、その解釈に使う定義を保持します。
    /// 発行側は変更不可の定義スナップショットを渡します。借用した可変の解決器は受け付けません。</summary>
    internal sealed class RgbColorDescription
    {
        public RgbColorDescription(ColorEncoding encoding, PixelEncoding pixels,
            RgbColorSemantics semantics, IColorDefinitionView definitions)
            : this(encoding, pixels, semantics, definitions, null)
        {
        }

        internal RgbColorDescription(ColorEncoding encoding, PixelEncoding pixels,
            RgbColorSemantics semantics, IColorDefinitionView definitions, ResolvedRgbColor? resolved)
        {
            ArgumentNullException.ThrowIfNull(definitions);
            RgbFrameContract.Validate(FrameStage.SourceRgb, pixels, encoding,
                PixelFormat.Rgba32Float, DrawPrecision.Float32, semantics);
            Encoding = encoding;
            Pixels = pixels;
            Semantics = semantics;
            Definitions = definitions;
            Resolved = resolved;
        }

        public ColorEncoding Encoding
        {
            get;
        }
        public PixelEncoding Pixels
        {
            get;
        }
        public RgbColorSemantics Semantics
        {
            get;
        }
        public IColorDefinitionView Definitions
        {
            get;
        }
        /// <summary>ホストが数値計画と一緒に発行した色記述です。従来のコンストラクターで作った場合は null です。</summary>
        public ResolvedRgbColor? Resolved
        {
            get;
        }
    }
}
