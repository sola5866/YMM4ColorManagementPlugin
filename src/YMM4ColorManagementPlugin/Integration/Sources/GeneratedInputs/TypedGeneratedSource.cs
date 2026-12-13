using Vortice.Direct2D1;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX;
using YMM4ColorManagementPlugin.Rendering.DirectX.Frames;
using ColorSpace = YMM4ColorManagementPlugin.PluginApi.ColorSpace;

namespace YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs
{
    // 標準出力との照合と更新番号の発行を、ここで行う。
    internal sealed class TypedGeneratedSource(IColorGeneratedSource source) : IGeneratedRgbSource
    {
        private long revision;
        private (ColorSpace Space, AlphaMode Alpha, SourceRgbDescription Description)? cachedColor;

        public GeneratedRgbSourceOutput? CurrentRgbOutput { get; private set; }

        internal void Complete(ID2D1Image? current, bool empty)
        {
            var outputs = source.ColorOutputs;
            if (outputs.Count == 0)
            {
                CurrentRgbOutput = CreateEmpty(current);
                return;
            }

            if (outputs.Count != 1 || empty || current?.NativePointer is null or 0
                || outputs[0].StandardImage?.NativePointer != current.NativePointer)
            {
                throw new InvalidOperationException("generated-rgb-output-not-current");
            }

            var info = outputs[0].ImageInfo;
            if (info.Color is not RgbFrameColor rgb ||
                info.Alpha is not (AlphaMode.Premultiplied or AlphaMode.Opaque) ||
                info.Origin is not (ColorOrigin.Known or ColorOrigin.Assumed) ||
                info.Precision is { } precision && !Enum.IsDefined(precision) ||
                info.SourceDpi is { } dpi && (!float.IsFinite(dpi.X) || !float.IsFinite(dpi.Y) || dpi.X <= 0 || dpi.Y <= 0) ||
                !ValidPeak(info.ToneOutputPeakNits) || !ValidPeak(info.ReferencePeakNits))
            {
                throw new NotSupportedException("Generated output metadata is unsupported.");
            }

            // 不透明画像のαは 1 なので、既存の乗算済み RGB の入力経路で同じ値を読める。
            var color = Describe(rgb.ColorSpace, AlphaMode.Premultiplied);
            CurrentRgbOutput = new(checked(++revision), new DirectXGeneratedRgbImageIdentity(current), color)
            {
                ImageInfo = info
            };
        }

        private static bool ValidPeak(double? nits) => nits is null || double.IsFinite(nits.Value) && nits.Value >= 0;

        private SourceRgbDescription Describe(ColorSpace space, AlphaMode alpha)
        {
            if (cachedColor is { } cached && cached.Space == space && cached.Alpha == alpha)
            {
                return cached.Description;
            }

            var color = PublicSourceColor.Describe(space, alpha);
            cachedColor = (space, alpha, color);
            return color;
        }

        private GeneratedRgbSourceOutput CreateEmpty(ID2D1Image? current)
        {
            var identity = current is { NativePointer: not 0 } ? new DirectXGeneratedRgbImageIdentity(current) : null;
            return GeneratedRgbSourceOutput.Empty(checked(++revision), identity, suppressEffects: true);
        }
    }
}
