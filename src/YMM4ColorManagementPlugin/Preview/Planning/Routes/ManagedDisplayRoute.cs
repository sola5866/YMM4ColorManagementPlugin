// 表示状態の分類を、提示機能の接続で使う経路 ID に変換する。
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.Planning.Routes
{
    internal static class ManagedDisplayRoute
    {
        internal static string From(PreviewDisplayModeKind mode) => mode switch
        {
            PreviewDisplayModeKind.MonitorIccSdr => "sdr-icc",
            PreviewDisplayModeKind.SdrAcm => "sdr-acm-scrgb",
            PreviewDisplayModeKind.Hdr => "hdr-scrgb",
            _ => "unavailable",
        };
    }
}
