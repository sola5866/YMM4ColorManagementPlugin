// Map linear RGB before encoding. The optional compatibility tone LUT uses t2/s2.
#define Out0 GraphTarget0
#define Back0 GraphBack0
#define Out1 GraphTarget1
#define Back1 GraphBack1
#define Out2 GraphTarget2
#define Back2 GraphBack2
#define P GraphTone0.x
#define O GraphTone0.y
#define K GraphTone0.z
#define S GraphTone0.w
#define B GraphTone1.x
#define D ((GraphTone1.z==3.0)?1.0:GraphTone1.y)
#define Mode (GraphTone1.z)
#define MatrixFlags ((uint)GraphTone1.w)
float2 Sub(float2 a, float2 b)
{
    b.x = -b.x;
    return Graph_Add(a, b);
}

bool AtLeastParts(float2 x, float2 y)
{
    if (y.x==0) return true;
    if (x.x==0) return false;
    return x.y>y.y || (x.y==y.y && x.x>=y.x);
}

float2 ToneCurve(float2 x)
{
    float2 knee = Graph_Parts(K), output = Graph_Parts(O);
    if (!AtLeastParts(x, knee)) return x;
    if (AtLeastParts(x, Graph_Parts(P))) return output;
    float2 h = Sub(x, knee), c = Sub(output, knee), term;
    if (!AtLeastParts(h, c)) term = Graph_Div(h, Graph_Add(Graph_Parts(1), Graph_Mul(Graph_Parts(B), Graph_Div(h, c))));
    else term = Graph_Div(c, Graph_Add(Graph_Div(c, h), Graph_Parts(B)));
    return Graph_Add(knee, term);
}

float2 MapChannel(float2 v, float2 alpha)
{
    float2 scaled = Graph_Mul(v, Graph_Parts(S));
    if (v.x<=0) return Mode==3 ? float2(0, 0) : scaled;
    float2 x = Graph_Div(scaled, alpha);
    if (Mode==1 || Mode==3) return AtLeastParts(x, Graph_Parts(O))?Graph_Mul(alpha, Graph_Parts(O)):scaled;
    if (AtLeastParts(x, Graph_Parts(P))) return Graph_Mul(alpha, Graph_Parts(O));
    if (!AtLeastParts(x, Graph_Parts(K))) return scaled;
    return Graph_Mul(alpha, ToneCurve(x));
}

float2 RatioGain(float2 m, float2 alpha)
{
    if (m.x<=0) return Graph_Parts(S);
    float2 x = Graph_Div(Graph_Mul(m, Graph_Parts(S)), alpha), mapped;
    if (Mode==1)
    {
        if (!AtLeastParts(x, Graph_Parts(O))) return Graph_Parts(S);
        mapped = Graph_Parts(O);
    }
    else
    {
        if (AtLeastParts(x, Graph_Parts(P))) mapped = Graph_Parts(O);
        else if (!AtLeastParts(x, Graph_Parts(K))) return Graph_Parts(S);
        else mapped = ToneCurve(x);
    }

    return Graph_Div(Graph_Mul(alpha, mapped), m);
}

float2 PositiveMax(float2 a, float2 b)
{
    if (a.x<=0) return b.x>0?b:float2(0, 0);
    return b.x>0 && AtLeastParts(b, a)?b:a;
}

float Ymm4RgbToneChannel(float x){
    if(Mode==0)return x;
    if(Mode==1||Mode==3)return Mode==3?clamp(x,0,O):min(x,O);
    if(x>=P)return O;if(x<=K)return x;
    float h=x-K,c=O-K;return K+(h<c?h/(1+B*(h/c)):c/(c/h+B));
}
float4 Ymm4RgbToneExceptional(float4 c){
    if(Mode==0)return float4(c.rgb*S,c.a);
    float3 v=float3(dot(Out0.xyz,c.rgb/c.a),dot(Out1.xyz,c.rgb/c.a),dot(Out2.xyz,c.rgb/c.a))*S;
    float3 channels=float3(Ymm4RgbToneChannel(v.r),Ymm4RgbToneChannel(v.g),Ymm4RgbToneChannel(v.b));
    float m=max(v.r,max(v.g,v.b));float3 ratio=m>0?v*(Ymm4RgbToneChannel(m)/m):v;
    float3 mapped=lerp(ratio,channels,D)*c.a;
    return float4(dot(Back0.xyz,mapped),dot(Back1.xyz,mapped),dot(Back2.xyz,mapped),c.a);
}
float2 MappingProduct(MappingRow row, float2 r, float2 g, float2 b)
{
    return Graph_SumLargestTermsFirst(Graph_Mul(row.red, r), Graph_Mul(row.green, g), Graph_Mul(row.blue, b));
}

// Evaluate one matrix row at a time so FXC emits the extended-range
// arithmetic once. Keep the order of products and sums within each row.
void ToOutput(float2 r, float2 g, float2 b, out float2 x, out float2 y, out float2 z)
{
    [branch] if ((MatrixFlags & 1u) != 0u)
    {
        x = r;
        y = g;
        z = b;
        return;
    }

    x = y = z = 0;
    [loop] for (int row = 0; row < 3; ++row)
    {
        float2 value = MappingProduct(TargetParts[row], r, g, b);
        if (row == 0) x = value;
        else if (row == 1) y = value;
        else z = value;
    }
}

float4 ToCanonical(float2 r, float2 g, float2 b, float alpha)
{
    [branch] if ((MatrixFlags & 2u) != 0u)
        return float4(Graph_Result(r), Graph_Result(g), Graph_Result(b), alpha);

    float3 rgb = 0;
    [loop] for (int row = 0; row < 3; ++row)
    {
        float value = Graph_Result(MappingProduct(BackParts[row], r, g, b));
        if (row == 0) rgb.r = value;
        else if (row == 1) rgb.g = value;
        else rgb.b = value;
    }
    return float4(rgb, alpha);
}

float4 Ymm4RgbTone(float4 c){uint alphaBits = asuint(c.a), alphaMagnitude = alphaBits&0x7fffffffu;
    if (!all(isfinite(c)) || ((alphaBits&0x80000000u)!=0 && alphaMagnitude!=0)
        || c.a>1 || (alphaMagnitude==0 && any((asuint(c.rgb)&0x7fffffffu)!=0))) return Ymm4RgbToneExceptional(c);
    if ((asuint(c.a)&0x7fffffffu)==0) return c;
    if (S==0) return float4(0, 0, 0, c.a);
    if (Mode==0 && S==1) return c;
    float2 r = Graph_SignedParts(c.r), g = Graph_SignedParts(c.g), b = Graph_SignedParts(c.b), alpha = Graph_Parts(c.a);
    if (Mode==0) return float4(Graph_Result(Graph_Mul(r, Graph_Parts(S))), Graph_Result(Graph_Mul(g, Graph_Parts(S))), Graph_Result(Graph_Mul(b, Graph_Parts(S))), c.a);
    float2 vr, vg, vb, mr, mg, mb;

    ToOutput(r, g, b, vr, vg, vb);

    float2 gain = 0;
    [branch] if (D != 1)
        gain = RatioGain(PositiveMax(vr, PositiveMax(vg, vb)), alpha);

    mr = mg = mb = 0;
    [loop] for (int i = 0; i < 3; ++i)
    {
        float2 channel = i == 0 ? vr : (i == 1 ? vg : vb);
        float2 value = 0;
        [branch] if (D != 0)
            value = MapChannel(channel, alpha);
        [branch] if (D != 1)
        {
            float2 scaled = Graph_Mul(channel, gain);
            value = D == 0 ? scaled : Graph_Add(Graph_Mul(scaled, Graph_Parts(1-D)), Graph_Mul(value, Graph_Parts(D)));
        }
        if (i == 0) mr = value;
        else if (i == 1) mg = value;
        else mb = value;
    }

    return ToCanonical(mr, mg, mb, c.a);
}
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
float2 GamutClip(float2 x,float2 peak){if(x.x<=0)return float2(0,0);return GraphGamut0.z>0 && AtLeastParts(x,peak)?peak:x;}
float4 Ymm4RgbGamut(float4 c){
    if(!all(isfinite(c)) || c.a<=0 || c.a>1){
        if(all(c==0.0))return c;
        float3 v=float3(dot(Out0.xyz,c.rgb/c.a),dot(Out1.xyz,c.rgb/c.a),dot(Out2.xyz,c.rgb/c.a));
        float3 mapped=MapOutputGamut(v,GraphGamut1.xyz,GraphGamut0.y,GraphGamut0.z,(int)GraphGamut0.x)*c.a;
        return float4(dot(Back0.xyz,mapped),dot(Back1.xyz,mapped),dot(Back2.xyz,mapped),c.a);
    }
    float2 r=Graph_SignedParts(c.r),g=Graph_SignedParts(c.g),b=Graph_SignedParts(c.b);
    float2 x, v, z;
    ToOutput(r, g, b, x, v, z);
    float2 peak=Graph_Mul(Graph_Parts(GraphGamut0.z),Graph_Parts(c.a));
    float2 mx=x,mv=v,mz=z;
    if(GraphGamut0.x==1.0){mx=GamutClip(x,peak);mv=GamutClip(v,peak);mz=GamutClip(z,peak);}
    else{
        float2 y=Graph_Row(GraphGamut1.xyz,x,v,z);
        if(y.x<0 || (GraphGamut0.z>0 && AtLeastParts(y,peak) && any(y!=peak))){float neutral=y.x<0?0:Graph_Result(peak);return float4(neutral,neutral,neutral,c.a);}
        if(y.x==0 || (GraphGamut0.z>0 && all(y==peak))){mx=y;mv=y;mz=y;}
        else{
            float2 dx=Sub(x,y),dv=Sub(v,y),dz=Sub(z,y);
            float2 distance=PositiveMax(Graph_Div(float2(-dx.x,dx.y),y),PositiveMax(Graph_Div(float2(-dv.x,dv.y),y),Graph_Div(float2(-dz.x,dz.y),y)));
            if(GraphGamut0.z>0){float2 headroom=Sub(peak,y);distance=PositiveMax(distance,PositiveMax(Graph_Div(dx,headroom),PositiveMax(Graph_Div(dv,headroom),Graph_Div(dz,headroom))));}
            if(!AtLeastParts(distance,Graph_Parts(GraphGamut0.y)) || distance.x==0)return c;
            float radius=Graph_Result(distance),start=GraphGamut0.y;
            float compressed=start+(1-start)*(1-exp(-(radius-start)/(1-start)));
            float2 gain=Graph_Div(Graph_Parts(compressed),distance);
            mx=Graph_Add(y,Graph_Mul(dx,gain));mv=Graph_Add(y,Graph_Mul(dv,gain));mz=Graph_Add(y,Graph_Mul(dz,gain));
        }
    }
    if(all(mx==x)&&all(mv==v)&&all(mz==z))return c;
    return ToCanonical(mx, mv, mz, c.a);
}
Texture3D<float4> CstToneLutTexture : register(t2);
SamplerState CstToneLutSampler : register(s2);

float CstLutPq(float relativeTo10000)
{
    float p = pow(relativeTo10000, 2610.0 / 16384.0);
    return pow((3424.0 / 4096.0 + (2413.0 / 128.0) * p) /
               (1.0 + (2392.0 / 128.0) * p), 2523.0 / 32.0);
}

float CstLutFraction(float component, float2 limit)
{
    uint bits = asuint(component);
    if ((bits & 0x80000000u) != 0 || bits == 0) return 0;
    float2 v = Graph_Parts(component);
    if (AtLeastParts(v, limit)) return 1;
    return Graph_Result(Graph_Div(v, limit));
}

float4 CstLutMap(float4 c, float peak, float white)
{
    if ((asuint(c.a) & 0x7fffffffu) == 0) return 0;
    float2 alpha = Graph_Parts(c.a);
    float2 limit = Graph_Mul(Graph_Parts(peak), alpha);
    float3 fractions = float3(CstLutFraction(c.r, limit), CstLutFraction(c.g, limit), CstLutFraction(c.b, limit));
    float relativePeak = peak / 100;
    float black = CstLutPq(0);
    float3 coords = float3(CstLutPq(fractions.r * relativePeak), CstLutPq(fractions.g * relativePeak),
                           CstLutPq(fractions.b * relativePeak));
    coords = saturate((coords - black) / (CstLutPq(relativePeak) - black));
    float width=GraphLutValues.z;

    float3 rgb = CstToneLutTexture.SampleLevel(CstToneLutSampler, (coords * (width - 1) + 0.5) / width, 0).rgb;
    float2 scale = Graph_Mul(Graph_Parts(white), alpha);
    return float4(Graph_Result(Graph_Mul(Graph_Parts(rgb.r), scale)), Graph_Result(Graph_Mul(Graph_Parts(rgb.g), scale)), Graph_Result(Graph_Mul(Graph_Parts(rgb.b), scale)), c.a);
}
// 単位行列の RGB クリップではトーン処理後の丸めを維持する。
// 非負の FP32 はビット列の大小が値の大小に一致し、微小な乗算済み RGB も比較できる。
float4 ClipIdentityRgb(float4 c)
{
    uint3 positive = asuint(c.rgb);
    positive = (positive & 0x80000000u) != 0u ? 0u : positive;
    [branch] if (c.a == 1.0)
    {
        uint limit = min(asuint(O), asuint(GraphGamut0.z));
        return float4(asfloat(min(positive, limit)), c.a);
    }

    float2 alpha = Graph_Parts(c.a);
    float3 tone = 0;
    [loop] for (int i = 0; i < 3; ++i)
    {
        uint channel = i == 0 ? positive.r : (i == 1 ? positive.g : positive.b);
        float value = Graph_Result(MapChannel(Graph_Parts(asfloat(channel)), alpha));
        if (i == 0) tone.r = value;
        else if (i == 1) tone.g = value;
        else tone.b = value;
    }
    float peak = Graph_Result(Graph_Mul(Graph_Parts(GraphGamut0.z), alpha));
    return float4(asfloat(min(asuint(tone), asuint(peak))), c.a);
}

float4 Ymm4RgbMap(float4 c)
{
    uint selected=(uint)GraphSelectors.w;
    [branch] if ((selected & 7u) == 3u && MatrixFlags == 3u && Mode == 3 && S == 1
        && GraphGamut0.x == 1 && O > 0 && GraphGamut0.z > 0 && GraphLutValues.w == 0
        && c.a > 0 && c.a <= 1 && all(isfinite(c.rgb)))
        return ClipIdentityRgb(c);
    [branch] if((selected&1u)!=0u) c=Ymm4RgbTone(c);
    [branch] if(GraphLutValues.w!=0.0) c=CstLutMap(c,GraphLutValues.x,GraphLutValues.y);
    [branch] if((selected&2u)!=0u) c=Ymm4RgbGamut(c);
    return (selected&4u)!=0u ? float4(0,0,0,c.a) : c;
}

float Ymm4PublicFinite(float x)
{
    return isnan(x) ? 0.0 : clamp(x, -3.402823466e+38, 3.402823466e+38);
}
float3 Ymm4PublicFiniteRgb(float3 rgb)
{
    return float3(Ymm4PublicFinite(rgb.r),Ymm4PublicFinite(rgb.g),Ymm4PublicFinite(rgb.b));
}
uint Ymm4EncodingApply(float4 source, out float4 result)
{
    float coverage=isnan(source.a)?0.0:saturate(source.a);
    source.rgb=Ymm4PublicFiniteRgb(source.rgb);
    [branch] if(GraphSelectors.z==1.0) source.a=1.0;
    else source=coverage>0.0 ? float4(source.rgb,coverage) : 0.0;
    precise float4 intermediate, encoded=0.0;
    uint decodeFlags=DecodeApply(source,intermediate), encodeFlags=0u;
    if(decodeFlags==0u || (decodeFlags&128u)!=0u)
    {
        intermediate=Ymm4RgbMap(intermediate);
        encodeFlags=EncodeApply(intermediate,encoded);
    }
    encoded.rgb=Ymm4PublicFiniteRgb(encoded.rgb);
    result=encoded;
    return decodeFlags|(encodeFlags<<8u);
}
