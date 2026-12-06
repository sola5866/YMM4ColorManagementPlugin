// 線形 BT.2020 を直接 ICC 変換へ渡す可否と、プロファイル識別子、レンダリングインテント、アルファ方式を保持する。
namespace YMM4ColorManagementPlugin.Preview.Planning.MonitorIcc
{
    internal sealed record MonitorIccSdrDirectPreviewPlan(
        bool UseDirectLinearBt2020,
        bool BypassPreviewSrgbEncodingShader,
        MonitorIccSdrMonitorSourceProfile SourceProfile,
        string MonitorProfileKey,
        string SourceRenderingIntent,
        string DestinationRenderingIntent,
        string AlphaMode,
        string Reason);
}
