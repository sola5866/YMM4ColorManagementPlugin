using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms
{
    internal sealed record EffectFrameRouteOption(EffectColorDescription Input, IReadOnlyList<EffectColorDescription> Outputs);
    internal sealed record EffectFrameRouteSelection(EffectColorDescription Input, EffectColorDescription Output);
    internal readonly record struct EffectFrameRouteCost(int Conversions, int Materializations, int Completions) : IComparable<EffectFrameRouteCost>
    {
        public int CompareTo(EffectFrameRouteCost other)
        {
            int c = Conversions.CompareTo(other.Conversions);
            if (c != 0)
            {
                return c;
            }

            c = Materializations.CompareTo(other.Materializations);
            return c != 0 ? c : Completions.CompareTo(other.Completions);
        }
        internal EffectFrameRouteCost Add(EffectFrameRouteCost b) => new(Conversions + b.Conversions, Materializations + b.Materializations, Completions + b.Completions);
    }

    internal sealed class EffectFrameRoutePreparation
    {
        private readonly ColorEncodingPlanCache programs = new();
        internal EffectFrameRouteCost Cost(EffectColorDescription from, EffectColorDescription to, IColorDefinitionView definitions)
        {
            if (EffectFrameFormatSelector.Same(from, to))
            {
                return default;
            }

            int stages = 1;
            if (!from.Encoding.IsCanonical && !to.Encoding.IsCanonical && !from.Encoding.Equals(to.Encoding))
            {
                var before = programs.Resolve(definitions, new(from.Encoding, from.Semantics), false);
                var after = programs.Resolve(definitions, new(to.Encoding, to.Semantics), true);
                if (GpuEncodingProgram.GenerateConversion(before, after) is null)
                {
                    stages = 2;
                }
            }
            return new(1, stages, stages);
        }
        internal EffectColorDescription Describe(EffectFrameRequest request, EffectColorState color,
            double inputPeak, IColorDefinitionView definitions)
        {
            var target = request.Representation switch
            {
                EffectFrameRepresentation.Canonical => new EffectColorTarget(ColorEncoding.Canonical,
                    new(EffectReferenceKind.DisplayReferred, 100, inputPeak)),
                EffectFrameRepresentation.Inherited when color.ProcessingSemantics is { ReferenceKind: not EffectReferenceKind.OpaqueLegacyCodeValue } semantics
                    => new EffectColorTarget(color.ProcessingEncoding, semantics),
                EffectFrameRepresentation.Explicit => request.Target!,
                _ => throw new NotSupportedException("Planning color meaning is unavailable.")
            };
            if (target.Encoding.IsCanonical)
            {
                target = new(ColorEncoding.Canonical, new(EffectReferenceKind.DisplayReferred, 100, inputPeak));
            }

            var description = programs.Describe(definitions, target, true);
            return !target.Encoding.IsCanonical ? description : new(ColorEncoding.Canonical,
                new(ColorPrimaries.Bt2020, ColorTransfer.Linear, ColorMatrix.IdentityRgb, ColorRange.FloatUnbounded, 100, inputPeak, 100, AlphaMode.Premultiplied, true, true, true),
                description.Semantics, description.SignalKind);
        }
    }

    /// <summary>値だけで候補を計画します。費用は経路の境界で確実に発生する処理の数で表します。
    /// 各段の色状態は参加処理器が別に予測します。シェーダー実行時間や未公開の内部処理は費用に含めません。</summary>
    internal static class EffectFrameRoutePlanner
    {
        internal const int MaximumFormats = 3, MaximumEffects = 32;
        private sealed record Path(EffectColorDescription Output, EffectFrameRouteCost Cost, IReadOnlyList<EffectFrameRouteSelection> Steps);

        internal static IReadOnlyList<EffectFrameRouteSelection>? Plan(EffectColorDescription input,
            IReadOnlyList<IReadOnlyList<EffectFrameRouteOption>> rows, EffectColorDescription? terminal,
            Func<EffectColorDescription, EffectColorDescription, EffectFrameRouteCost>? cost = null)
        {
            if (rows.Count == 0 || rows.Count > MaximumEffects)
            {
                return null;
            }

            cost ??= (a, b) => EffectFrameFormatSelector.Same(a, b) ? default : new(1, 1, 1);
            List<Path> paths = [new(input, default, Array.Empty<EffectFrameRouteSelection>())];
            foreach (var row in rows)
            {
                if (row.Count == 0 || row.Count > MaximumFormats)
                {
                    return null;
                }

                var outputs = new List<EffectColorDescription>();
                foreach (var option in row)
                {
                    if (option.Outputs.Count == 0 || option.Outputs.Count > MaximumFormats)
                    {
                        return null;
                    }

                    foreach (var output in option.Outputs)
                    {
                        if (!outputs.Any(o => EffectFrameFormatSelector.Same(o, output)))
                        {
                            outputs.Add(output);
                        }
                    }
                }
                if (outputs.Count > MaximumFormats)
                {
                    return null;
                }

                var next = new List<Path>();
                foreach (var option in row)
                {
                    foreach (var output in option.Outputs)
                    {
                        foreach (var previous in paths)
                        {
                            var total = previous.Cost.Add(cost(previous.Output, option.Input));
                            var existing = next.FindIndex(p => EffectFrameFormatSelector.Same(p.Output, output));
                            // 費用が小さい場合だけ経路を差し替え、同点では宣言順を維持する。
                            if (existing >= 0 && next[existing].Cost.CompareTo(total) <= 0)
                            {
                                continue;
                            }

                            var path = new Path(output, total, previous.Steps.Append(new(option.Input, output)).ToArray());
                            if (existing < 0)
                            {
                                next.Add(path);
                            }
                            else
                            {
                                next[existing] = path;
                            }
                        }
                    }
                }

                paths = next;
            }
            return paths.OrderBy(p => terminal is null ? p.Cost : p.Cost.Add(cost(p.Output, terminal)))
                .First().Steps;
        }
    }
}
