// プレビューが認識する原色・伝達方式の組み合わせを、解析済みのプロファイル ID で表す。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal enum ColorProfileId
    {
        Unknown,
        SdrBt709,
        Srgb,
        HdrBt2100Pq,
        HdrBt2100Hlg,
        LinearBt2020,
        SdrBt2020,
    }
}
