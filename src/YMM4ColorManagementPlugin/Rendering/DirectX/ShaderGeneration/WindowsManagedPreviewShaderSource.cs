using YMM4ColorManagementPlugin.PluginApi.Color;
using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;
using YMM4ColorManagementPlugin.ColorModel.Catalog;
using YMM4ColorManagementPlugin.ColorModel.Compilation;
using YMM4ColorManagementPlugin.ColorModel.Presets;
using YMM4ColorManagementPlugin.PluginApi;

namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    internal static class WindowsManagedPreviewShaderSource
    {
        public static readonly string Source = CreateSource();

        private static string CreateSource()
        {
            var catalog = SharedColorPresetCatalog.GetBuiltIn();
            var definition = catalog.GetDocument("bt709-d65-linear");
            // Canonical とこの線形符号化はどちらも 1 単位あたり 100 nit。
            // 表示白に合わせた scRGB スケーリングはプレビューへの受け渡し方針が担当する。
            var program = GpuEncodingProgram.GenerateRgbDecode(ColorEncodingCompiler.Compile(new ColorDefinitionView(catalog),
                definition.Reference(DefinitionScope.Catalog), new(sdrWhiteNits: 100), requireInverse: true));
            // すでに目標色体積に収まる色は、PQ と ICtCp の損失を伴う往復を省いて保持する。
            // 例外的な計算が成立しなかった場合だけ、通常の float を使うこの経路へ入る。
            // 有限値で成立した色体積の計算では、すでに定めた演算順を維持する。
            return program.HlslSource + $$"""
Texture2D InputTexture : register(t0);
SamplerState InputSampler : register(s0);
cbuffer Constants : register(b0)
{
    float ApplyTransform;
    float ProjectOutputGamut;
    float PreserveExtendedScRgb;
    float MaxSceneValue;
    float ScRgbScale;
    float ClearOutput;
    float ApplyToneMapping;
    float InputMaxSceneValue;
    float SourceBlackPq;
    float SourcePeakPq;
    float MinimumLuminance;
    float MaximumLuminance;
    float CompressionDelta;
    float TargetBlackNits;
    float TargetPeakNits;
    float DisplayM11;
    float DisplayM12;
    float DisplayM13;
    float DisplayM21;
    float DisplayM22;
    float DisplayM23;
    float DisplayM31;
    float DisplayM32;
    float DisplayM33;
    float SourcePeakNits;
    float ToneMappingAlgorithm;
    float DeliveredToneMapped;
    float Padding2;
    float ApplyDeliveryTransform;
};

static const float PqM1 = 2610.0 / 16384.0;
static const float PqM2 = 2523.0 / 32.0;
static const float PqC1 = 3424.0 / 4096.0;
static const float PqC2 = 2413.0 / 128.0;
static const float PqC3 = 2392.0 / 128.0;

float EncodePq(float luminanceNits)
{
    float y = pow(saturate(luminanceNits / 10000.0), PqM1);
    return pow((PqC1 + PqC2*y) / (1.0 + PqC3*y), PqM2);
}

float DecodePq(float encoded)
{
    float e = pow(saturate(encoded), 1.0 / PqM2);
    float numerator = max(e - PqC1, 0.0);
    return 10000.0 * pow(numerator / (PqC2 - PqC3*e), 1.0 / PqM1);
}

float MapBt2390Luminance(float luminanceNits)
{
    float e1 = (EncodePq(luminanceNits) - SourceBlackPq) / (SourcePeakPq - SourceBlackPq);
    float e2 = e1;
    if (CompressionDelta > 0.0)
    {
        float distance = 1.0 - e1;
        if (distance <= 0.0)
            e2 = MaximumLuminance;
        else if (distance < 1.5*CompressionDelta)
        {
            float normalizedDistance = distance/(1.5*CompressionDelta);
            e2 = MaximumLuminance - 0.5*CompressionDelta*normalizedDistance*normalizedDistance*normalizedDistance;
        }
    }
    float oneMinusE2 = 1.0 - e2;
    precise float correction = 0.0;
    if (MinimumLuminance != 0.0)
    {
        correction = MinimumLuminance*oneMinusE2;
        correction = correction*oneMinusE2;
        correction = correction*oneMinusE2;
        correction = correction*oneMinusE2;
    }
    float e3 = e2 + correction;
    float e4 = e3*(SourcePeakPq - SourceBlackPq) + SourceBlackPq;
    return clamp(DecodePq(e4), TargetBlackNits, TargetPeakNits);
}

float3 ToDisplayNormalized(float3 v)
{
    return float3(
        DisplayM11*v.r + DisplayM12*v.g + DisplayM13*v.b,
        DisplayM21*v.r + DisplayM22*v.g + DisplayM23*v.b,
        DisplayM31*v.r + DisplayM32*v.g + DisplayM33*v.b);
}

float3 ToLmsNits(float3 v)
{
    return 100.0*float3(
        (1688.0*v.r + 2146.0*v.g + 262.0*v.b)/4096.0,
        (683.0*v.r + 2951.0*v.g + 462.0*v.b)/4096.0,
        (99.0*v.r + 309.0*v.g + 3688.0*v.b)/4096.0);
}

bool Finite3(float3 v) { return !any(isnan(v)) && !any(isinf(v)); }

bool PqDomain(float3 v)
{
    float3 lms = ToLmsNits(v);
    return Finite3(lms) && all(lms >= 0.0) && all(lms <= 10000.0001);
}

float3 ToICtCp(float3 v)
{
    float3 lms = ToLmsNits(v);
    float3 p = float3(EncodePq(lms.x), EncodePq(lms.y), EncodePq(lms.z));
    return float3(
        0.5*p.x + 0.5*p.y,
        1.61376953125*p.x - 3.323486328125*p.y + 1.709716796875*p.z,
        4.378173828125*p.x - 4.24560546875*p.y - 0.132568359375*p.z);
}

float3 FromICtCp(float3 v)
{
    float lp = v.x + 0.008609037*v.y + 0.111029625*v.z;
    float mp = v.x - 0.008609037*v.y - 0.111029625*v.z;
    float sp = v.x + 0.560031335*v.y - 0.320627175*v.z;
    float3 lms = float3(DecodePq(lp), DecodePq(mp), DecodePq(sp));
    return float3(
        (3.43660669*lms.x - 2.50645212*lms.y + 0.06984543*lms.z)/100.0,
        (-0.79132956*lms.x + 1.98360045*lms.y - 0.19227090*lms.z)/100.0,
        (-0.02594990*lms.x - 0.09891371*lms.y + 1.12486361*lms.z)/100.0);
}

bool InTargetVolume(float3 v)
{
    float3 d = ToDisplayNormalized(v);
    return Finite3(d) && all(d >= -0.00003) && all(d <= 1.00003);
}

bool CandidateFromICtCp(float3 ictcp, float mappedY, out float3 candidate)
{
    candidate = FromICtCp(ictcp);
    if (!Finite3(candidate)) return false;
    float y = 100.0*dot(candidate, float3(0.2627, 0.6780, 0.0593));
    if (!(y > 0.00000001)) return false;
    candidate *= mappedY/y;
    return InTargetVolume(candidate);
}

bool ApplyLuminanceIctcpCompression(float3 input2020, out float3 output2020)
{
    output2020 = 0;
    if (!Finite3(input2020)) return false;
    float y = 100.0*dot(input2020, float3(0.2627, 0.6780, 0.0593));
    if (y < -0.00000001) return false;
    if (y <= 0.00000001) return true;

    float domainY = min(y, SourcePeakNits);
    float3 conditioned = input2020*(domainY/y);
    if (!PqDomain(conditioned))
    {
        float3 neutral = domainY/100.0;
        float low = 0.0;
        float high = 1.0;
        [unroll] for (int i = 0; i < 12; i++)
        {
            float middle = (low + high)*0.5;
            float3 candidate = lerp(neutral, conditioned, middle);
            if (PqDomain(candidate)) low = middle; else high = middle;
        }
        conditioned = lerp(neutral, conditioned, low);
        if (!PqDomain(conditioned)) return false;
    }

    float mappedY = MapBt2390Luminance(y);
    float3 mapped = conditioned*(mappedY/domainY);

    if (InTargetVolume(mapped))
    {
        float3 display = ToDisplayNormalized(mapped);
        float peak = max(display.r, max(display.g, display.b));
        output2020 = peak > 1.0 ? mapped/peak : mapped;
        return InTargetVolume(output2020);
    }
    float3 ictcp = ToICtCp(mapped);
    if (!Finite3(ictcp)) return false;
    float3 candidate;
    if (CandidateFromICtCp(ictcp, mappedY, candidate))
    {
        output2020 = candidate;
    }
    else
    {
        float low = 0.0;
        float high = 1.0;
        float3 best = 0;
        bool found = false;
        [unroll] for (int j = 0; j < 12; j++)
        {
            float middle = (low + high)*0.5;
            float3 reduced = float3(ictcp.x, ictcp.yz*middle);
            float3 current;
            if (CandidateFromICtCp(reduced, mappedY, current))
            {
                low = middle;
                best = current;
                found = true;
            }
            else high = middle;
        }
        if (!found)
        {
            if (!CandidateFromICtCp(float3(ictcp.x, 0, 0), mappedY, best)) return false;
        }
        output2020 = best;
    }

    float3 displayRgb = ToDisplayNormalized(output2020);
    float peak = max(displayRgb.r, max(displayRgb.g, displayRgb.b));
    if (peak > 1.0) output2020 /= peak;
    return InTargetVolume(output2020);
}

bool ApplyEquivalentWhiteRgbScale(float3 input2020, out float3 output2020)
{
    output2020 = 0;
    if (!Finite3(input2020)) return false;
    if (any(input2020 < -0.00003))
        return ApplyLuminanceIctcpCompression(input2020, output2020);

    float3 displayRgb = ToDisplayNormalized(input2020);
    if (!Finite3(displayRgb)) return false;

    float equivalentWhiteNits = TargetPeakNits * max(displayRgb.r, max(displayRgb.g, displayRgb.b));
    if (equivalentWhiteNits < -0.00000001) return false;
    if (equivalentWhiteNits <= 0.00000001) return true;

    float mappedPeakNits = MapBt2390Luminance(equivalentWhiteNits);
    float3 mapped = input2020 * (mappedPeakNits / equivalentWhiteNits);
    if (InTargetVolume(mapped))
    {
        output2020 = mapped;
        return true;
    }

    float mappedY = 100.0*dot(mapped, float3(0.2627, 0.6780, 0.0593));
    if (!(mappedY > 0.00000001)) return false;
    if (!PqDomain(mapped))
        return ApplyLuminanceIctcpCompression(input2020, output2020);
    float3 ictcp = ToICtCp(mapped);
    if (!Finite3(ictcp)) return false;
    float3 candidate;
    if (CandidateFromICtCp(ictcp, mappedY, candidate))
    {
        output2020 = candidate;
        return true;
    }

    float low = 0.0;
    float high = 1.0;
    float3 best = 0;
    bool found = false;
    [unroll] for (int j = 0; j < 12; j++)
    {
        float middle = (low + high)*0.5;
        float3 reduced = float3(ictcp.x, ictcp.yz*middle);
        float3 current;
        if (CandidateFromICtCp(reduced, mappedY, current))
        {
            low = middle;
            best = current;
            found = true;
        }
        else high = middle;
    }
    if (!found && !CandidateFromICtCp(float3(ictcp.x, 0, 0), mappedY, best)) return false;
    output2020 = best;
    return true;
}

bool ApplyBt2020RgbClip(float3 input2020, out float3 output2020)
{
    output2020 = 0;
    if (!Finite3(input2020) || !(TargetPeakNits > 0.0)) return false;
    output2020 = clamp(input2020, 0.0, TargetPeakNits / 100.0);
    return true;
}

bool ApplyHlgReferenceDisplayAdaptation(float3 input2020, out float3 output2020)
{
    output2020 = 0;
    if (!Finite3(input2020)
        || !(TargetPeakNits >= 400.0) || !(TargetPeakNits <= 2000.0))
        return false;
    if (any(input2020 < -0.00000001))
    {
        output2020 = input2020;
        return true;
    }

    float3 source = max(input2020, 0.0);
    float sourceLuminanceNits = 100.0*dot(source, float3(0.2627, 0.6780, 0.0593));
    if (!(sourceLuminanceNits >= 0.0) || isnan(sourceLuminanceNits) || isinf(sourceLuminanceNits))
        return false;
    if (sourceLuminanceNits <= 0.00000001)
        return true;

    float targetSystemGamma = 1.2 + 0.42*log10(TargetPeakNits/1000.0);
    if (!(targetSystemGamma > 0.0) || isnan(targetSystemGamma) || isinf(targetSystemGamma))
        return false;
    float domainLuminanceNits = min(sourceLuminanceNits, 1000.0);
    float targetLuminanceNits = TargetPeakNits*pow(domainLuminanceNits/1000.0, targetSystemGamma/1.2);
    targetLuminanceNits = min(targetLuminanceNits, TargetPeakNits*(1.0 - 0.0001));
    if (!(targetLuminanceNits >= 0.0) || isnan(targetLuminanceNits) || isinf(targetLuminanceNits))
        return false;

    output2020 = source*(targetLuminanceNits/sourceLuminanceNits);
    if (!Finite3(output2020)) return false;
    if (InTargetVolume(output2020)) return true;

    float3 mapped = output2020;
    float3 neutral = targetLuminanceNits/100.0;
    if (!InTargetVolume(neutral)) return false;
    float low = 0.0;
    float high = 1.0;
    [unroll] for (int i = 0; i < 12; i++)
    {
        float middle = (low + high)*0.5;
        float3 candidate = lerp(neutral, mapped, middle);
        if (InTargetVolume(candidate)) low = middle;
        else high = middle;
    }
    output2020 = lerp(neutral, mapped, low);
    return InTargetVolume(output2020);
}



float3 ApplyExceptionalTone(float3 v){
    if(ToneMappingAlgorithm>1.5 && ToneMappingAlgorithm<2.5)return clamp(v,0,TargetPeakNits/100.0);
    if(ToneMappingAlgorithm<0.5){float3 display=ToDisplayNormalized(v);float e=TargetPeakNits*max(display.r,max(display.g,display.b));return v*(MapBt2390Luminance(e)/e);}
    if(ToneMappingAlgorithm<1.5){float y=100*dot(v,float3(.2627,.6780,.0593));float d=min(y,SourcePeakNits);return (v*(d/y))*(MapBt2390Luminance(y)/d);}
    float3 source=max(v,0);float y=100*dot(source,float3(.2627,.6780,.0593));
    float gamma=1.2+.42*log10(TargetPeakNits/1000.0);
    float target=min(TargetPeakNits*pow(min(y,1000.0)/1000.0,gamma/1.2),TargetPeakNits*(1-.0001));
    return source*(target/y);
}
float3 Bt2020ToBt709(float3 v)
{
    return {{program.FunctionPrefix}}_encode(v);
}

float3 ApplyNormalDelivery(float3 scene2020)
{
    if (DeliveredToneMapped > 0.5)
        return Bt2020ToBt709(scene2020) * ScRgbScale;
    return Bt2020ToBt709(scene2020) * ScRgbScale;
}

float4 main(float4 pos : SV_POSITION, float4 posScene : SCENE_POSITION, float4 uv0 : TEXCOORD0) : SV_Target
{
    float4 c = InputTexture.Sample(InputSampler, uv0.xy);
    if (ClearOutput > 0.5) return 0;
    if (ApplyTransform < 0.5) return c;
    if (ApplyToneMapping < 0.5)
        return float4((ApplyDeliveryTransform < 0.5 ? c.rgb : Bt2020ToBt709(c.rgb)) * ScRgbScale,c.a);
    if(all(c==0.0))return c;
    float a = c.a;

    float3 straight2020 = c.rgb / c.a;
    float3 scene2020 = straight2020;
    float3 scRgb;
    if (ApplyToneMapping > 0.5)
    {
        bool mapped;
        if (ToneMappingAlgorithm < 0.5)
            mapped = ApplyEquivalentWhiteRgbScale(scene2020, scene2020);
        else if (ToneMappingAlgorithm < 1.5)
            mapped = ApplyLuminanceIctcpCompression(scene2020, scene2020);
        else if (ToneMappingAlgorithm < 2.5)
            mapped = ApplyBt2020RgbClip(scene2020, scene2020);
        else
            mapped = ApplyHlgReferenceDisplayAdaptation(scene2020, scene2020);
        if (!mapped) scene2020=ApplyExceptionalTone(straight2020);
        if (ApplyDeliveryTransform < 0.5) return float4(scene2020 * ScRgbScale * a, a);
        scRgb = Bt2020ToBt709(scene2020) * ScRgbScale;
    }
    else
    {
        if (ApplyDeliveryTransform < 0.5) return float4(scene2020 * ScRgbScale * a, a);
        scRgb = ApplyNormalDelivery(scene2020);
    }
    return float4(scRgb * a, a);
}
""";
        }
    }
}
