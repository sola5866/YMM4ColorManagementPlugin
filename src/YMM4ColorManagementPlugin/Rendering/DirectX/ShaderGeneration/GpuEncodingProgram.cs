using YMM4ColorManagementPlugin.PluginApi.Frames;
using YMM4ColorManagementPlugin.PluginApi.Color;
using System.Text;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.Rendering.DirectX.Transforms;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    /// <summary>生成したソースと転送配置です。GPU のコンパイルと実行はそれぞれ後段が担当します。</summary>
    internal sealed class GpuEncodingProgram
    {
        private const string RuntimeSymbol = "ymm4_runtime_encoding";
        private readonly string symbol;

        private GpuEncodingProgram(ColorEncodingPlan plan, string source, string symbol)
        {
            if (string.IsNullOrWhiteSpace(source) || Encoding.UTF8.GetByteCount(source) > 1024 * 1024)
            {
                throw new ArgumentException("color-program-source-limit");
            }

            Plan = plan;
            HlslSource = source;
            this.symbol = symbol;
            tableLayout = plan.Transfer.TableData is { } table ? new(table) : null;
        }
        private GpuEncodingProgram(GpuEncodingProgram program)
        {
            Plan = program.Plan;
            HlslSource = program.HlslSource;
            symbol = program.symbol;
            tableLayout = program.tableLayout;
        }
        public ColorEncodingPlan Plan
        {
            get;
        }
        public string PlanIdentity => Plan.PlanIdentity;
        public string HlslSource
        {
            get;
        }
        public string FunctionPrefix => "cm_" + symbol;
        public string? TableTextureName => TableLayout is null ? null : FunctionPrefix + "_table";
        private readonly GpuCurveTableLayout? tableLayout;
        public GpuCurveTableLayout? TableLayout => tableLayout ?? ConversionDecoder?.TableLayout;
        public bool HasInverse => Plan.HasInverse;
        internal PixelEncoding? ResolvedDescription
        {
            get; private init;
        }
        internal GpuEncodingProgram? InitialDecoder
        {
            get; private init;
        }
        internal GpuEncodingProgram? ReinterpretEncoder
        {
            get; private init;
        }
        internal GpuEncodingProgram? ConversionDecoder
        {
            get; private init;
        }
        internal string? LinearMappingSource
        {
            get; private init;
        }
        internal PqIndexedRgbToneLut? ToneLut
        {
            get; private init;
        }
        internal (AlphaMode Input, AlphaMode Output, PixelFormat OutputFormat)? PublicPixels { get; private init; }

        internal GpuEncodingProgram WithPublicPixels(AlphaMode input, AlphaMode output, PixelFormat outputFormat)
            => new(this)
            {
                ResolvedDescription = ResolvedDescription,
                ConversionDecoder = ConversionDecoder,
                LinearMappingSource = LinearMappingSource,
                ToneLut = ToneLut,
                PublicPixels = (input, output, outputFormat),
            };
        internal GpuEncodingProgram WithLinearMapping(string mapping, PqIndexedRgbToneLut? lut = null)
            => new(this)
            {
                ResolvedDescription = ResolvedDescription,
                ConversionDecoder = ConversionDecoder,
                LinearMappingSource = mapping,
                ToneLut = lut
            };
        // 一つのシェーダーに複数の変換を含める場合は、その変換の役割でシンボルを区別する。
        internal string QualifySource(string source, string role)
            => source.Replace(symbol, symbol + "_" + role, StringComparison.Ordinal);

        internal bool MatchesProgram(GpuEncodingProgram other)
            => ReferenceEquals(this, other)
                || Plan.MatchesPreparation(other.Plan) && MatchesSource(other)
                    && LinearMappingSource == other.LinearMappingSource && ReferenceEquals(ToneLut, other.ToneLut)
                    && PublicPixels == other.PublicPixels
                    && SameStage(InitialDecoder, other.InitialDecoder)
                    && SameStage(ReinterpretEncoder, other.ReinterpretEncoder)
                    && SameStage(ConversionDecoder, other.ConversionDecoder);

        private static bool SameStage(GpuEncodingProgram? left, GpuEncodingProgram? right)
            => ReferenceEquals(left, right) || left is not null && right is not null && left.MatchesProgram(right);

        internal bool MatchesSource(GpuEncodingProgram other)
            => symbol == other.symbol ? HlslSource == other.HlslSource
                : HlslSource == other.HlslSource.Replace(other.symbol, symbol, StringComparison.Ordinal);
        internal bool HasStagedValidation => ReinterpretEncoder is not null || ConversionDecoder is not null;
        internal static GpuEncodingProgram? GenerateRgbConversion(ColorEncodingPlan before, ColorEncodingPlan after, PixelEncoding target)
        {
            var decode = GenerateCore(before, true);
            var encode = GenerateCore(after, true);
            if (!encode.HasInverse || decode.TableLayout is not null && encode.TableLayout is not null)
            {
                return null;
            }

            return new(encode)
            {
                ResolvedDescription = target,
                ConversionDecoder = decode
            };
        }
        internal static GpuEncodingProgram? GenerateConversion(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan before,
            YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan after)
        {
            var decode = GenerateResolvedForRuntime(before);
            var encode = GenerateResolvedForRuntime(after);
            if (!encode.HasInverse || decode.TableLayout is not null || encode.TableLayout is not null
                || !SharedScalar(before.Plan) || !SharedScalar(after.Plan))
            {
                return null;
            }

            return new(encode)
            {
                ResolvedDescription = encode.ResolvedDescription,
                ConversionDecoder = decode
            };
        }
        private static bool SharedScalar(ColorEncodingPlan plan) => new[] { plan.Transfer.Red, plan.Transfer.Green, plan.Transfer.Blue }.All(curve =>
            curve.Kind == ChannelCurveKind.ScalarAst && ReferenceEquals(curve.DecodeAst, plan.Transfer.Red.DecodeAst)
                && ReferenceEquals(curve.EncodeAst, plan.Transfer.Red.EncodeAst));
        internal static GpuEncodingProgram? GenerateReinterpret(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan before,
            YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan after)
        {
            var encode = GenerateResolvedForRuntime(before);
            var decode = GenerateResolvedForRuntime(after);
            if (!encode.HasInverse || encode.TableLayout is not null || decode.TableLayout is not null || !Scalar(before.Plan) || !Scalar(after.Plan))
            {
                return null;
            }

            return new(decode)
            {
                ResolvedDescription = decode.ResolvedDescription,
                ReinterpretEncoder = encode
            };
            static bool Scalar(ColorEncodingPlan plan) => new[] { plan.Transfer.Red, plan.Transfer.Green, plan.Transfer.Blue }.All(curve =>
                curve.Kind == ChannelCurveKind.ScalarAst && ReferenceEquals(curve.DecodeAst, plan.Transfer.Red.DecodeAst)
                    && ReferenceEquals(curve.EncodeAst, plan.Transfer.Red.EncodeAst));
        }
        internal static GpuEncodingProgram? GenerateEncodedReinterpret(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan before,
            YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan after)
        {
            var compound = GenerateReinterpret(before, after);
            return compound is null ? null : new(compound)
            {
                ResolvedDescription = compound.ResolvedDescription,
                ReinterpretEncoder = compound.ReinterpretEncoder,
                InitialDecoder = GenerateResolvedForRuntime(before)
            };
        }
        public static GpuEncodingProgram GenerateResolved(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan prepared)
            => GenerateResolved(prepared, Generate);

        internal static GpuEncodingProgram GenerateResolvedForRuntime(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan prepared)
            => GenerateResolved(prepared, GenerateForRuntime);

        private static GpuEncodingProgram GenerateResolved(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan prepared,
            Func<ColorEncodingPlan, GpuEncodingProgram> generate)
        {
            ArgumentNullException.ThrowIfNull(prepared);
            var generated = generate(prepared.Plan);
            return new(generated)
            {
                ResolvedDescription = prepared.Description
            };
        }

        public static GpuEncodingProgram Generate(ColorEncodingPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);
            return GenerateCore(plan, false, symbol: plan.PlanIdentity[..48]);
        }

        internal static GpuEncodingProgram GenerateForRuntime(ColorEncodingPlan plan) => GenerateCore(plan, false);
        internal static GpuEncodingProgram GenerateRgbDecode(ColorEncodingPlan plan) => GenerateCore(plan, true);
        internal static GpuEncodingProgram GenerateArtifactRgbDecode(ColorEncodingPlan plan)
            => GenerateCore(plan, true, symbol: plan.PlanIdentity[..48]);
        internal static GpuEncodingProgram GenerateBackground(ColorEncodingPlan plan, int slot)
            => GenerateCore(plan, false, symbol: FormattableString.Invariant($"ymm4_background_{slot}"));
        internal static GpuEncodingProgram GeneratePreviewWorkingDecode(ColorEncodingPlan plan)
            => GenerateCore(plan, stableRgb: true, previewWorkingDecode: true);
        private static GpuEncodingProgram GenerateCore(ColorEncodingPlan plan, bool stableRgb, bool previewWorkingDecode = false, string symbol = RuntimeSymbol)
        {
            ArgumentNullException.ThrowIfNull(plan);
            var curves = new[] { plan.Transfer.Red, plan.Transfer.Green, plan.Transfer.Blue };
            for (var channel = 0; channel < 3; channel++)
            {
                if (curves[channel].Kind == ChannelCurveKind.Table && curves[channel].TableChannel != channel)
                {
                    throw new NotSupportedException("color-program-table-channel-mapping");
                }
            }

            var sharedScalar = curves.All(curve => curve.Kind == ChannelCurveKind.ScalarAst &&
                ReferenceEquals(curve.DecodeAst, curves[0].DecodeAst) && ReferenceEquals(curve.EncodeAst, curves[0].EncodeAst));
            if (plan.Transfer.Hlg is not null && !sharedScalar)
            {
                throw new NotSupportedException("color-program-hlg-curve-shape");
            }

            if (previewWorkingDecode && !sharedScalar)
            {
                throw new NotSupportedException("ordinary-drawing-program-unsupported");
            }

            var source = sharedScalar ? ScalarEncodingHlsl.Generate(symbol, plan, stableRgb, previewWorkingDecode)
                : curves.All(curve => curve.Kind == ChannelCurveKind.Table)
                    ? TableEncodingHlsl.Generate(symbol, plan.Transfer.TableData!,
                        (float)plan.Transfer.DomainMinimum, (float)plan.Transfer.DomainMaximum, plan.ScaleTo100Nits,
                        plan.RgbToCanonical.Values.ToArray(), plan.CanonicalToRgb.Values.ToArray(), plan.HasInverse, stableRgb)
                    : IccEncodingHlsl.Generate(symbol, plan, stableRgb);
            return new(plan, source, symbol);
        }
    }
}
