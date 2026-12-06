using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.Effects;
using YukkuriMovieMaker.Player.Video;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.Transforms.PointChains
{
    // 公開処理器は画素単位の演算を宣言する。実際のコールバックを連結できるのはホストだけ。
    internal sealed class DirectXPublicRgbPointChainParticipant(IDirectXRgbPointMappingEffect effect,
        Func<ManagedEffectProjectColorContext?, ProjectColorContext> captureProject) : IDirectXRgbPointChainParticipant
    {
        private readonly ColorEncodingPlanCache colorPlans = new();
        private readonly GpuEncodingProgramCache programs = new();

        public DirectXRgbPointChainRequest? RgbPointChain
        {
            get; set;
        }

        public DirectXRgbPointChainPlan? PrepareRgbPointChain(IManagedEffectTransaction transaction, EffectColorState color,
            ColorFrameInfo input, object usage, NumericPixelPolicy policy)
        {
            if (usage is not TimelineSourceUsage timelineUsage
                || input.RgbSemantics is not { Luminance: RgbLuminanceState.Absolute } meaning)
            {
                return null;
            }

            try
            {
                var inputTarget = new EffectColorTarget(input.PixelEncoding,
                    new(meaning.ReferenceKind, input.Encoding.ReferenceWhite, input.Encoding.NominalPeak));
                var actual = colorPlans.DescribeActual(transaction.Definitions, inputTarget, false);
                if (actual.Pixels != input.Encoding || actual.RgbSemantics != meaning)
                {
                    return null;
                }

                var choice = effect.DescribePointMapping(actual, color, captureProject(transaction.ProjectOutputContext),
                    transaction.Definitions, timelineUsage);
                if (choice is null || choice.Mapping.Lut is not null)
                {
                    return null;
                }

                var output = colorPlans.DescribeActual(transaction.Definitions, choice.Target, true);
                var numerical = colorPlans.Resolve(transaction.Definitions, choice.Target, true);
                var mapping = programs.PrepareMapping(choice.Mapping, numerical.Plan);
                return Prepare(choice, transaction, color, input, output, policy, colorPlans, programs, mapping);
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal static DirectXRgbPointChainPlan? Prepare(DirectXRgbPointMapping choice, IManagedEffectTransaction transaction,
            EffectColorState color, ColorFrameInfo input, EffectColorDescription output, NumericPixelPolicy policy,
            ColorEncodingPlanCache colorPlans, GpuEncodingProgramCache programs, RgbMappingShaderSource.PreparedMapping mapping)
        {
            if (mapping.Lut is not null || input.RgbSemantics?.Luminance != RgbLuminanceState.Absolute)
            {
                return null;
            }

            var execution = PreparedRgbExecution.ForEffect(input, output, transaction.Definitions,
                transaction.Effect.ContextGeneration, transaction.Effect.OperationGeneration, policy, colorPlans,
                mapping.Source, programs);
            if (execution.Program is null || execution.IsAlias || execution.Format != PixelFormat.Rgba32Float)
            {
                return null;
            }

            var published = DirectXColorFrameAccess.FromRgbProcessing(color, output, choice.Reference,
                transaction.ProjectOutputContext, null, choice.Mappings);
            return new(new PublicationKey(output, choice), published, execution);
        }

        // 入力元とシェーダーの同等性は、DirectXRgbPointChainRequest が個別に検証する。
        private sealed class PublicationKey(EffectColorDescription output, DirectXRgbPointMapping choice) : IEquatable<PublicationKey>
        {
            public bool Equals(PublicationKey? other)
            {
                // SignalKind は選択時の分類。画素表現と、後段に渡す履歴・輝度で採用を判断する。
                if (other is null || !EffectFrameFormatSelector.SameRepresentation(output, other.Output)
                    || choice.Reference != other.Choice.Reference || choice.Mappings.Count != other.Choice.Mappings.Count)
                {
                    return false;
                }

                for (var i = 0; i < choice.Mappings.Count; i++)
                {
                    var a = choice.Mappings[i];
                    var b = other.Choice.Mappings[i];
                    if (a.Id != b.Id || a.SourcePeakStillApplies != b.SourcePeakStillApplies
                        || !SameLuminance(a.ContentLuminance, b.ContentLuminance))
                    {
                        return false;
                    }
                }
                return true;
            }

            private EffectColorDescription Output => output;
            private DirectXRgbPointMapping Choice => choice;
            public override bool Equals(object? obj) => obj is PublicationKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(output.Encoding, choice.Reference, choice.Mappings.Count);

            private static bool SameLuminance(ManagedEffectContentLuminance? a, ManagedEffectContentLuminance? b)
                => ReferenceEquals(a, b) || a is not null && b is not null
                    && a.ReferenceWhiteNits == b.ReferenceWhiteNits && a.NominalPeakNits == b.NominalPeakNits
                    && a.CurrentContentPeakNits == b.CurrentContentPeakNits && a.CurrentContentPeakProvenance == b.CurrentContentPeakProvenance;
        }
    }
}
