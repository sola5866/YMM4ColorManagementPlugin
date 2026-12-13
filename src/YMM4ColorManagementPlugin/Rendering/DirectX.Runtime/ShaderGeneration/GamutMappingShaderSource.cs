#if YMM4_WRITER_STANDALONE

namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.ColorTransform
#else
namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
#endif
{

    // 一画素内で完結する色域マッピング。出力先の選択やシェーダー資源の寿命は呼び出し側が管理する。
    internal static class GamutMappingShaderSource
    {
        // 制限を決める成分では、等価な境界までの距離の式を使う。
        // ガンマ 2.4 のような変化の大きい出力伝達関数の前で近い値どうしを引かず、
        // わずかに正となる距離を保持する。
        public static string PointOperation { get; } = """
        float3 MapOutputGamut(float3 x,float3 weights,float start,float peak,int mode)
        {
            if (mode==1) return peak>0 ? clamp(x,0,peak) : max(x,0);
            float y=dot(x,weights);
            if (y<0 || (peak>0 && y>peak)) return x;
            if (y==0 || (peak>0 && y==peak)) return y.xxx;
            float3 d=x-y;
            float3 distances=max(-d/y,0);
            if (peak>0) distances=max(distances,max(d/(peak-y),0));
            float r=max(distances.x,max(distances.y,distances.z));
            if (r<=start) return x;
            float tail=(1-start)*exp(-(r-start)/(1-start));
            float f=1-tail;
            float3 mapped=y+d*(f/r);



            if(d.r<0 && r==distances.r) mapped.r=y*tail;
            else if(peak>0 && d.r>0 && r==distances.r) mapped.r=peak-(peak-y)*tail;
            if(d.g<0 && r==distances.g) mapped.g=y*tail;
            else if(peak>0 && d.g>0 && r==distances.g) mapped.g=peak-(peak-y)*tail;
            if(d.b<0 && r==distances.b) mapped.b=y*tail;
            else if(peak>0 && d.b>0 && r==distances.b) mapped.b=peak-(peak-y)*tail;
            return mapped;
        }
        """;
        // Luma.xyz は正規化した輝度の重み。Mapping.xyz は方式、開始点、ピーク（0 は上限なし）。
        // 実行側で拒否できるよう、無効な入力は値を変えずに返す。
        // ピークがある経路ではアルファを外してマッピングし、その後に掛け直す。
        // 上限のない経路では斉次性を利用し、極小のアルファで割らずに計算する。
        // マッピングが恒等の場合は、変換前の正準 RGB をそのまま返す。
        public static string Source { get; } = PointOperation + """
        Texture2D InputTexture : register(t0);
        SamplerState InputSampler : register(s0);
        cbuffer Constants : register(b0)
        {
            float4 Out0, Out1, Out2, Back0, Back1, Back2;
            float4 Luma;
            float4 Mapping;
        };
        float3 MapGamut(float3 x) { return MapOutputGamut(x,Luma.xyz,Mapping.y,Mapping.z,(int)Mapping.x); }
        float4 main(float4 pos:SV_POSITION,float4 scene:SCENE_POSITION,float4 uv:TEXCOORD0):SV_Target
        {
            uint width,height; InputTexture.GetDimensions(width,height);
            float4 c=InputTexture.Load(int3(int2(floor(uv.xy*float2(width,height))),0));

            if (!all(isfinite(c)) || c.a<0 || c.a>1 || any(abs(c.rgb)>65504)) return c;
            if (c.a==0) return c;

            float3 x=float3(dot(Out0.xyz,c.rgb),dot(Out1.xyz,c.rgb),dot(Out2.xyz,c.rgb));
            float3 mapped;
            if (Mapping.z>0)
            {

                mapped=MapGamut(x/c.a)*c.a;
            }
            else mapped=MapGamut(x);

            if (all(mapped==x)) return c;
            return float4(dot(Back0.xyz,mapped),dot(Back1.xyz,mapped),dot(Back2.xyz,mapped),c.a);
        }
        """;
    }
}
