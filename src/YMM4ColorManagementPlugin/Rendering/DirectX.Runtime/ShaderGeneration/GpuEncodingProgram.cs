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

        private readonly Lazy<string> hlsl;

        private GpuEncodingProgram(ColorEncodingPlan plan, Func<string> generate, string symbol, bool stableRgb)
        {
            Plan = plan;
            hlsl = new(() =>
            {
                var source = generate();
                if (string.IsNullOrWhiteSpace(source) || Encoding.UTF8.GetByteCount(source) > 1024 * 1024)
                {
                    throw new ArgumentException("color-program-source-limit");
                }
                return source;
            });
            UsesStableRgb = stableRgb;
            this.symbol = symbol;
            tableLayout = plan.Transfer.TableData is { } table ? new(table) : null;
        }
        private GpuEncodingProgram(GpuEncodingProgram program)
        {
            Plan = program.Plan;
            hlsl = program.hlsl;
            UsesStableRgb = program.UsesStableRgb;
            symbol = program.symbol;
            tableLayout = program.tableLayout;
        }
        public ColorEncodingPlan Plan
        {
            get;
        }
        public string PlanIdentity => Plan.PlanIdentity;
        public string HlslSource => hlsl.Value;
        public string FunctionPrefix => "cm_" + symbol;
        internal bool UsesStableRgb { get; }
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
                || !HasSharedTransfer(before.Plan) || !HasSharedTransfer(after.Plan))
            {
                return null;
            }

            return new(encode)
            {
                ResolvedDescription = encode.ResolvedDescription,
                ConversionDecoder = decode
            };
        }
        internal static bool HasSharedTransfer(ColorEncodingPlan plan)
            => plan.Transfer.Red.Kind == ChannelCurveKind.BuiltIn
                && ReferenceEquals(plan.Transfer.Red, plan.Transfer.Green)
                && ReferenceEquals(plan.Transfer.Red, plan.Transfer.Blue);
        internal static GpuEncodingProgram? GenerateReinterpret(YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan before,
            YMM4ColorManagementPlugin.ColorModel.Compilation.ResolvedRgbEncodingPlan after)
        {
            var encode = GenerateResolvedForRuntime(before);
            var decode = GenerateResolvedForRuntime(after);
            if (!encode.HasInverse || encode.TableLayout is not null || decode.TableLayout is not null ||
                !HasSharedTransfer(before.Plan) || !HasSharedTransfer(after.Plan))
            {
                return null;
            }

            return new(decode)
            {
                ResolvedDescription = decode.ResolvedDescription,
                ReinterpretEncoder = encode
            };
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
        private static GpuEncodingProgram GenerateCore(ColorEncodingPlan plan, bool stableRgb, string symbol = RuntimeSymbol)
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

            var sharedTransfer = HasSharedTransfer(plan);
            if (plan.Transfer.Hlg is not null && !sharedTransfer)
            {
                throw new NotSupportedException("color-program-hlg-curve-shape");
            }

            // 作業色の変換と共通グラフは係数と曲線表を直接使う。
            // チャンネル別のテーブルと従来形式は準備時にサイズと形式を検査する。
            if (!sharedTransfer && !curves.All(curve => curve.Kind == ChannelCurveKind.Table))
            {
                throw new NotSupportedException("color-program-mixed-channel-curves");
            }

            var program = new GpuEncodingProgram(plan, GenerateSource, symbol, stableRgb);
            if (!sharedTransfer || !stableRgb)
            {
                _ = program.HlslSource;
            }
            return program;

            string GenerateSource() => sharedTransfer
                ? ScalarEncodingHlsl.Generate(symbol, plan, stableRgb)
                : TableEncodingHlsl.Generate(symbol, plan.Transfer.TableData!,
                    (float)plan.Transfer.DomainMinimum, (float)plan.Transfer.DomainMaximum, plan.ScaleTo100Nits,
                    plan.RgbToCanonical.Values.ToArray(), plan.CanonicalToRgb.Values.ToArray(), plan.HasInverse, stableRgb);
        }
    }
}
