// Direct2D graph entry point (ps_5_0).
Texture2D<float4> InputTexture : register(t0);
float4 main(float4 pos:SV_POSITION,float4 scene:SCENE_POSITION,float4 uv:TEXCOORD0):SV_Target
{
uint width,height;InputTexture.GetDimensions(width,height);
precise float4 result;
uint reason=Ymm4EncodingApply(InputTexture.Load(int3(int2(floor(uv.xy*float2(width,height))),0)),result);
return result;
}
