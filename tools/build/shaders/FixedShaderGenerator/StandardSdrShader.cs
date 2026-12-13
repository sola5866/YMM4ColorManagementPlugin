using YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration;

namespace YMM4ColorManagementPlugin.FixedShaderGenerator
{
    internal static class StandardSdrShader
    {
        internal static string BuildSource()
        {
            var matrix = "(Pad0 == 0 ? float3x3(1,0,0,0,1,0,0,0,1) : float3x3(0.627403895934699,0.329283038377883,0.043313065687418,0.069097289358232,0.919540395075459,0.011362315566309,0.016391438875150,0.088013307877226,0.895595253247624))";
            var source = """
float EncodeGamma(float x){return sign(x)*pow(abs(x),1.0/2.4);}
float EncodeSrgb(float x){return x<=0.0031308?12.92*x:1.055*pow(x,1.0/2.4)-0.055;}
float EncodePq(float x){float p=pow(max(x,0),2610.0/16384.0);return pow((3424.0/4096.0+(2413.0/128.0)*p)/(1+(2392.0/128.0)*p),2523.0/32.0);}
float EncodeHlg(float x){return x<=1.0/12.0?sqrt(max(0,3*x)):0.17883277*log(12*x-0.28466892)+0.55991073;}
""";
            // BGRA8 の乗算済み符号値を一度戻し、線形光で黒に合成する。透明画素では RGB を参照しない。
            var decode = """
if (p.a > 0)
{
    float3 v = p.rgb / p.a;
    p.rgb = sign(v) * pow(abs(v), 2.4) * p.a * (White / 100.0);
}
else
{
    p.rgb = 0;
}
""";
            string encode = """
float3 encoded;
if (Pad1 == 1)
{
    float3 scene=n/100.0;encoded=float3(EncodePq(scene.r),EncodePq(scene.g),EncodePq(scene.b));
}
else if (Pad1 == 2)
{
    float3 q=n/10.0;float y=dot(float3(0.2627002120112671,0.6779980715188708,0.0593017164698620),abs(q));float3 scene=y==0?0:q*pow(y,1.0/1.2-1.0);encoded=float3(EncodeHlg(scene.r),EncodeHlg(scene.g),EncodeHlg(scene.b));
}
else if (Pad1 == 3)
{
    float3 scene=n/(White/100.0);encoded=float3(EncodeSrgb(scene.r),EncodeSrgb(scene.g),EncodeSrgb(scene.b));
}
else
{
    float3 scene=n/(White/100.0);encoded=float3(EncodeGamma(scene.r),EncodeGamma(scene.g),EncodeGamma(scene.b));
}
""";
            return BoundedOutputShaderBody.Build(source, matrix, encode, decode, "encoded");
        }
    }
}
