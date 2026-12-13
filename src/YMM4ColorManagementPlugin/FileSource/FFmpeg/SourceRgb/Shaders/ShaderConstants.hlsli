// 5 種類の入力レイアウトで共有する b0。C# の D3D11SourceRgbReconstructionOptions と型および順序をそろえる。
cbuffer ConversionOptions : register(b0)
{
    float LumaCodeOffset;
    float LumaCodeRange;
    float ChromaCodeOffset;
    float ChromaCodeRange;
    float Kr;
    float Kb;
    float Kg;
    uint ValidatePixels;
    uint OutputWidth;
    uint OutputHeight;
    float SampleCodeScale;
    uint SampleRightShift;
    uint HorizontalSubsampling;
    uint VerticalSubsampling;
    uint BottomSited;
    uint PackingKind;
    float AlphaCodeMaximum;
};
