// Direct2D graph entry point (lib_5_0).
export float4 main_Function(float4 d2d_input0:INPUT0)
{
precise float4 result;
uint reason=Ymm4EncodingApply(d2d_input0,result);
return result;
}
