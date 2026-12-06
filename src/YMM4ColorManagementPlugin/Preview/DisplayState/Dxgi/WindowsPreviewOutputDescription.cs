using System.Globalization;
using System.Numerics;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi
{
    /// <summary>Windows の DXGI 出力から取得した表示能力の報告値です。</summary>
    internal sealed record WindowsDisplayOutputDescription(
        IntPtr Monitor, string DeviceName, bool AttachedToDesktop,
        int BitsPerColor, int ColorSpace,
        double MinLuminance, double MaxLuminance, double MaxFullFrameLuminance,
        Vector2 RedPrimary, Vector2 GreenPrimary, Vector2 BluePrimary, Vector2 WhitePoint)
    {
        public string GenerationKey => string.Join("|", Monitor, DeviceName, AttachedToDesktop, BitsPerColor, ColorSpace,
            F(MinLuminance), F(MaxLuminance), F(MaxFullFrameLuminance), V(RedPrimary), V(GreenPrimary), V(BluePrimary), V(WhitePoint));
        public string LuminanceReason => double.IsFinite(MinLuminance) && double.IsFinite(MaxLuminance)
            && double.IsFinite(MaxFullFrameLuminance) ? "dxgi-windows-reported" : "dxgi-windows-reported-nonfinite-luminance";
        public string ChromaticityReason => Finite(RedPrimary) && Finite(GreenPrimary) && Finite(BluePrimary) && Finite(WhitePoint)
            ? "dxgi-windows-reported" : "dxgi-windows-reported-nonfinite-chromaticity";
        private static bool Finite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
        private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        private static string V(Vector2 value) => F(value.X) + "," + F(value.Y);
    }
}
