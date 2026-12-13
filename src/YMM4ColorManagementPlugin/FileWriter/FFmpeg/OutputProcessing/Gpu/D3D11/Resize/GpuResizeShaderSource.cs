namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Resize
{
    internal static class GpuResizeShaderSource
    {
        internal const string Source = """
Texture2D<float4> Input : register(t0);
StructuredBuffer<float4> Coordinates : register(t1);
RWTexture2D<float4> Output : register(u0);
// D3D11 float narrowing and f32tof16 round toward zero. Match System.Half RNE.
float RoundHalfEven(float value)
{
    uint bits=asuint(value),exponent=(bits>>23)&255;
    if(bits<=0x33000000u)return 0.0; // <= half of the least subnormal; tie rounds to zero.
    uint shift=exponent<113u?126u-exponent:13u;
    uint significand=exponent<113u?(bits&0x7fffffu)|0x800000u:bits&0x7fffffu;
    uint result=significand>>shift;
    uint remainder=significand&((1u<<shift)-1u),midpoint=1u<<(shift-1u);
    if(remainder>midpoint||(remainder==midpoint&&(result&1u)!=0u))result++;
    if(exponent>=113u)result+=(exponent-112u)<<10;
    return f16tof32(result);
}
[numthreads(8,8,1)]
void Resize(uint3 id : SV_DispatchThreadID)
{
    uint width,height; Output.GetDimensions(width,height);
    if(id.x>=width||id.y>=height)return;
    float4 x=Coordinates[id.x],y=Coordinates[width+id.y];
    float3 a=Input.Load(int3((int)x.x,(int)y.x,0)).rgb;
    float3 b=Input.Load(int3((int)x.y,(int)y.x,0)).rgb;
    float3 d=Input.Load(int3((int)x.x,(int)y.y,0)).rgb;
    float3 e=Input.Load(int3((int)x.y,(int)y.y,0)).rgb;
    // Preserve the CPU operation order and the second FP16 rounding boundary.
    precise float3 rgb=(a+(b-a)*x.z)*(1-y.z)+(d+(e-d)*x.z)*y.z;
    Output[id.xy]=float4(RoundHalfEven(rgb.r),RoundHalfEven(rgb.g),RoundHalfEven(rgb.b),1.0);
}
""";
    }
}
