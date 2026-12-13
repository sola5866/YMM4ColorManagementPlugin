namespace YMM4ColorManagementPlugin.FileWriter.FFmpeg.OutputProcessing.Gpu.D3D11.Packing
{
    internal static class GpuPackingShaderSource
    {
        // Raw Buffer と P010 の各面で、色差の間引きと上位ビットへの量子化を共通にする。
        // 4:2:0 left は左列の上下を平均し、topleft と 4:2:2 left は左上の 1 点を使う。
        // NV12 は UV 2 組、P010 は上位詰めの UV 1 組で 1 DWORD を構成する。
        // BT.709 / BT.2100 の非負の符号値は、ちょうど半分なら上の整数を選ぶ。
        // 0.5 直下の値に加算すると 1 に丸まり得るため、整数側から境界を作る。
        private const string Sampling = """
cbuffer C : register(b0) {
    uint Width; uint Height; uint Flags; uint Shift;
    uint StepX; uint StepY; uint SampleHeight; uint ThreadsPerRow;
    uint UOffset; uint VOffset; uint SemiPlanar; uint Rgb24;
};
Texture2D<float4> Encoded : register(t0);

float3 Coefficients()
{
    return (Flags & 2u) != 0 ? float3(0.2627,0.6780,0.0593) : float3(0.2126,0.7152,0.0722);
}

uint Quantize(float value, bool chroma)
{
    bool full = (Flags & 1u) != 0;
    float scale = (Flags & 8u) != 0 ? 4.0 : 1.0;
    float maximum = 256.0 * scale - 1.0;
    float lo = full ? 0 : 16.0 * scale;
    float hi = full ? maximum : (chroma ? 240.0 : 235.0) * scale;
    float offset = chroma ? 128.0 * scale : lo;
    float gain = full ? maximum : (chroma ? 224.0 : 219.0) * scale;
    float code = offset + gain * value;
    float bounded = isnan(code) ? offset : clamp(code, lo, hi);
    uint lower = (uint)bounded;
    return (lower + (bounded >= lower + 0.5 ? 1u : 0u)) << Shift;
}
float Luma(float3 c, float3 k) { return k.r*c.r + k.g*c.g + k.b*c.b; }


float3 Pixel(uint index)
{
    return Encoded.Load(int3(index % Width, index / Width, 0)).rgb;
}

uint2 Chroma(uint index, float3 k)
{
    uint width = Width / StepX;
    uint2 origin = uint2(index % width * StepX, index / width * StepY);
    float cb = 0, cr = 0;
    for (uint dy = 0; dy < SampleHeight; ++dy)
    {
        float3 q = Encoded.Load(int3(origin + uint2(0,dy),0)).rgb;
        float y = Luma(q, k);
        cb += (q.b-y)/(2*(1-k.b));
        cr += (q.r-y)/(2*(1-k.r));
    }
    return uint2(Quantize(cb/SampleHeight, true), Quantize(cr/SampleHeight, true));
}

""";

        // 同一テクスチャの両面は同時にバインドできない。各スライスの UAV を個別に設定する。
        internal const string NativeY = Sampling + """

RWTexture2DArray<unorm float> Plane : register(u0);
[numthreads(16,16,1)]
void StorePlane(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Width || id.y >= Height) return;
    float3 rgb = Encoded.Load(int3(id.xy, 0)).rgb;
    Plane[id] = Quantize(Luma(rgb, Coefficients()), false) / 65535.0;
}
""";

        internal const string NativeUv = Sampling + """

RWTexture2DArray<unorm float2> Plane : register(u0);
[numthreads(16,16,1)]
void StorePlane(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= Width / 2 || id.y >= Height / 2) return;
    Plane[id] = Chroma(id.y * (Width / 2) + id.x, Coefficients()) / 65535.0;
}
""";

        // 各スレッドはプレーン内の連続したサンプルを取り、行境界をまたいでも DWORD を共有しない。
        internal const string General = Sampling + """

RWByteAddressBuffer Output : register(u0);

uint RgbCode(uint index)
{
    if (index >= Width * Height) return 0;
    float3 c = Pixel(index);
    return Quantize(c.r, false) | (Quantize(c.g, false) << 8) | (Quantize(c.b, false) << 16);
}

void StoreRgb24(uint first)
{
    uint a = RgbCode(first);
    uint b = RgbCode(first + 1);
    uint c = RgbCode(first + 2);
    uint d = RgbCode(first + 3);
    uint address = first * 3;
    uint remaining = Width * Height - first;
    Output.Store(address, a | (b << 24));
    if (remaining > 1) Output.Store(address + 4, (b >> 8) | (c << 16));
    if (remaining > 2) Output.Store(address + 8, (c >> 16) | (d << 8));
}

[numthreads(256,1,1)]
void Pack(uint3 id : SV_DispatchThreadID)
{
    uint word = id.y * ThreadsPerRow + id.x;
    uint bits = (Flags & 8u) != 0 ? 16 : 8;
    uint samples = 32 / bits;
    uint first = word * samples;
    uint pixels = Width * Height;
    if (first >= pixels) return;
    if (Rgb24 != 0)
    {
        StoreRgb24(first);
        return;
    }

    bool rgb = (Flags & 4u) != 0;
    float3 k = Coefficients();
    uint y = 0;
    uint2 uv = 0;
    for (uint i = 0; i < samples && first + i < pixels; ++i)
    {
        float3 c = Pixel(first + i);
        y |= Quantize(rgb ? c.g : Luma(c, k), false) << (i * bits);
        if (rgb)
            uv |= uint2(Quantize(c.b, false), Quantize(c.r, false)) << (i * bits);
    }
    Output.Store(word * 4, y);

    if (!rgb)
    {
        uint pairs = SemiPlanar != 0 ? samples / 2 : samples;
        uint start = word * pairs;
        uint count = pixels / (StepX * StepY);
        if (start >= count) return;
        for (uint j = 0; j < pairs && start + j < count; ++j)
        {
            uint2 pair = Chroma(start + j, k);
            if (SemiPlanar != 0)
                uv.x |= (pair.x | (pair.y << bits)) << (2 * j * bits);
            else
                uv |= pair << (j * bits);
        }
    }
    Output.Store(UOffset + word * 4, uv.x);
    if (SemiPlanar == 0) Output.Store(VOffset + word * 4, uv.y);
}
""";
    }
}
