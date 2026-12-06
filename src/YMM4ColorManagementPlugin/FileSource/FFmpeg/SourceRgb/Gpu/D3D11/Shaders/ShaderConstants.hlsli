// 復号面サンプラーが共有する b0。C# の ShaderConstants と型および順序をそろえる。
cbuffer ConversionOptions : register(b0)
{
    float LumaCodeOffset;
    float LumaCodeRange;
    float ChromaCodeOffset;
    float ChromaCodeRange;
    float Kr;
    float Kb;
    float Kg;
    float Padding0;
    uint OutputWidth;
    uint OutputHeight;
    float SampleCodeScale;
    float SampleCodeDivisor;
    uint HorizontalSubsampling;
    uint VerticalSubsampling;
    // x は色差の下寄せ、y はパック形式の識別値。
    float2 SamplingPadding;
};
