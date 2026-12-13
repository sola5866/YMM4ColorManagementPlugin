// Graph b0: 16 mapping vectors, transfer selectors and curve lengths. t1/t3 hold decode/encode segments.
// GraphTransferSelectors supplies independent x/y operation IDs and identity flags in w.
#ifdef GRAPH_MAPPING
struct MappingRow
{
    float2 red, green, blue, padding;
};
#endif

cbuffer GraphConstants : register(b0)
{
    float4 GraphSource0, GraphSource1, GraphSource2, GraphSource3;
    float4 GraphTarget0, GraphTarget1, GraphTarget2, GraphTarget3;
    float4 GraphLutValues;
    float4 GraphBack0, GraphBack1, GraphBack2;
    float4 GraphTone0, GraphTone1, GraphGamut0, GraphGamut1;
    float4 GraphSelectors;
    float4 GraphCurveCounts;
#ifdef GRAPH_MAPPING
    MappingRow TargetParts[3], BackParts[3];
#endif
};

float2 Graph_Parts(float v)
{
    uint bits = asuint(v)&0x7fffffffu;
    if (bits==0) return float2(0, 0);
    uint e = bits>>23, f = bits&0x7fffffu;
    if (e!=0) return float2(asfloat(0x3f800000u|f), (int)e-127);
    int high = firstbithigh(f);
    return float2(asfloat(0x3f800000u|((f<<(23-high))&0x7fffffu)), high-149);
}

float Graph_Magnitude(float mantissa, int exponent)
{
    // Graph_Parts と Graph_Normal が返した非ゼロの仮数の絶対値は既に [1, 2) にある。
    if (mantissa==0) return 0;
    if(exponent>127)return asfloat(0x7f800000u);
    uint bits = asuint(mantissa);
    if (exponent>=-126) return asfloat((bits&0x7fffffu)|((uint)(exponent+127)<<23));
    int shift = -126-exponent;
    if (shift>24) return 0;
    uint sig = (bits&0x7fffffu)|0x800000u;
    uint midpoint = 1u<<(shift-1), tail = sig&((1u<<shift)-1u), rounded = sig>>shift;
    rounded+=(tail>midpoint || (tail==midpoint && (rounded&1u)!=0))?1u:0u;
    return asfloat(rounded);
}

float2 Graph_SignedParts(float v)
{
    float2 p = Graph_Parts(v);
    if ((asuint(v)&0x80000000u)!=0) p.x = -p.x;
    return p;
}

// Only normalized mantissas enter the arithmetic below. A nonzero product
// or quotient is in [0.5, 4) in magnitude. Cancellation in an aligned
// sum leaves at least one binary32 spacing at 0.5, well above subnormal.
// Raw channel and matrix values still go through Graph_Parts.
float2 Graph_Normal(float mantissa, float exponent)
{
    uint bits = asuint(mantissa);
    float normalized = asfloat((bits & 0x807fffffu) | 0x3f800000u);
    int shift = int((bits >> 23) & 255u) - 127;
    return mantissa == 0 ? float2(0, 0) : float2(normalized, exponent + shift);
}

float2 Graph_Mul(float2 a, float2 b)
{
    return Graph_Normal(a.x*b.x, a.y+b.y);
}

float2 Graph_Add(float2 a, float2 b)
{
    if (a.x==0) return b;
    if (b.x==0) return a;
    float e = max(a.y, b.y);
    return Graph_Normal(a.x*exp2(a.y-e)+b.x*exp2(b.y-e), e);
}

float Graph_Result(float2 p)
{
    float magnitude = Graph_Magnitude(p.x, (int)p.y);
    return p.x < 0 ? -magnitude : magnitude;
}

float2 Graph_SumLargestTermsFirst(float2 x, float2 y, float2 z)
{
    float2 swap;
    if (x.x==0 || (y.x!=0 && y.y>x.y))
    {
        swap = x;
        x = y;
        y = swap;
    }

    if (y.x==0 || (z.x!=0 && z.y>y.y))
    {
        swap = y;
        y = z;
        z = swap;
    }

    if (x.x==0 || (y.x!=0 && y.y>x.y))
    {
        swap = x;
        x = y;
        y = swap;
    }

    return Graph_Add(Graph_Add(x, y), z);
}

float2 Graph_Row(float3 coefficients, float2 r, float2 g, float2 b)
{
    float2 x = Graph_Mul(Graph_SignedParts(coefficients.x), r);
    float2 y = Graph_Mul(Graph_SignedParts(coefficients.y), g);
    float2 z = Graph_Mul(Graph_SignedParts(coefficients.z), b);
    return Graph_SumLargestTermsFirst(x, y, z);
}

float3 DecodeLinear_pma(float3 v){
if(!all(isfinite(v)))return mul(float3x3(GraphSource0.xyz,GraphSource1.xyz,GraphSource2.xyz),v)*GraphSource0.w;
float2 r=Graph_SignedParts(v.r),g=Graph_SignedParts(v.g),b=Graph_SignedParts(v.b);
float2 scale=Graph_Parts(GraphSource0.w);
float3 result = 0.0;
float3x3 m = float3x3(GraphSource0.xyz,GraphSource1.xyz,GraphSource2.xyz);
// FXC should share the instructions for exponent arithmetic across the three channels.
[loop] for (int row=0; row<3; row++)
{
    float2 c = Graph_Row(m[row],r,g,b);
    float value = Graph_Result(Graph_Mul(c,scale));
    if (row==0) result.r=value;
    else if (row==1) result.g=value;
    else result.b=value;
}
return result;
}

uint DecodeLinearApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=DecodeLinear_pma(inputValue.rgb); result=float4(outputRgb,inputValue.a);
    return 0u;
}

float3 DecodeLinearIdentity_pma(float3 v){
if (GraphSource0.w==1.0) return v;
if (!all(isfinite(v))) return v * GraphSource0.w;
float2 scale = Graph_Parts(GraphSource0.w);
return float3(
    Graph_Result(Graph_Mul(Graph_SignedParts(v.r), scale)),
    Graph_Result(Graph_Mul(Graph_SignedParts(v.g), scale)),
    Graph_Result(Graph_Mul(Graph_SignedParts(v.b), scale)));
}

uint DecodeLinearIdentityApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=DecodeLinearIdentity_pma(inputValue.rgb); result=float4(outputRgb,inputValue.a);
    return 0u;
}
#define DEFINE_DECODE_STAGE(ConvertChannel, ConvertRgb, ApplyStage) \
float3 ConvertRgb(float3 rgb) { \
precise float3 scene = float3(ConvertChannel(rgb.r),ConvertChannel(rgb.g),ConvertChannel(rgb.b)); \
precise float3 cm_linear = scene * GraphSource0.w; \
return mul(float3x3(GraphSource0.xyz,GraphSource1.xyz,GraphSource2.xyz),cm_linear); } \
uint ApplyStage(float4 inputValue,out float4 result) \
{ \
    if(all(inputValue==0.0)){result=inputValue;return 0u;} \
    precise float3 outputRgb=ConvertRgb(inputValue.rgb / inputValue.a) * inputValue.a; \
    result=float4(outputRgb,inputValue.a); \
    return 0u; \
}

DEFINE_DECODE_STAGE(cm_scalar_DecodeSrgb, DecodeSrgbRgb, DecodeSrgbApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodePq, DecodePqRgb, DecodePqApply)

float DecodeGamma(float x) {
precise float cm_v0 = sign(x);
precise float cm_v1 = abs(x);
precise float cm_v2 = pow(cm_v1, GraphSource3.w);
precise float cm_v3 = (cm_v0 * cm_v2);
return cm_v3;
}

DEFINE_DECODE_STAGE(DecodeGamma, DecodeGammaRgb, DecodeGammaApply)

float3 DecodeHlg_hlg_ootf(float3 scene, float peak, float gamma) {
precise float n = dot(GraphSource3.xyz,abs(scene));
[branch] if (n == 0.0) return 0.0; return (peak / 100.0) * scene * pow(n,gamma-1.0); }

float3 DecodeHlgRgb(float3 rgb) {
precise float3 scene = float3(cm_scalar_DecodeHlg(rgb.r),cm_scalar_DecodeHlg(rgb.g),cm_scalar_DecodeHlg(rgb.b));
precise float3 cm_linear = DecodeHlg_hlg_ootf(scene,GraphSource1.w,GraphSource2.w);
return mul(float3x3(GraphSource0.xyz,GraphSource1.xyz,GraphSource2.xyz),cm_linear); }

uint DecodeHlgApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=DecodeHlgRgb(inputValue.rgb / inputValue.a) * inputValue.a; result=float4(outputRgb,inputValue.a);
    return 0u;
}
Texture2D<float4> DecodeCurve : register(t1);
SamplerState DecodeCurveSampler : register(s1);

float3 LoadDecodeCurveSegment(uint index, uint count)
{
#ifdef WORKING_COMPUTE
    return DecodeCurve.Load(int3(index, 0, 0)).xyz;
#else
    float u = (float(index) + 0.5) / float(count);
    return DecodeCurve.SampleLevel(DecodeCurveSampler, float2(u, 0.5), 0).xyz;
#endif
}

float EvaluateDecodeCurve(float value)
{
    uint count = (uint)GraphCurveCounts.x;
    uint lower = 0, upper = count;
    [loop] while (upper - lower > 1u)
    {
        uint middle = lower + (upper - lower) / 2u;
        float knot = LoadDecodeCurveSegment(middle, count).x;
        if (value < knot) upper = middle;
        else lower = middle;
    }

    float3 segment = LoadDecodeCurveSegment(lower, count);
    precise float delta = value - segment.x;
    precise float scaled = delta * segment.z;
    precise float result = segment.y + scaled;
    return result;
}
float DecodeSampled(float x) {
return EvaluateDecodeCurve(x);
}

DEFINE_DECODE_STAGE(DecodeSampled, DecodeSampledRgb, DecodeSampledApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeBt709, DecodeBt709Rgb, DecodeBt709Apply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeBt709Scene, DecodeBt709SceneRgb, DecodeBt709SceneApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeHlgScene, DecodeHlgSceneRgb, DecodeHlgSceneApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeSonySLog3, DecodeSonySLog3Rgb, DecodeSonySLog3Apply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeFujifilmFLog2, DecodeFujifilmFLog2Rgb, DecodeFujifilmFLog2Apply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeAppleLog, DecodeAppleLogRgb, DecodeAppleLogApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeNikonNLog, DecodeNikonNLogRgb, DecodeNikonNLogApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodePanasonicVLog, DecodePanasonicVLogRgb, DecodePanasonicVLogApply)

DEFINE_DECODE_STAGE(cm_scalar_DecodeCanonLog3, DecodeCanonLog3Rgb, DecodeCanonLog3Apply)

uint DecodeApply(float4 value,out float4 result) {
switch ((uint)GraphSelectors.x) {
// DecodeTransferCases
default: result=0.0; return 16u; }}

float2 Graph_Div(float2 a, float2 b)
{
    return Graph_Normal(a.x/b.x, a.y-b.y);
}

float3 EncodeLinear_pma(float3 v){
if(!all(isfinite(v)))return mul(float3x3(GraphTarget0.xyz,GraphTarget1.xyz,GraphTarget2.xyz),v)/GraphTarget0.w;
float2 r=Graph_SignedParts(v.r),g=Graph_SignedParts(v.g),b=Graph_SignedParts(v.b);
float2 scale=Graph_Parts(GraphTarget0.w);
float3 result = 0.0;
float3x3 m = float3x3(GraphTarget0.xyz,GraphTarget1.xyz,GraphTarget2.xyz);
// FXC should share the instructions for exponent arithmetic across the three channels.
[loop] for (int row=0; row<3; row++)
{
    float2 c = Graph_Row(m[row],r,g,b);
    float value = Graph_Result(Graph_Div(c,scale));
    if (row==0) result.r=value;
    else if (row==1) result.g=value;
    else result.b=value;
}
return result;
}

uint EncodeLinearApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=EncodeLinear_pma(inputValue.rgb); result=float4(outputRgb,inputValue.a);
    return 0u;
}

float3 EncodeLinearIdentity_pma(float3 v){
if (GraphTarget0.w==1.0) return v;
if (!all(isfinite(v))) return v / GraphTarget0.w;
float2 scale = Graph_Parts(GraphTarget0.w);
return float3(
    Graph_Result(Graph_Div(Graph_SignedParts(v.r), scale)),
    Graph_Result(Graph_Div(Graph_SignedParts(v.g), scale)),
    Graph_Result(Graph_Div(Graph_SignedParts(v.b), scale)));
}

uint EncodeLinearIdentityApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=EncodeLinearIdentity_pma(inputValue.rgb); result=float4(outputRgb,inputValue.a);
    return 0u;
}

#define DEFINE_ENCODE_STAGE(ConvertChannel, ConvertRgb, ApplyStage) \
float3 ConvertRgb(float3 canonical) { \
precise float3 cm_linear = mul(float3x3(GraphTarget0.xyz,GraphTarget1.xyz,GraphTarget2.xyz),canonical); precise float3 scene; \
scene = cm_linear / GraphTarget0.w; \
precise float3 encoded = float3(ConvertChannel(scene.r),ConvertChannel(scene.g),ConvertChannel(scene.b)); \
return encoded; } \
uint ApplyStage(float4 inputValue,out float4 result) \
{ \
    if(all(inputValue==0.0)){result=inputValue;return 0u;} \
    precise float3 outputRgb=ConvertRgb(inputValue.rgb / inputValue.a) * inputValue.a; \
    result=float4(outputRgb,inputValue.a); \
    return 0u; \
}

DEFINE_ENCODE_STAGE(cm_scalar_EncodeSrgb, EncodeSrgbRgb, EncodeSrgbApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodePq, EncodePqRgb, EncodePqApply)

float EncodeGamma(float x) {
precise float cm_v0 = sign(x);
precise float cm_v1 = abs(x);
precise float cm_v2 = pow(cm_v1, GraphTarget3.w);
precise float cm_v3 = (cm_v0 * cm_v2);
return cm_v3;
}

DEFINE_ENCODE_STAGE(EncodeGamma, EncodeGammaRgb, EncodeGammaApply)

float3 EncodeHlg_hlg_inverse_ootf(float3 rgbLinear, float peak, float gamma) {
precise float3 q = rgbLinear / (peak / 100.0); precise float n = dot(GraphTarget3.xyz,abs(q));
[branch] if (n == 0.0) return 0.0; return q * pow(n,1.0/gamma-1.0); }

float3 EncodeHlgRgb(float3 canonical) {
precise float3 cm_linear = mul(float3x3(GraphTarget0.xyz,GraphTarget1.xyz,GraphTarget2.xyz),canonical); precise float3 scene;
scene = EncodeHlg_hlg_inverse_ootf(cm_linear,GraphTarget1.w,GraphTarget2.w);
precise float3 encoded = float3(cm_scalar_EncodeHlg(scene.r),cm_scalar_EncodeHlg(scene.g),cm_scalar_EncodeHlg(scene.b));
return encoded; }

uint EncodeHlgApply(float4 inputValue,out float4 result)
{

    if(all(inputValue==0.0)){result=inputValue;return 0u;} precise float3 outputRgb=EncodeHlgRgb(inputValue.rgb / inputValue.a) * inputValue.a; result=float4(outputRgb,inputValue.a);
    return 0u;
}
Texture2D<float4> EncodeCurve : register(t3);
SamplerState EncodeCurveSampler : register(s3);

float3 LoadEncodeCurveSegment(uint index, uint count)
{
#ifdef WORKING_COMPUTE
    return EncodeCurve.Load(int3(index, 0, 0)).xyz;
#else
    float u = (float(index) + 0.5) / float(count);
    return EncodeCurve.SampleLevel(EncodeCurveSampler, float2(u, 0.5), 0).xyz;
#endif
}

float EvaluateEncodeCurve(float value)
{
    uint count = (uint)GraphCurveCounts.y;
    uint lower = 0, upper = count;
    [loop] while (upper - lower > 1u)
    {
        uint middle = lower + (upper - lower) / 2u;
        float knot = LoadEncodeCurveSegment(middle, count).x;
        if (value < knot) upper = middle;
        else lower = middle;
    }

    float3 segment = LoadEncodeCurveSegment(lower, count);
    precise float delta = value - segment.x;
    precise float scaled = delta * segment.z;
    precise float result = segment.y + scaled;
    return result;
}

float EncodeSampled(float x) {
return EvaluateEncodeCurve(x);
}

DEFINE_ENCODE_STAGE(EncodeSampled, EncodeSampledRgb, EncodeSampledApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeBt709, EncodeBt709Rgb, EncodeBt709Apply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeBt709Scene, EncodeBt709SceneRgb, EncodeBt709SceneApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeHlgScene, EncodeHlgSceneRgb, EncodeHlgSceneApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeSonySLog3, EncodeSonySLog3Rgb, EncodeSonySLog3Apply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeFujifilmFLog2, EncodeFujifilmFLog2Rgb, EncodeFujifilmFLog2Apply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeAppleLog, EncodeAppleLogRgb, EncodeAppleLogApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeNikonNLog, EncodeNikonNLogRgb, EncodeNikonNLogApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodePanasonicVLog, EncodePanasonicVLogRgb, EncodePanasonicVLogApply)

DEFINE_ENCODE_STAGE(cm_scalar_EncodeCanonLog3, EncodeCanonLog3Rgb, EncodeCanonLog3Apply)

uint EncodeApply(float4 value,out float4 result) {
switch ((uint)GraphSelectors.y) {
// EncodeTransferCases
default: result=0.0; return 16u; }}
