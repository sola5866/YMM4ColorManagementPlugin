// プロジェクトと表示先の SDR／HDR の組み合わせを、提示変換を決めるための分類で表す。
namespace YMM4ColorManagementPlugin.Preview.Planning.ScRgb
{
    internal enum PreviewDeliveryKind
    {
        SdrProjectToSdrDisplay,
        HdrProjectToSdrDisplayFallback,
        SdrProjectToHdrDisplay,
        HdrProjectToHdrDisplay,
    }
}
