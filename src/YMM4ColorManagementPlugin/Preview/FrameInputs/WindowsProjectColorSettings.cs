// 表示計画が参照する出力プロファイルと、SDR 白および HDR ピークの輝度を保持する。輝度の単位は nit。
namespace YMM4ColorManagementPlugin.Preview.FrameInputs
{
    internal sealed class WindowsProjectColorSettings
    {
        public string DefaultOutputProfile { get; set; } = "sdr-bt709";
        public double DefaultSdrWhiteNits { get; set; } = 100;
        public double DefaultHdrPeakNits { get; set; } = 1000;
    }
}
