// 観測した表示条件を、モニター ICC を使う SDR、ACM が有効な SDR、HDR に分類する。
namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    internal enum PreviewDisplayModeKind
    {
        Unknown,
        MonitorIccSdr,
        SdrAcm,
        Hdr,
    }
}
