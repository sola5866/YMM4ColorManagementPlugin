using System.Runtime.CompilerServices;
using YMM4ColorManagementPlugin.ColorPipeline.Effects;
using YMM4ColorManagementPlugin.Integration.VideoEffects.Adapters;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;
using YukkuriMovieMaker.Project.Items;

namespace YMM4ColorManagementPlugin.Integration.VideoEffects.Sequences
{
    internal sealed class NativeEffectRoutePlanning
    {
        internal readonly record struct Inputs(NativeEffectSequence Sequence, object? NativeOwner, int[] Positions, int Next,
            IItem? SourceItem, ColorFrameInfo Header, EffectColorDescription? Available, EffectColorState Color,
            ColorEncoding Processing, ManagedEffectProcessingSemantics Semantics, IColorDefinitionView Definitions,
            double ProjectInputWhiteNits);

        private readonly ConditionalWeakTable<object, RouteCache> effectRoutes = new();
        internal static bool DisableRoutePlanningForTests
        {
            get; set;
        }
        private sealed record RouteShape(ExecutionDomain Domain, ExecutionContextStamp Context,
            FrameBounds Semantic, FrameBounds Drawing, FrameBounds Layout, FrameBounds Raster,
            StorageDimensions Storage, PixelFormat Format, ImageTransport Transport, DrawPrecision Precision,
            SurfaceFormat? Surface, bool Premultiplied);
        private sealed record RouteRowKey(HostObjectId Effect, HostObjectId Processor, string Conditions);
        private sealed class RouteCache
        {
            internal readonly EffectFrameRoutePreparation Preparation = new();
            internal RouteShape? Shape;
            internal EffectColorDescription? Available, Terminal;
            internal IReadOnlyList<RouteRowKey> Keys = [];
            internal IReadOnlyList<IReadOnlyList<EffectFrameRouteOption>> Rows = [];
            internal IReadOnlyList<EffectFrameRouteSelection>? Plan;
        }

        // RGB の局所経路では、従来の FP16 の色記述とコストを使う経路計画を省く。
        internal static bool CanPlan(EffectColorDescription? available, ManagedProcessorBinding first)
            => available?.RgbSemantics is null && !DisableRoutePlanningForTests
                && first.Participant is IEffectFramePlanningParticipant;

        internal EffectFrameRouteSelection? Prepare(Inputs input, ManagedProcessorBinding first,
            Func<ManagedEffectProjectColorContext?> getProjectOutput, Action checkCurrent, Func<int, bool> canReceiveEncoded)
        {
            var header = input.Header;
            var cache = effectRoutes.GetValue(input.NativeOwner ?? input.Sequence, _ => new());
            lock (cache)
            {
                try
                {
                    var definitions = input.Definitions;
                    var available = input.Available;
                    if (available is null)
                    {
                        if (!header.PixelEncoding.IsCanonical)
                        {
                            return null;
                        }

                        available = cache.Preparation.Describe(EffectFrameRequest.Canonical, input.Color, header.Encoding.NominalPeak, definitions);
                    }
                    var shape = new RouteShape(header.Frame.Domain, header.Context, header.SemanticBounds, header.DrawingBounds,
                        header.LayoutBounds, header.RasterBounds, header.Storage, header.PixelFormat, header.Transport,
                        header.Precision, header.SurfaceFormat, header.IsPremultiplied);
                    var rows = new List<IReadOnlyList<EffectFrameRouteOption>>();
                    var keys = new List<RouteRowKey>();
                    var basis = input.Sequence.Entries[input.Positions[input.Next]];
                    var color = input.Color;
                    var actual = available;
                    bool actualKnown = true;
                    double lastInputPeak = actual.Pixels.NominalPeak;
                    int end = input.Next;
                    var projectOutput = getProjectOutput();
                    var geometry = new EffectFramePlanningGeometry(header.SemanticBounds, header.DrawingBounds, header.LayoutBounds,
                        header.RasterBounds, header.Storage, header.PixelFormat, header.Precision, header.IsPremultiplied);
                    for (; end < input.Positions.Length && rows.Count < EffectFrameRoutePlanner.MaximumEffects; end++)
                    {
                        if (end > input.Next && input.Sequence.StartsParentGroup(input.Positions[end], input.SourceItem))
                        {
                            break;
                        }

                        var entry = input.Sequence.Entries[input.Positions[end]];
                        if (!ReferenceEquals(entry.TimeSource, basis.TimeSource) || entry.GroupIndex != basis.GroupIndex || entry.GroupCount != basis.GroupCount)
                        {
                            break;
                        }

                        var binding = end == input.Next ? first : input.Sequence.TryGetWarmManaged(input.NativeOwner, input.Positions[end]);
                        if (binding is null || !binding.Ticket.IsCurrent || binding.Factory != first.Factory
                            || binding.Participant is not IEffectFramePlanningParticipant participant)
                        {
                            break;
                        }

                        lastInputPeak = actual.Pixels.NominalPeak;
                        var declaration = participant.DescribeFormats(new(header.Frame, header.Context, geometry, actualKnown ? actual : null, color, input.Processing, input.Semantics,
                            definitions, input.ProjectInputWhiteNits, projectOutput));
                        checkCurrent();
                        if (declaration is not { PreservesGeometryAndStorage: true, PredictedOutputState: { } predicted }
                            || declaration.Options.Count > EffectFrameRoutePlanner.MaximumFormats)
                        {
                            break;
                        }

                        if (!actualKnown && !declaration.InputRepresentationIndependent)
                        {
                            break;
                        }

                        var options = new List<EffectFrameRouteOption>();
                        foreach (var option in declaration.Options)
                        {
                            if (option.Outputs.Requests.Count > EffectFrameRoutePlanner.MaximumFormats)
                            {
                                return null;
                            }

                            options.Add(new(cache.Preparation.Describe(option.Input, color, actual.Pixels.NominalPeak, definitions),
                                option.Outputs.Requests.Select(r => cache.Preparation.Describe(r, color, actual.Pixels.NominalPeak, definitions)).ToArray()));
                        }
                        if (options.Count == 0)
                        {
                            break;
                        }

                        rows.Add(options);
                        keys.Add(new(binding.Effect, binding.Processor, declaration.ConditionsFingerprint));
                        color = predicted;
                        // すべての候補で入力ピーク輝度が一致する場合に限り、後段の宣言を採用できる。
                        // 次の Update では実際の色状態を使い、予測した色状態をキャッシュしたり公開したりしない。
                        actual = options[0].Outputs[0];
                        actualKnown = options.SelectMany(o => o.Outputs).All(o => EffectFrameFormatSelector.Same(o, actual));
                        if (options.SelectMany(o => o.Outputs).Any(o => o.Pixels.NominalPeak != actual.Pixels.NominalPeak))
                        {
                            end++;
                            break;
                        }
                    }
                    if (rows.Count == 0)
                    {
                        return null;
                    }

                    var terminal = end >= input.Positions.Length || !canReceiveEncoded(end)
                        ? cache.Preparation.Describe(EffectFrameRequest.Canonical, color, lastInputPeak, definitions) : null;
                    if (cache.Shape != shape || !SameRouteColor(cache.Available, available) || !SameRouteColor(cache.Terminal, terminal)
                        || !cache.Keys.SequenceEqual(keys) || !SameRouteRows(cache.Rows, rows))
                    {
                        cache.Shape = shape;
                        cache.Available = available;
                        cache.Terminal = terminal;
                        cache.Keys = keys;
                        cache.Rows = rows;
                        cache.Plan = EffectFrameRoutePlanner.Plan(available, rows, terminal,
                            (a, b) => cache.Preparation.Cost(a, b, definitions));
                    }
                    return cache.Plan?.FirstOrDefault();
                }
                catch (NotSupportedException) { return null; }
                catch (ArgumentException) { return null; }
            }
        }

        private static bool SameRouteColor(EffectColorDescription? a, EffectColorDescription? b)
            => a is null ? b is null : b is not null && EffectFrameFormatSelector.Same(a, b);
        private static bool SameRouteRows(IReadOnlyList<IReadOnlyList<EffectFrameRouteOption>> a,
            IReadOnlyList<IReadOnlyList<EffectFrameRouteOption>> b)
        {
            if (a.Count != b.Count)
            {
                return false;
            }

            for (int i = 0; i < a.Count; i++)
            {
                if (a[i].Count != b[i].Count)
                {
                    return false;
                }

                for (int j = 0; j < a[i].Count; j++)
                {
                    if (!SameRouteColor(a[i][j].Input, b[i][j].Input) || a[i][j].Outputs.Count != b[i][j].Outputs.Count)
                    {
                        return false;
                    }

                    for (int k = 0; k < a[i][j].Outputs.Count; k++)
                    {
                        if (!SameRouteColor(a[i][j].Outputs[k], b[i][j].Outputs[k]))
                        {
                            return false;
                        }
                    }
                }
            }
            return true;
        }
    }
}
