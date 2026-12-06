namespace YMM4ColorManagementPlugin.Rendering.DirectX.ShaderGeneration
{
    // 一画素ごとの数値演算。ネイティブ SDK への登録は利用する機能側が管理する。
    internal static class MobiusToneMappingShaderSource
    {
        // b0 の前半はピーク、出力、膝位置、倍率、曲線係数、成分の混合率、方式、フラグの順。
        // 正の値は仮数と指数で表す。非正規化数のアルファも扱う。
        // 表現可能な最終結果を組み立てるまでは、指数を整数で保持する。
        // 仮数と指数の組に対する一様な選択と演算。
        // 行列積では大きい二項を先に足し、打ち消しが起きても小さい第三項を保持する。
        // 正の値の比較とトーンマッピング。RGB はアルファ乗算済みのまま保持する。
        // 画素処理は検証、復号、座標変換、マッピング、逆の座標変換の順に実行する。
        // この処理では補間しない。Sample を使うと、素材の非正規化成分が 0 になる場合がある。
        // 無効な入力はそのまま通す。共通の実行処理が公開前に素材を検証する。
        // フラグが立つのはビット単位で単位行列と一致する場合だけ。近似による行列の省略はしない。
        // 成分比を保つゲインと、成分別のマッピングを混合する。
        // Canonical RGB へ戻し、表現可能な float 値を組み立てる。
        public static string Source { get; } = """
            #ifndef PREPARED_UNIFORMS
            #define PREPARED_UNIFORMS 0
            #endif
            #ifndef ZERO_CHANNEL_MIX
            #define ZERO_CHANNEL_MIX 0
            #endif
            #ifndef MIXED_CHANNEL_MIX
            #define MIXED_CHANNEL_MIX 0
            #endif
            Texture2D InputTexture : register(t0);
            SamplerState InputSampler : register(s0);
            cbuffer Constants : register(b0)
            {
                float4 Out0, Out1, Out2, Back0, Back1, Back2;

                float P, O, K, S, B, D, Mode, Reserved;
                float4 MatrixParts0, MatrixParts1, MatrixParts2, MatrixParts3, MatrixParts4, MatrixParts5, MatrixParts6, MatrixParts7, MatrixParts8;
                float4 ToneParts0, ToneParts1, ToneParts2, ToneParts3;
            };


            float2 Parts(float v)
            {
                uint bits = asuint(v)&0x7fffffffu;
                if (bits==0) return float2(0, 0);
                uint e = bits>>23, f = bits&0x7fffffu;
                if (e!=0) return float2(asfloat(0x3f800000u|f), (int)e-127);
                int high = firstbithigh(f);
                return float2(asfloat(0x3f800000u|((f<<(23-high))&0x7fffffu)), high-149);
            }

            float Value(float mantissa, int exponent)
            {
                if (mantissa==0) return 0;
                float2 p = Parts(mantissa);
                exponent+=(int)p.y;
                uint bits = asuint(p.x);
                if (exponent>=-126) return asfloat((bits&0x7fffffu)|((uint)(exponent+127)<<23));
                int shift = -126-exponent;
                if (shift>24) return 0;
                uint sig = (bits&0x7fffffu)|0x800000u;
                uint midpoint = 1u<<(shift-1), tail = sig&((1u<<shift)-1u), rounded = sig>>shift;
                rounded+=(tail>midpoint || (tail==midpoint && (rounded&1u)!=0))?1u:0u;
                return asfloat(rounded);
            }

            float2 SignedParts(float v)
            {
                float2 p = Parts(v);
                if ((asuint(v)&0x80000000u)!=0) p.x = -p.x;
                return p;
            }


            float2 UniformParts(float value, float2 prepared)
            {
                #if PREPARED_UNIFORMS
                return prepared;
                #else
                [branch] if (((uint)Reserved&4u)!=0u) return prepared;
                return Parts(value);
                #endif
            }

            float2 Normal(float mantissa, float exponent)
            {
                #if PREPARED_UNIFORMS
                uint bits = asuint(mantissa), e = (bits>>23)&255u;
                if (e>0u && e<255u)
                {
                    float normalExponent = (int)e-127;
                    return float2(asfloat((bits&0x807fffffu)|0x3f800000u), normalExponent+exponent);
                }

                #endif
                if (mantissa==0) return float2(0, 0);
                float2 p = Parts(mantissa);
                return float2(mantissa<0?-p.x:p.x, p.y+exponent);
            }

            float2 Mul(float2 a, float2 b)
            {
                return Normal(a.x*b.x, a.y+b.y);
            }

            float2 Div(float2 a, float2 b)
            {
                return Normal(a.x/b.x, a.y-b.y);
            }

            float2 Add(float2 a, float2 b)
            {
                if (a.x==0) return b;
                if (b.x==0) return a;
                float e = max(a.y, b.y);
                return Normal(a.x*exp2(a.y-e)+b.x*exp2(b.y-e), e);
            }

            float2 Sub(float2 a, float2 b)
            {
                b.x = -b.x;
                return Add(a, b);
            }

            float Result(float2 p)
            {
                return p.x<0?-Value(-p.x, (int)p.y):Value(p.x, (int)p.y);
            }


            float2 SumLargestTermsFirst(float2 x, float2 y, float2 z)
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

                return Add(Add(x, y), z);
            }

            float2 Row(float3 coefficients, float2 r, float2 g, float2 b)
            {
                float2 x = Mul(SignedParts(coefficients.x), r);
                float2 y = Mul(SignedParts(coefficients.y), g);
                float2 z = Mul(SignedParts(coefficients.z), b);
                return SumLargestTermsFirst(x, y, z);
            }

            float2 PreparedRow(float2 cr, float2 cg, float2 cb, float2 r, float2 g, float2 b)
            {
                float2 x = Mul(cr, r);
                float2 y = Mul(cg, g);
                float2 z = Mul(cb, b);
                return SumLargestTermsFirst(x, y, z);
            }


            bool AtLeastParts(float2 x, float2 y)
            {
                if (y.x==0) return true;
                if (x.x==0) return false;
                return x.y>y.y || (x.y==y.y && x.x>=y.x);
            }

            float2 ToneCurve(float2 x)
            {
                float2 knee = UniformParts(K, ToneParts1.xy), output = UniformParts(O, ToneParts0.zw);
                if (!AtLeastParts(x, knee)) return x;
                if (AtLeastParts(x, UniformParts(P, ToneParts0.xy))) return output;
                float2 h = Sub(x, knee), c = Sub(output, knee), term;
                if (!AtLeastParts(h, c)) term = Div(h, Add(Parts(1), Mul(UniformParts(B, ToneParts2.xy), Div(h, c))));
                else term = Div(c, Add(Div(c, h), UniformParts(B, ToneParts2.xy)));
                return Add(knee, term);
            }

            float2 MapChannel(float2 v, float2 alpha)
            {
                float2 scaled = Mul(v, UniformParts(S, ToneParts1.zw));
                if (v.x<=0) return Mode==3 ? float2(0, 0) : scaled;
                float2 x = Div(scaled, alpha);
                if (Mode==1 || Mode==3) return AtLeastParts(x, UniformParts(O, ToneParts0.zw))?Mul(alpha, UniformParts(O, ToneParts0.zw)):scaled;
                if (AtLeastParts(x, UniformParts(P, ToneParts0.xy))) return Mul(alpha, UniformParts(O, ToneParts0.zw));
                if (!AtLeastParts(x, UniformParts(K, ToneParts1.xy))) return scaled;
                return Mul(alpha, ToneCurve(x));
            }

            float2 RatioGain(float2 m, float2 alpha)
            {
                if (m.x<=0) return UniformParts(S, ToneParts1.zw);
                float2 x = Div(Mul(m, UniformParts(S, ToneParts1.zw)), alpha), mapped;
                if (Mode==1)
                {
                    if (!AtLeastParts(x, UniformParts(O, ToneParts0.zw))) return UniformParts(S, ToneParts1.zw);
                    mapped = UniformParts(O, ToneParts0.zw);
                }
                else
                {
                    if (AtLeastParts(x, UniformParts(P, ToneParts0.xy))) mapped = UniformParts(O, ToneParts0.zw);
                    else if (!AtLeastParts(x, UniformParts(K, ToneParts1.xy))) return UniformParts(S, ToneParts1.zw);
                    else mapped = ToneCurve(x);
                }

                return Div(Mul(alpha, mapped), m);
            }

            float2 PositiveMax(float2 a, float2 b)
            {
                if (a.x<=0) return b.x>0?b:float2(0, 0);
                return b.x>0 && AtLeastParts(b, a)?b:a;
            }


            float4 main(float4 pos:SV_POSITION, float4 scene:SCENE_POSITION, float4 uv:TEXCOORD0):SV_Target
            {
                uint width, height;
                InputTexture.GetDimensions(width, height);

                float4 c = InputTexture.Load(int3(int2(floor(uv.xy*float2(width, height))), 0));

                uint alphaBits = asuint(c.a), alphaMagnitude = alphaBits&0x7fffffffu;
                if (!all(isfinite(c)) || any(abs(c.rgb)>65504) || ((alphaBits&0x80000000u)!=0 && alphaMagnitude!=0)
                    || c.a>1 || (alphaMagnitude==0 && any((asuint(c.rgb)&0x7fffffffu)!=0))) return c;
                if ((asuint(c.a)&0x7fffffffu)==0) return c;
                if (S==0) return float4(0, 0, 0, c.a);
                if (Mode==0 && S==1) return c;
                float2 r = SignedParts(c.r), g = SignedParts(c.g), b = SignedParts(c.b), alpha = Parts(c.a);
                if (Mode==0) return float4(Result(Mul(r, UniformParts(S, ToneParts1.zw))), Result(Mul(g, UniformParts(S, ToneParts1.zw))), Result(Mul(b, UniformParts(S, ToneParts1.zw))), c.a);
                float2 vr, vg, vb, mr, mg, mb;

                [branch] if (((uint)Reserved&1u)!=0u)
                {
                    vr = r;
                    vg = g;
                    vb = b;
                }
                else if (PREPARED_UNIFORMS || ((uint)Reserved&4u)!=0u)
                {
                    vr = PreparedRow(MatrixParts0.xy, MatrixParts0.zw, MatrixParts1.xy, r, g, b);
                    vg = PreparedRow(MatrixParts1.zw, MatrixParts2.xy, MatrixParts2.zw, r, g, b);
                    vb = PreparedRow(MatrixParts3.xy, MatrixParts3.zw, MatrixParts4.xy, r, g, b);
                }
                else
                {
                    vr = Row(Out0.xyz, r, g, b);
                    vg = Row(Out1.xyz, r, g, b);
                    vb = Row(Out2.xyz, r, g, b);
                }


                [branch] if (!ZERO_CHANNEL_MIX && !MIXED_CHANNEL_MIX && D==1)
                {
                    mr = MapChannel(vr, alpha);
                    mg = MapChannel(vg, alpha);
                    mb = MapChannel(vb, alpha);
                }
                else
                {
                    float2 gain = RatioGain(PositiveMax(vr, PositiveMax(vg, vb)), alpha);
                    mr = Mul(vr, gain);
                    mg = Mul(vg, gain);
                    mb = Mul(vb, gain);
                    [branch] if (!ZERO_CHANNEL_MIX && (MIXED_CHANNEL_MIX || D!=0))
                    {
                        mr = Add(Mul(mr, UniformParts(1-D, ToneParts3.xy)), Mul(MapChannel(vr, alpha), UniformParts(D, ToneParts2.zw)));
                        mg = Add(Mul(mg, UniformParts(1-D, ToneParts3.xy)), Mul(MapChannel(vg, alpha), UniformParts(D, ToneParts2.zw)));
                        mb = Add(Mul(mb, UniformParts(1-D, ToneParts3.xy)), Mul(MapChannel(vb, alpha), UniformParts(D, ToneParts2.zw)));
                    }
                }

                [branch] if (((uint)Reserved&2u)!=0u) return float4(Result(mr), Result(mg), Result(mb), c.a);
                if (PREPARED_UNIFORMS || ((uint)Reserved&4u)!=0u) return float4(
                    Result(PreparedRow(MatrixParts4.zw, MatrixParts5.xy, MatrixParts5.zw, mr, mg, mb)),
                    Result(PreparedRow(MatrixParts6.xy, MatrixParts6.zw, MatrixParts7.xy, mr, mg, mb)),
                    Result(PreparedRow(MatrixParts7.zw, MatrixParts8.xy, MatrixParts8.zw, mr, mg, mb)), c.a);
                return float4(Result(Row(Back0.xyz, mr, mg, mb)), Result(Row(Back1.xyz, mr, mg, mb)), Result(Row(Back2.xyz, mr, mg, mb)), c.a);
            }
            """;
    }
}
