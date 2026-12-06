using System.Globalization;
using System.Numerics;
using YMM4ColorManagementPlugin.Preview.DisplayState.Dxgi;

namespace YMM4ColorManagementPlugin.Preview.DisplayState
{
    internal sealed record PreviewDisplaySnapshot(
        IntPtr WindowHwnd,
        string DisplayDeviceName,
        long AdapterLuid,
        uint SourceId,
        uint TargetId,
        PreviewDisplayModeKind ActiveMode,
        bool AdvancedColorSupported,
        bool AdvancedColorActive,
        bool AdvancedColorLimitedByPolicy,
        bool HdrSupported,
        bool HdrUserEnabled,
        bool WideColorSupported,
        bool WideColorUserEnabled,
        PreviewAdvancedColorMode ActiveColorMode,
        uint ColorEncoding,
        uint BitsPerColorChannel,
        double? SdrWhiteLevelNits,
        string SdrWhiteLevelReason,
        double? MinLuminanceNits,
        double? MaxLuminanceNits,
        double? MaxFullFrameLuminanceNits,
        string DisplayLuminanceReason,
        Vector2? RedPrimary,
        Vector2? GreenPrimary,
        Vector2? BluePrimary,
        Vector2? WhitePoint,
        string DisplayChromaticityReason,
        string GenerationKey,
        string Reason)
    {
        // 現在の表示先を観測で識別するための値。ネイティブ資源の所有権やプロジェクトの保存状態を持たない。
        public PreviewDisplayTargetIdentity? TargetIdentity
        {
            get; init;
        }
        public string TargetIdentityReason { get; init; } = "not-queried";
        public WindowsDisplayCapabilityObservation? CapabilityObservation
        {
            get; init;
        }

        public static PreviewDisplaySnapshot Unknown(IntPtr hwnd, string reason) => new(
            hwnd,
            "",
            0,
            0,
            0,
            PreviewDisplayModeKind.Unknown,
            false,
            false,
            false,
            false,
            false,
            false,
            false,
            PreviewAdvancedColorMode.Unknown,
            0,
            0,
            null,
            "unavailable",
            null,
            null,
            null,
            "unavailable",
            null,
            null,
            null,
            null,
            "unavailable",
            $"unknown|{reason}",
            reason);

        public PreviewDisplaySnapshot WithDisplayLuminance(
            double? minLuminanceNits,
            double? maxLuminanceNits,
            double? maxFullFrameLuminanceNits,
            string reason)
        {
            var suffix = string.Join(
                "|",
                FormatNullable(minLuminanceNits),
                FormatNullable(maxLuminanceNits),
                FormatNullable(maxFullFrameLuminanceNits),
                reason);
            return this with
            {
                MinLuminanceNits = minLuminanceNits,
                MaxLuminanceNits = maxLuminanceNits,
                MaxFullFrameLuminanceNits = maxFullFrameLuminanceNits,
                DisplayLuminanceReason = reason,
                GenerationKey = GenerationKey + "|" + suffix,
            };
        }

        public PreviewDisplaySnapshot WithDisplayChromaticities(
            Vector2? redPrimary,
            Vector2? greenPrimary,
            Vector2? bluePrimary,
            Vector2? whitePoint,
            string reason)
        {
            var suffix = string.Join(
                "|",
                FormatNullable(redPrimary),
                FormatNullable(greenPrimary),
                FormatNullable(bluePrimary),
                FormatNullable(whitePoint),
                reason);
            return this with
            {
                RedPrimary = redPrimary,
                GreenPrimary = greenPrimary,
                BluePrimary = bluePrimary,
                WhitePoint = whitePoint,
                DisplayChromaticityReason = reason,
                GenerationKey = GenerationKey + "|" + suffix,
            };
        }

        private static string FormatNullable(double? value) => value?.ToString(
            "0.########",
            CultureInfo.InvariantCulture) ?? "unavailable";

        private static string FormatNullable(Vector2? value) => value.HasValue
            ? value.Value.X.ToString("0.########", CultureInfo.InvariantCulture)
                + ","
                + value.Value.Y.ToString("0.########", CultureInfo.InvariantCulture)
            : "unavailable";
    }
}
