using YMM4ColorManagementPlugin.PluginApi.Frames;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 共通の入出力境界で使う変換。各段階で拒否条件と Half の丸め順を維持する。
    // 中間値はテクスチャに書かず、レジスター内に保持する。
    internal static class ColorEncodingConversionProgram
    {
        internal static string Build(GpuEncodingProgram after, GpuEncodingProgram before, ColorEncodingDirection direction, bool identity, NumericPixelPolicy numericPolicy = NumericPixelPolicy.Strict,
            ColorEncodingNumericStorage storagePolicy = ColorEncodingNumericStorage.Legacy16)
        {
            if (direction != ColorEncodingDirection.Encode || identity)
            {
                throw new NotSupportedException("conversion-direction");
            }

            var publicPixels = after.PublicPixels;
            var (initial, decode, encode) = Stages(after, before, numericPolicy,
                publicPixels is null ? storagePolicy : ColorEncodingNumericStorage.Rgb32);
            var mapping = after.LinearMappingSource;
            var body = """

Texture2D<float4> Ymm4EncodingInput : register(t0);
RWTexture2D<float4> Ymm4EncodingOutput : register(u0);
RWTexture2D<uint> Ymm4EncodingValidation : register(u1);
[numthreads(8,8,1)]
void Ymm4EncodingMain(uint3 id : SV_DispatchThreadID)
{
    uint width,height;Ymm4EncodingOutput.GetDimensions(width,height);
    if(id.x>=width || id.y>=height)return;
    precise float4 intermediate;
    float4 source=Ymm4EncodingInput.Load(int3(id.xy,0));
    YMM4_PREPARE_SOURCE
    uint decodeFlags=Ymm4BeforeApply(source,intermediate);
    precise float4 encoded=0.0;
    uint encodeFlags=0u;
    if(decodeFlags==0u || (decodeFlags&128u)!=0u){YMM4_RGB_MAPPING;encodeFlags=Ymm4EncodingApply(intermediate,encoded);}
    uint previous;
    if((decodeFlags|encodeFlags)!=0u)InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],decodeFlags|(encodeFlags<<8u),previous);
    YMM4_FORMAT_RESULT
    Ymm4EncodingOutput[id.xy]=encoded;
}
""";
            body = publicPixels is { } pixels ? ApplyPublicPixelContract(body, pixels, storagePolicy) :
                body.Replace("YMM4_PREPARE_SOURCE", "", StringComparison.Ordinal)
                    .Replace("YMM4_FORMAT_RESULT", "", StringComparison.Ordinal);
            if (storagePolicy == ColorEncodingNumericStorage.Rgb32)
            {
                body = body.Replace("RWTexture2D<uint> Ymm4EncodingValidation : register(u1);", "", StringComparison.Ordinal)
                    .Replace("if((decodeFlags|encodeFlags)!=0u)InterlockedOr(Ymm4EncodingValidation[uint2(0,0)],decodeFlags|(encodeFlags<<8u),previous);", "", StringComparison.Ordinal);
            }

            if (mapping is null)
            {
                return initial + decode + encode + body.Replace(
                "{YMM4_RGB_MAPPING;encodeFlags=Ymm4EncodingApply(intermediate,encoded);}", "encodeFlags=Ymm4EncodingApply(intermediate,encoded);", StringComparison.Ordinal);
            }

            return initial + decode + encode + "\n" + mapping + "\n" + body.Replace("YMM4_RGB_MAPPING;", "intermediate=Ymm4RgbMap(intermediate);", StringComparison.Ordinal);
        }

        private static string ApplyPublicPixelContract(string body, (AlphaMode Input, AlphaMode Output, PixelFormat OutputFormat) alpha,
            ColorEncodingNumericStorage storage)
        {
            const string finite = """
float Ymm4PublicFinite(float x)
{
    return isnan(x) ? 0.0 : clamp(x, -3.402823466e+38, 3.402823466e+38);
}
float3 Ymm4PublicFiniteRgb(float3 rgb)
{
    return float3(Ymm4PublicFinite(rgb.r),Ymm4PublicFinite(rgb.g),Ymm4PublicFinite(rgb.b));
}
""";
            var prepare = alpha.Input == AlphaMode.Opaque ? "float coverage=1.0;" :
                "float coverage=isnan(source.a)?0.0:saturate(source.a);";
            prepare += "source.rgb=Ymm4PublicFiniteRgb(source.rgb);";
            if (alpha.Input == AlphaMode.Premultiplied && alpha.Output == AlphaMode.Premultiplied)
            {
                prepare += "source=coverage>0.0 ? float4(source.rgb,coverage) : 0.0;";
            }
            else
            {
                if (alpha.Input == AlphaMode.Premultiplied)
                {
                    prepare += "source.rgb=coverage>0.0 ? Ymm4PublicFiniteRgb(source.rgb/coverage) : 0.0;";
                }
                prepare += "source.a=1.0;";
            }

            var format = alpha.Output switch
            {
                AlphaMode.Opaque => "encoded.a=1.0;",
                AlphaMode.Straight => "encoded.a=coverage;",
                _ when alpha.Input == AlphaMode.Straight =>
                    "encoded=coverage>0.0 ? float4(encoded.rgb*coverage,coverage) : 0.0;",
                _ => "",
            };
            format += "encoded.rgb=Ymm4PublicFiniteRgb(encoded.rgb);";
            if (storage == ColorEncodingNumericStorage.Rgb32To16)
            {
                format += "encoded=Ymm4EncodingQuantize(clamp(encoded,-65504.0,65504.0));";
                if (alpha.Output == AlphaMode.Premultiplied)
                {
                    format += "if(encoded.a==0.0)encoded.rgb=0.0;";
                }
            }
            if (alpha.OutputFormat == PixelFormat.Bgra8Unorm)
            {
                format += "encoded=floor(saturate(encoded)*255.0+0.5)/255.0;";
            }

            return finite + "\n" + body.Replace("YMM4_PREPARE_SOURCE", prepare, StringComparison.Ordinal)
                .Replace("YMM4_FORMAT_RESULT", format, StringComparison.Ordinal);
        }
        private static (string Initial, string Decode, string Encode) Stages(GpuEncodingProgram after, GpuEncodingProgram before,
            NumericPixelPolicy numericPolicy, ColorEncodingNumericStorage storagePolicy, bool graph = false)
        {
            var intermediateStorage = storagePolicy == ColorEncodingNumericStorage.Legacy16 ? storagePolicy : ColorEncodingNumericStorage.Rgb32;
            var decode = before.QualifySource(ColorEncodingGpuProgramBuilder.BuildShader(before, ColorEncodingDirection.Decode, false, stageOnly: true,
                numericPolicy: numericPolicy, storagePolicy: intermediateStorage, graphRows: graph ? "GraphSource" : null), "before")
                .Replace("Ymm4Encoding", "Ymm4Before", StringComparison.Ordinal);
            var encode = ColorEncodingGpuProgramBuilder.BuildShader(after, ColorEncodingDirection.Encode, false, stageOnly: true,
                numericPolicy: numericPolicy, storagePolicy: storagePolicy, graphRows: graph ? "GraphTarget" : null);
            var initial = "";
            return (initial, decode, encode);
        }
        internal static bool CanDraw(GpuEncodingProgram program) => program is { ConversionDecoder: { TableLayout: null, InitialDecoder: null, ReinterpretEncoder: null }, TableLayout: null, InitialDecoder: null, ReinterpretEncoder: null, LinearMappingSource: null, PublicPixels: null };

        internal static string BuildGraphDrawingStage(GpuEncodingProgram program, string? mapping)
        {
            if (program is not { ConversionDecoder: { TableLayout: null } before, TableLayout: null, PublicPixels: { } pixels })
            {
                throw new NotSupportedException("graph-rgb-conversion-scope");
            }

            var (_, decode, encode) = Stages(program, before, NumericPixelPolicy.StandardCompatible, ColorEncodingNumericStorage.Rgb32, graph: true);
            var body = ApplyPublicPixelContract("""
uint Ymm4EncodingApply(float4 source, out float4 result)
{
    YMM4_PREPARE_SOURCE
    precise float4 intermediate, encoded=0.0;
    uint decodeFlags=Ymm4BeforeApply(source,intermediate), encodeFlags=0u;
    if(decodeFlags==0u || (decodeFlags&128u)!=0u)
    {
        YMM4_RGB_MAPPING
        encodeFlags=Ymm4AfterApply(intermediate,encoded);
    }
    YMM4_FORMAT_RESULT
    result=encoded;
    return decodeFlags|(encodeFlags<<8u);
}
""", pixels, ColorEncodingNumericStorage.Rgb32)
                .Replace("YMM4_RGB_MAPPING", mapping is null ? "" : "intermediate=Ymm4RgbMap(intermediate);", StringComparison.Ordinal);
            const string uniforms = """
cbuffer GraphConstants : register(b0)
{
    float4 GraphSource0, GraphSource1, GraphSource2, GraphSource3;
    float4 GraphTarget0, GraphTarget1, GraphTarget2, GraphTarget3;
    float4 GraphLutValues;
    float4 GraphBack0, GraphBack1, GraphBack2;
    float4 GraphTone0, GraphTone1, GraphGamut0, GraphGamut1;
};

""";
            return uniforms + "\n" + decode + encode.Replace("Ymm4EncodingApply(", "Ymm4AfterApply(", StringComparison.Ordinal) + "\n"
                + mapping + "\n" + body;
        }

        internal static string BuildDrawingStage(GpuEncodingProgram after)
        {
            if (!CanDraw(after))
            {
                throw new NotSupportedException("rgb-drawing-conversion-scope");
            }

            var (initial, decode, encode) = Stages(after, after.ConversionDecoder!, NumericPixelPolicy.StandardCompatible, ColorEncodingNumericStorage.Rgb32);
            const string source = "sourceRgb=pixel; uint sourceFlags=0u;";
            return initial + decode + encode.Replace("Ymm4EncodingApply(", "Ymm4AfterApply(", StringComparison.Ordinal) + "\n" + """
uint Ymm4EncodingApply(float4 pixel,out float4 result)
{
    precise float4 sourceRgb,intermediate=0.0;
    YMM4_SOURCE_RECOVERY
    uint decodeFlags=0u,encodeFlags=0u;
    precise float4 encoded=0.0;
    if(sourceFlags==0u || (sourceFlags&128u)!=0u)decodeFlags=Ymm4BeforeApply(sourceRgb,intermediate);
    if((sourceFlags==0u || (sourceFlags&128u)!=0u) && (decodeFlags==0u || (decodeFlags&128u)!=0u))encodeFlags=Ymm4AfterApply(intermediate,encoded);
    result=encoded;
    return YMM4_RESULT_FLAGS;
}
""".Replace("YMM4_SOURCE_RECOVERY", source, StringComparison.Ordinal).Replace("YMM4_RESULT_FLAGS", "decodeFlags|(encodeFlags<<8u)", StringComparison.Ordinal);
        }
    }
}
