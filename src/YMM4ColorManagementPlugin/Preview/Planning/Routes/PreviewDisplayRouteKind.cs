// モニター ICC、ACM 用 scRGB、HDR 用 scRGB の提示経路を表す。条件を確定できなければ利用不可を使う。
namespace YMM4ColorManagementPlugin.Preview.Planning.Routes
{
    internal enum PreviewDisplayRouteKind
    {
        Unavailable = 0,
        MonitorIccSdrIcc = 1,
        SdrAcmScRgb = 2,
        HdrScRgb = 3,
    }
}
