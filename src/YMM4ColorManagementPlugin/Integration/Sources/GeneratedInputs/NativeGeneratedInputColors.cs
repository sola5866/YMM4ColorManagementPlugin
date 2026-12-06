using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Integration.Sources.GeneratedInputs
{
    /// <summary>生成入力の色準備を保持します。画像やフレームの更新番号は保持しません。</summary>
    internal sealed class NativeGeneratedInputColors
    {
        private const int Capacity = 8;
        private readonly List<Entry> entries = [];
        private readonly ColorEncodingPlanCache plans = new();

        internal sealed record Prepared(GpuEncodingProgram Program, RgbColorDescription FrameColor, EffectColorDescription Actual);
        private sealed record Entry(SourceRgbDescription? Source, double WhiteNits, Prepared Color);

        // source が null の場合は、標準ソースの sRGB として受付済みの入力です。
        internal Prepared Prepare(SourceRgbDescription? source, double sdrPlacementWhiteNits)
            => Prepare(source, sdrPlacementWhiteNits, out _);

        internal Prepared Prepare(SourceRgbDescription? source, double sdrPlacementWhiteNits, out bool created)
        {
            // 絶対輝度の入力にはプロジェクトの配置白を適用しない。
            var whiteNits = source is null || source.Semantics.Luminance == RgbLuminanceState.RelativeWhite
                ? sdrPlacementWhiteNits
                : 100;
            lock (entries)
            {
                created = false;
                foreach (var entry in entries)
                {
                    if (ReferenceEquals(entry.Source, source) && entry.WhiteNits == whiteNits)
                    {
                        return entry.Color;
                    }
                }

                if (source is not null)
                {
                    foreach (var entry in entries)
                    {
                        if (entry.WhiteNits == whiteNits && entry.Source is { } previous && SameColor(previous, source))
                        {
                            return entry.Color;
                        }
                    }
                }

                var prepared = source is null ? PrepareStockSrgb(whiteNits) : PreparePublished(source, whiteNits);
                if (entries.Count == Capacity)
                {
                    entries.RemoveAt(0);
                }

                entries.Add(new(source, whiteNits, prepared));
                created = true;
                return prepared;
            }
        }

        private static bool SameColor(SourceRgbDescription previous, SourceRgbDescription source)
        {
            if (!previous.Encoding.Equals(source.Encoding) || previous.Pixels != source.Pixels || previous.Semantics != source.Semantics ||
                previous.Definitions.Count != source.Definitions.Count)
            {
                return false;
            }

            for (var index = 0; index < previous.Definitions.Count; index++)
            {
                var before = previous.Definitions[index];
                var current = source.Definitions[index];
                if (before.Reference != current.Reference || before.Json != current.Json)
                {
                    return false;
                }
            }
            return true;
        }

        private Prepared PreparePublished(SourceRgbDescription source, double whiteNits)
        {
            if (source.Pixels.Alpha != AlphaMode.Premultiplied)
            {
                throw new NotSupportedException("generated-rgb-requires-premultiplied-output");
            }

            var actual = SourceRgbDescriptionResolver.BindPlacement(source, whiteNits, plans);
            var plan = plans.Resolve(SourceRgbDescriptionResolver.View(source), new(actual.Encoding, actual.Semantics), requireInverse: false);
            return new(GpuEncodingProgram.GenerateResolvedForRuntime(plan), plan.FreezeActual(actual.Semantics.ReferenceKind), actual);
        }

        private static Prepared PrepareStockSrgb(double whiteNits)
        {
            var plan = ResolvedRgbEncodingPlan.CreateStandard("bt709-d65-srgb", new(whiteNits));
            var program = GpuEncodingProgram.GenerateResolvedForRuntime(plan);
            var frameColor = plan.FreezeActual(EffectReferenceKind.DisplayReferred);
            var actual = new EffectColorDescription(frameColor.Encoding, frameColor.Pixels,
                new(EffectReferenceKind.DisplayReferred, plan.Description.ReferenceWhite, plan.Description.NominalPeak), EffectSignalKind.Other)
            {
                RgbSemantics = frameColor.Semantics
            };
            return new(program, frameColor, actual);
        }

        internal void Clear()
        {
            lock (entries)
            {
                entries.Clear();
                plans.Clear();
            }
        }
    }
}
