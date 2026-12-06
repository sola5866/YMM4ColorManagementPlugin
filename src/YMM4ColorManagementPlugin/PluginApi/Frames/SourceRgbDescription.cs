using YMM4ColorManagementPlugin.PluginApi.FileSource;
using YMM4ColorManagementPlugin.PluginApi.Color;
namespace YMM4ColorManagementPlugin.PluginApi.Frames
{
    /// <summary>入力 RGB の座標系と、そこから参照できる素材の定義を保持する変更不可の記述です。</summary>
    internal sealed class SourceRgbDescription
    {
        public SourceRgbDescription(ColorEncoding encoding, PixelEncoding pixels, RgbColorSemantics semantics,
            IEnumerable<DefinitionSource>? definitions = null)
        {
            RgbFrameContract.Validate(FrameStage.SourceRgb, pixels, encoding, PixelFormat.Rgba32Float, DrawPrecision.Float32, semantics);
            var sources = (definitions ?? []).ToArray();
            if (sources.Length > 128 || sources.Any(x => x is null) || sources.Select(x => x.Reference).Distinct().Count() != sources.Length)
            {
                throw new ArgumentException("source-rgb-definitions-invalid");
            }

            Encoding = encoding;
            Pixels = pixels;
            Semantics = semantics;
            Definitions = Array.AsReadOnly(sources);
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
        public IReadOnlyList<DefinitionSource> Definitions
        {
            get;
        }
        public bool Matches(ColorFrameInfo header) => header.Stage == FrameStage.SourceRgb && header.PixelFormat == PixelFormat.Rgba32Float
            && header.Precision == DrawPrecision.Float32 && header.PixelEncoding.Equals(Encoding) && header.Encoding == Pixels && header.RgbSemantics == Semantics;
    }
}
