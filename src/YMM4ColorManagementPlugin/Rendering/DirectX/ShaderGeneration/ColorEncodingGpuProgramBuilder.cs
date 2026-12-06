using YMM4ColorManagementPlugin.PluginApi.Color;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal enum ColorEncodingDirection
    {
        Decode, Encode
    }

    internal enum NumericPixelPolicy
    {
        Strict, StandardCompatible
    }
    internal enum ColorEncodingNumericStorage
    {
        Legacy16, Rgb32, Rgb32To16
    }

    /// <summary>共有のストレート RGB 符号化プログラムを GPU で実行するコードを生成します。CST の処理方針は呼び出し側が指定します。</summary>
    internal static class ColorEncodingGpuProgramBuilder
    {
        public static string BuildComputeShader(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity = false)
            => BuildComputeShader(program, direction, identity, NumericPixelPolicy.Strict);

        internal static string BuildComputeShader(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity, NumericPixelPolicy numericPolicy,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            => storagePolicy != ColorEncodingNumericStorage.Legacy16 && (program.InitialDecoder is not null || program.ReinterpretEncoder is not null)
                ? throw new NotSupportedException("rgb-explicit-reinterpretation-stage-required")
                : program.InitialDecoder is { } initial ? BuildEncodedReinterpret(program, initial, direction, identity, numericPolicy)
                : program.ConversionDecoder is { } decoder ? ColorEncodingConversionProgram.Build(program, decoder, direction, identity, numericPolicy, storagePolicy)
                : program.ReinterpretEncoder is { } before ? BuildReinterpret(program, before, direction, identity, numericPolicy)
                : BuildShader(program, direction, identity, numericPolicy: numericPolicy, storagePolicy: storagePolicy);

        // 遅延評価グラフの出力を維持するため、全画素を検証し、使用しない Half の画像は生成しない。
        internal static string BuildValidationShader(GpuEncodingProgram program, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
            => BuildShader(program, ColorEncodingDirection.Decode, true, validationOnly: true, numericPolicy: numericPolicy, storagePolicy: storagePolicy);

        // 通常のネイティブエフェクトは、Half で表せる範囲より小さい有限の FP32 被覆率を返すことがある。
        // ビット 64 は透明黒に丸めたことを示す。無効画素としては扱わない。
        internal static string BuildOrdinaryShader(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity, bool validationOnly, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict)
        {
            if (program.HasStagedValidation)
            {
                throw new NotSupportedException("ordinary-staged-program-unsupported");
            }

            return BuildShader(program, direction, identity, validationOnly: validationOnly, normalizeTransparentAlpha: true, numericPolicy: numericPolicy);
        }
        internal static string BuildOrdinaryPixelStage(GpuEncodingProgram program, ColorEncodingDirection direction, bool inlineRecovery = false,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
        {
            if (inlineRecovery && storagePolicy == ColorEncodingNumericStorage.Rgb32 && direction == ColorEncodingDirection.Encode && ColorEncodingConversionProgram.CanDraw(program))
            {
                return ColorEncodingConversionProgram.BuildDrawingStage(program);
            }

            if (program.HasStagedValidation || program.TableLayout is not null)
            {
                throw new NotSupportedException("ordinary-drawing-program-unsupported");
            }

            return BuildShader(program, direction, false, stageOnly: true, normalizeTransparentAlpha: true,
                numericPolicy: inlineRecovery ? NumericPixelPolicy.StandardCompatible : NumericPixelPolicy.Strict, storagePolicy: storagePolicy);
        }

        // この経路を使うのは、Compatible モードで生成した実体化シェーダーだけ。
        // 各 Apply は従来の順で演算の前後に値を補正して量子化する。
        // 省略するのは診断用 UAV への集約だけ。
        internal static string BuildFiniteComputeShader(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity, bool normalizeTransparentAlpha,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
        {
            if (storagePolicy == ColorEncodingNumericStorage.Rgb32To16 || normalizeTransparentAlpha && storagePolicy != ColorEncodingNumericStorage.Legacy16)
            {
                throw new NotSupportedException("finite-shader-storage-strategy");
            }

            var source = normalizeTransparentAlpha
                ? BuildOrdinaryShader(program, direction, identity, false, NumericPixelPolicy.StandardCompatible)
                : BuildComputeShader(program, direction, identity, NumericPixelPolicy.StandardCompatible, storagePolicy);
            source = source.Replace("RWTexture2D<uint> Ymm4EncodingValidation : register(u1);", "", StringComparison.Ordinal);
            source = System.Text.RegularExpressions.Regex.Replace(source,
                @"InterlockedOr\(Ymm4EncodingValidation\[uint2\(0,0\)\],[^;]*;", "{}",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (source.Contains("Ymm4EncodingValidation", StringComparison.Ordinal))
            {
                throw new NotSupportedException("finite-shader-unrecognized-diagnostic-output");
            }

            return source + "\n// finite-by-construction-v1";
        }
        internal static string BuildRgbIdentityRecoveryStage(GpuEncodingProgram program)
            => BuildShader(program, ColorEncodingDirection.Decode, true, stageOnly: true,
                numericPolicy: NumericPixelPolicy.StandardCompatible, storagePolicy: ColorEncodingNumericStorage.Rgb32);

        internal static string BuildPreviewWorkingDecodeStage(GpuEncodingProgram program)
            => BuildShader(program, ColorEncodingDirection.Decode, identity: false, stageOnly: true,
                storagePolicy: ColorEncodingNumericStorage.Rgb32, previewWorkingDecode: true);

        // 描画で RGB の変換と量子化は済んでいる。元の検証理由を保持し、
        // 公開前に専用の FP16 候補でビット 64 に当たる画素だけを正規化する。
        internal const string DrawingScanShader = """
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    float4 value=Ymm4EncodingOutput[id.xy];
    if(value.a<0.0)
    {
        uint reason=(uint)-value.a,previous;
        InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],reason,previous);
        if(reason==64u)Ymm4EncodingOutput[id.xy]=0.0;
    }
}
""";
        private static string BuildEncodedReinterpret(GpuEncodingProgram after, GpuEncodingProgram initial, ColorEncodingDirection direction, bool identity, NumericPixelPolicy numericPolicy)
        {
            if (direction != ColorEncodingDirection.Decode || identity)
            {
                throw new NotSupportedException("encoded-reinterpret-direction");
            }

            var before = after.ReinterpretEncoder!;
            var first = initial.QualifySource(BuildShader(initial, ColorEncodingDirection.Decode, false, stageOnly: true, numericPolicy: numericPolicy), "initial")
                .Replace("Ymm4Encoding", "Ymm4Initial", StringComparison.Ordinal);
            var encode = before.QualifySource(BuildShader(before, ColorEncodingDirection.Encode, false, stageOnly: true, numericPolicy: numericPolicy), "before")
                .Replace("Ymm4Encoding", "Ymm4Before", StringComparison.Ordinal);
            var decode = BuildShader(after, ColorEncodingDirection.Decode, false, stageOnly: true, numericPolicy: numericPolicy);
            return first + encode + decode + """
Texture2D<float4> Ymm4EncodingInput : register(t0);
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id:SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    precise float4 currentRgb,encoded=0.0,decoded=0.0;
    uint initialFlags=Ymm4InitialApply(Ymm4EncodingInput.Load(int3(id.xy,0)),currentRgb);
    uint encodeFlags=0u,decodeFlags=0u;
    if(initialFlags==0u || (initialFlags&128u)!=0u)encodeFlags=Ymm4BeforeApply(currentRgb,encoded);
    if((initialFlags==0u || (initialFlags&128u)!=0u) && (encodeFlags==0u || (encodeFlags&128u)!=0u))decodeFlags=Ymm4EncodingApply(encoded,decoded);
    uint previous;
    if((initialFlags|encodeFlags|decodeFlags)!=0u)
        InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],initialFlags|(encodeFlags<<8u)|(decodeFlags<<16u),previous);
    Ymm4EncodingOutput[id.xy]=decoded;
}
""";
        }

        private static string BuildReinterpret(GpuEncodingProgram after, GpuEncodingProgram before, ColorEncodingDirection direction, bool identity, NumericPixelPolicy numericPolicy)
        {
            if (direction != ColorEncodingDirection.Decode || identity)
            {
                throw new NotSupportedException("reinterpret-direction");
            }
            // 数値計算プログラムの識別子が同じでも関数が衝突しないよう、段階ごとに接頭辞を変える。
            var encode = before.QualifySource(BuildShader(before, ColorEncodingDirection.Encode, false, stageOnly: true, numericPolicy: numericPolicy), "before")
                .Replace("Ymm4Encoding", "Ymm4Before", StringComparison.Ordinal);
            var decode = BuildShader(after, ColorEncodingDirection.Decode, false, stageOnly: true, numericPolicy: numericPolicy);
            return encode + decode + """

Texture2D<float4> Ymm4EncodingInput : register(t0);
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    precise float4 encoded;
    uint encodeFlags=Ymm4BeforeApply(Ymm4EncodingInput.Load(int3(id.xy,0)),encoded);
    precise float4 decoded=0.0;
    uint decodeFlags=0u;
    if(encodeFlags==0u || (encodeFlags&128u)!=0u)decodeFlags=Ymm4EncodingApply(encoded,decoded);
    uint previous;
    if((encodeFlags|decodeFlags)!=0u)InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],encodeFlags|(decodeFlags<<8u),previous);
    Ymm4EncodingOutput[id.xy]=decoded;
}
""";
        }

        // 公開する固定サンプラーは従来どおり検証する。レンジ展開と行列計算は
        // 単体入力アセンブリと共有する。
        public static string BuildOpaqueRgbDecodeShader(GpuEncodingProgram program, string inputDeclarations, string inputExpression)
        {
            ArgumentNullException.ThrowIfNull(program);
            ArgumentException.ThrowIfNullOrWhiteSpace(inputDeclarations);
            ArgumentException.ThrowIfNullOrWhiteSpace(inputExpression);
            if (program.TableTextureName is not null)
            {
                throw new NotSupportedException("native-rgb-table-program-unsupported");
            }

            var (minimum, maximum) = RawDomain(program);
            return SourceRgbShaderSource.Opaque(inputDeclarations, inputExpression, minimum, maximum);
        }
        public static string BuildPackedOpaqueRgbDecodeShader(GpuEncodingProgram program, bool limitedRange)
        {
            ArgumentNullException.ThrowIfNull(program);
            if (limitedRange && program.TableTextureName is not null)
            {
                throw new NotSupportedException("packed-rgb-table-program-unsupported");
            }

            var (minimum, maximum) = RawDomain(program);
            return SourceRgbShaderSource.Packed(limitedRange, minimum, maximum);
        }
        public static string BuildPlanarOpaqueRgbDecodeShader(GpuEncodingProgram program, int bitDepth, bool limitedRange)
        {
            ArgumentNullException.ThrowIfNull(program);
            if (program.TableTextureName is not null)
            {
                throw new NotSupportedException("planar-rgb-table-program-unsupported");
            }

            var (minimum, maximum) = RawDomain(program);
            return SourceRgbShaderSource.PlanarRgb(bitDepth, limitedRange, minimum, maximum);
        }
        public static string BuildPlanarOpaqueYuvDecodeShader(GpuEncodingProgram program, int bitDepth,
            int horizontalSubsampling, int verticalSubsampling, bool bottomSited, bool limitedRange, double kr, double kb)
            => BuildRawYuv(program, bitDepth, horizontalSubsampling, verticalSubsampling, bottomSited, limitedRange, kr, kb, false);
        public static string BuildSemiPlanarOpaqueYuvDecodeShader(GpuEncodingProgram program, int bitDepth, bool bottomSited, bool limitedRange, double kr, double kb)
        {
            if (bitDepth is not (8 or 10))
            {
                throw new ArgumentOutOfRangeException(nameof(bitDepth));
            }

            return BuildRawYuv(program, bitDepth, 2, 2, bottomSited, limitedRange, kr, kb, true);
        }
        private static string BuildRawYuv(GpuEncodingProgram program, int bitDepth, int horizontal, int vertical, bool bottom, bool limited, double kr, double kb, bool interleaved)
        {
            ArgumentNullException.ThrowIfNull(program);
            if (program.TableTextureName is not null)
            {
                throw new NotSupportedException("planar-yuv-table-program-unsupported");
            }

            var (minimum, maximum) = RawDomain(program);
            return SourceRgbShaderSource.Yuv(bitDepth, horizontal, vertical, bottom, limited, kr, kb, interleaved, minimum, maximum);
        }
        private static (float?, float?) RawDomain(GpuEncodingProgram program) => program.Plan.Transfer.RejectOutsideDomain
            ? ((float)program.Plan.Transfer.DomainMinimum, (float)program.Plan.Transfer.DomainMaximum) : (null, null);

        internal static string BuildShader(GpuEncodingProgram program, ColorEncodingDirection direction, bool identity,
            int opaqueRgbBitDepth = 0, string? inputDeclarations = null, string? inputExpression = null, bool stageOnly = false, bool validationOnly = false, bool normalizeTransparentAlpha = false, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16, bool previewWorkingDecode = false)
        {
            ArgumentNullException.ThrowIfNull(program);
            if (!Enum.IsDefined(storagePolicy))
            {
                throw new ArgumentOutOfRangeException(nameof(storagePolicy));
            }

            var fullFloatOutput = storagePolicy == ColorEncodingNumericStorage.Rgb32;
            if (!Enum.IsDefined(direction))
            {
                throw new ArgumentOutOfRangeException(nameof(direction));
            }

            if (direction == ColorEncodingDirection.Encode && !program.HasInverse && !identity)
            {
                throw new NotSupportedException("color-encoding-inverse-unavailable");
            }

            var source = program.HlslSource;
            var identityDomain = storagePolicy != ColorEncodingNumericStorage.Legacy16 && identity && program.Plan.Transfer.RejectOutsideDomain
                ? "any(inputValue.rgb/inputValue.a < " + ((float)program.Plan.Transfer.DomainMinimum).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ") || any(inputValue.rgb/inputValue.a > " + ((float)program.Plan.Transfer.DomainMaximum).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + ")"
                : null;
            if (program.TableTextureName is { } texture)
            {
                source = source.Replace("Texture2D<float4> " + texture + ";", "Texture2D<float4> " + texture + " : register(t1);", StringComparison.Ordinal);
            }

            var function = program.FunctionPrefix + (direction == ColorEncodingDirection.Decode ? "_decode" : "_encode");
            var operation = identity ? "inputValue.rgb" : function + "(inputValue.rgb / inputValue.a) * inputValue.a";
            var linearPma = !identity && storagePolicy != ColorEncodingNumericStorage.Legacy16
                && program.Plan.Transfer.Hlg is null && !program.Plan.Transfer.RejectOutsideDomain
                && new[] { program.Plan.Transfer.Red, program.Plan.Transfer.Green, program.Plan.Transfer.Blue }.All(curve => Linear(curve, direction));
            if (linearPma)
            {
                source += RgbMappingShaderSource.LinearPma(program.Plan, direction, program.FunctionPrefix, out operation);
            }

            const string transparentCheck = "if (any(inputValue.rgb!=0.0)) return 4u;";
            const string transparentValue = "inputValue";
            var inputDeclaration = inputDeclarations ?? (opaqueRgbBitDepth == 0 ? "Texture2D<float4> Ymm4EncodingInput : register(t0);" :
                "Texture2D<uint> Ymm4EncodingInput : register(t0);\nTexture2D<uint> Ymm4EncodingGreen : register(t1);\nTexture2D<uint> Ymm4EncodingBlue : register(t2);");
            var inputLoad = inputExpression ?? (opaqueRgbBitDepth == 0 ? "Ymm4EncodingInput.Load(int3(id.xy,0))" :
                $"float4(float3(Ymm4EncodingInput.Load(int3(id.xy,0)),Ymm4EncodingGreen.Load(int3(id.xy,0)),Ymm4EncodingBlue.Load(int3(id.xy,0))) / {(1 << opaqueRgbBitDepth) - 1}.0,1.0)");
            // D3D の暗黙の精度縮小は 0 方向へ丸める。最近接偶数丸めの Half のビットを明示的に作り、
            // FP32 に正確に展開して格納する。対象は [-65504,65504] の有限値に限る。
            // uint 演算を使うため、ゼロの符号も保てる。
            // 公開する FP16 で実際に 0 に丸められる正のアルファだけを拒否する。
            var pixel = source + $$"""




uint Ymm4EncodingHalfBits(float value)
{
    uint bits=asuint(value), sign=(bits>>16)&0x8000u;
    uint magnitude=bits&0x7fffffffu, exponent=magnitude>>23;
    if (exponent<102u) return sign;
    if (exponent<113u)
    {
        uint significand=(magnitude&0x7fffffu)|0x800000u;
        uint shift=126u-exponent;
        uint result=significand>>shift;
        uint remainder=significand&((1u<<shift)-1u), halfway=1u<<(shift-1u);
        if (remainder>halfway || (remainder==halfway && (result&1u)!=0u)) result++;
        return sign|result;
    }
    uint rounded=magnitude-0x38000000u+0xfffu+((magnitude>>13)&1u);
    return sign|(rounded>>13);
}
float4 Ymm4EncodingQuantize(float4 value)
{
    return f16tof32(uint4(Ymm4EncodingHalfBits(value.x),Ymm4EncodingHalfBits(value.y),
        Ymm4EncodingHalfBits(value.z),Ymm4EncodingHalfBits(value.w)));
}
uint Ymm4EncodingApply(float4 inputValue,out float4 result)
{
    result=0.0;
    if (!all(isfinite(inputValue))) return 1u;
    if (inputValue.a<0.0 || inputValue.a>1.0) return 2u;
    if (inputValue.a==0.0)
    {
        {{transparentCheck}}
        result={{transparentValue}}; return 0u;
    }

    {{(normalizeTransparentAlpha || fullFloatOutput ? "" : "if ((Ymm4EncodingHalfBits(inputValue.a)&0x7fffu)==0u) return 8u;")}}
    {{(identityDomain is null ? "" : "if (" + identityDomain + ") return 16u;\n    ")}}precise float3 outputRgb={{operation}};
    if (!all(isfinite(outputRgb))) return 16u;
    {{(fullFloatOutput ? "" : "if (any(abs(outputRgb)>65504.0)) return 32u;")}}
    {{(normalizeTransparentAlpha && !fullFloatOutput ? "if ((Ymm4EncodingHalfBits(inputValue.a)&0x7fffu)==0u) { result=0.0; return 64u; }\n    " : "")}}result={{(fullFloatOutput ? "float4(outputRgb,inputValue.a)" : "Ymm4EncodingQuantize(float4(outputRgb,inputValue.a))")}};
    return 0u;
}
""";
            if (fullFloatOutput)
            {
                // RGBv2 は IEEE 浮動小数点の値をそのまま運ぶ。発行時に数値の有効性を条件にしない。
                var previewLinearInput = previewWorkingDecode && linearPma ? """
                inputValue.rgb = float3(Ymm4PreviewIsNaN(inputValue.r) ? 0.0 : inputValue.r,
                                        Ymm4PreviewIsNaN(inputValue.g) ? 0.0 : inputValue.g,
                                        Ymm4PreviewIsNaN(inputValue.b) ? 0.0 : inputValue.b);
                """ : "";
                var begin = pixel.IndexOf("uint Ymm4EncodingApply(", StringComparison.Ordinal);
                pixel = pixel[..begin] + $$"""
uint Ymm4EncodingApply(float4 inputValue,out float4 result)
{
    {{previewLinearInput}}
    {{(identity ? "result=inputValue;" : "if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=" + operation + "; result=float4(outputRgb,inputValue.a);")}}
    return 0u;
}
""";
            }
            if (!fullFloatOutput && numericPolicy == NumericPixelPolicy.StandardCompatible)
            {
                // 有効な値に対する従来の演算と Half への丸めを維持する。
                // ビット 128 は数値を補正したことを示す。GPU への送信失敗とは区別する。
                pixel = pixel.Replace("uint Ymm4EncodingApply(", "uint Ymm4EncodingStrictApply(", StringComparison.Ordinal) + $$"""
float Ymm4EncodingFinite(float x)
{
    return isnan(x)?0.0:isinf(x)?(x<0.0?-65504.0:65504.0):x;
}
uint Ymm4EncodingApply(float4 inputValue,out float4 result)
{
    uint reason=Ymm4EncodingStrictApply(inputValue,result);
    if(reason==0u || reason==64u)return reason;
    uint recovered=128u|reason;
    if(isnan(inputValue.a) || inputValue.a<=0.0) {result=0.0;return recovered;}
    if(isinf(inputValue.a))inputValue.a=1.0;
    else if(inputValue.a>1.0){inputValue.rgb/=inputValue.a;inputValue.a=1.0;}
    inputValue.rgb=float3(Ymm4EncodingFinite(inputValue.r),Ymm4EncodingFinite(inputValue.g),Ymm4EncodingFinite(inputValue.b));
    {{(identityDomain is null ? "" : "if (" + identityDomain + ") {result=float4(0.0,0.0,0.0,inputValue.a);return recovered;}\n    ")}}precise float3 outputRgb={{operation}};
    outputRgb=float3(Ymm4EncodingFinite(outputRgb.r),Ymm4EncodingFinite(outputRgb.g),Ymm4EncodingFinite(outputRgb.b));
    {{(fullFloatOutput ? "" : "outputRgb=clamp(outputRgb,-65504.0,65504.0);")}}
    {{(fullFloatOutput ? "" : "if((Ymm4EncodingHalfBits(inputValue.a)&0x7fffu)==0u){result=0.0;return recovered;}")}}
    result={{(fullFloatOutput ? "float4(outputRgb,inputValue.a)" : "Ymm4EncodingQuantize(float4(outputRgb,inputValue.a))")}};
    return recovered;
}
""";
            }
            if (stageOnly)
            {
                return pixel;
            }

            return pixel + $$"""

    {{inputDeclaration}}
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
    {{(storagePolicy == ColorEncodingNumericStorage.Rgb32 ? "" : "RWTexture2D<uint> Ymm4EncodingValidation : register(u1);")}}
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    uint width,height;{{(validationOnly ? "Ymm4EncodingInput" : "Ymm4EncodingOutput")}}.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    precise float4 result;
    uint reason=Ymm4EncodingApply({{inputLoad}},result);
    uint previous;
    {{(storagePolicy == ColorEncodingNumericStorage.Rgb32 ? "" : "if(reason!=0u)InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],reason,previous);")}}
    {{(validationOnly ? "" : "Ymm4EncodingOutput[id.xy]=result;")}}
}
""";
        }
        private static bool Linear(YMM4ColorManagementPlugin.PluginApi.Color.ChannelCurvePlan curve, ColorEncodingDirection direction) => curve.Kind == YMM4ColorManagementPlugin.PluginApi.Color.ChannelCurveKind.Identity
            || curve.Kind == YMM4ColorManagementPlugin.PluginApi.Color.ChannelCurveKind.ScalarAst && (direction == ColorEncodingDirection.Decode ? curve.DecodeAst : curve.EncodeAst)?.Op == "x"
            || curve.Kind == YMM4ColorManagementPlugin.PluginApi.Color.ChannelCurveKind.Gamma && curve.Gamma == 1
            || curve.Kind == YMM4ColorManagementPlugin.PluginApi.Color.ChannelCurveKind.Parametric && curve.ParametricType == 0 && curve.Parameters[0] == 1;
    }
}
