// DisplayConfig の現在モードと能力フラグを組み合わせ、矛盾する観測では表示経路を確定しない。
using System.Globalization;
using YMM4ColorManagementPlugin.Preview.DisplayState;

namespace YMM4ColorManagementPlugin.Preview.DisplayState.DisplayConfig
{
    internal static class PreviewDisplayModeClassifier
    {
        internal const uint AdvancedColorSupportedMask = 1u << 0;
        internal const uint AdvancedColorActiveMask = 1u << 1;
        internal const uint AdvancedColorLimitedByPolicyMask = 1u << 3;
        internal const uint HdrSupportedMask = 1u << 4;
        internal const uint HdrUserEnabledMask = 1u << 5;
        internal const uint WideColorSupportedMask = 1u << 6;
        internal const uint WideColorUserEnabledMask = 1u << 7;

        public static PreviewDisplaySnapshot Classify(
            IntPtr hwnd,
            string displayDeviceName,
            long adapterLuid,
            uint sourceId,
            uint targetId,
            uint flags,
            uint colorEncoding,
            uint bitsPerColorChannel,
            int activeColorMode,
            double? sdrWhiteLevelNits = null,
            string sdrWhiteLevelReason = "not-queried")
        {
            var supported = HasFlag(flags, AdvancedColorSupportedMask);
            var active = HasFlag(flags, AdvancedColorActiveMask);
            var limited = HasFlag(flags, AdvancedColorLimitedByPolicyMask);
            var hdrSupported = HasFlag(flags, HdrSupportedMask);
            var hdrUserEnabled = HasFlag(flags, HdrUserEnabledMask);
            var wcgSupported = HasFlag(flags, WideColorSupportedMask);
            var wcgUserEnabled = HasFlag(flags, WideColorUserEnabledMask);
            var colorMode = activeColorMode switch
            {
                0 => PreviewAdvancedColorMode.Sdr,
                1 => PreviewAdvancedColorMode.Wcg,
                2 => PreviewAdvancedColorMode.Hdr,
                _ => PreviewAdvancedColorMode.Unknown,
            };

            var (mode, reason) = ResolveMode(
                supported,
                active,
                hdrSupported,
                wcgSupported,
                colorMode);
            var generationKey = string.Join(
                "|",
                displayDeviceName,
                adapterLuid.ToString("X16", CultureInfo.InvariantCulture),
                sourceId.ToString(CultureInfo.InvariantCulture),
                targetId.ToString(CultureInfo.InvariantCulture),
                mode,
                colorMode,
                flags.ToString("X8", CultureInfo.InvariantCulture),
                bitsPerColorChannel.ToString(CultureInfo.InvariantCulture),
                sdrWhiteLevelNits?.ToString("0.########", CultureInfo.InvariantCulture) ?? "unavailable",
                sdrWhiteLevelReason);

            return new PreviewDisplaySnapshot(
                hwnd,
                displayDeviceName,
                adapterLuid,
                sourceId,
                targetId,
                mode,
                supported,
                active,
                limited,
                hdrSupported,
                hdrUserEnabled,
                wcgSupported,
                wcgUserEnabled,
                colorMode,
                colorEncoding,
                bitsPerColorChannel,
                sdrWhiteLevelNits,
                sdrWhiteLevelReason,
                null,
                null,
                null,
                "not-queried",
                null,
                null,
                null,
                null,
                "not-queried",
                generationKey,
                reason);
        }

        private static (PreviewDisplayModeKind Mode, string Reason) ResolveMode(
            bool advancedColorSupported,
            bool advancedColorActive,
            bool hdrSupported,
            bool wideColorSupported,
            PreviewAdvancedColorMode activeColorMode) => activeColorMode switch
            {
                PreviewAdvancedColorMode.Sdr when !advancedColorActive =>
                    (PreviewDisplayModeKind.MonitorIccSdr, "displayconfig-sdr-inactive"),
                PreviewAdvancedColorMode.Wcg when advancedColorSupported
                    && advancedColorActive
                    && wideColorSupported =>
                    (PreviewDisplayModeKind.SdrAcm, "displayconfig-wcg-active"),
                PreviewAdvancedColorMode.Hdr when advancedColorSupported
                    && advancedColorActive
                    && hdrSupported =>
                    (PreviewDisplayModeKind.Hdr, "displayconfig-hdr-active"),
                _ => (PreviewDisplayModeKind.Unknown, "displayconfig-mode-flags-inconsistent"),
            };

        private static bool HasFlag(uint value, uint mask) => (value & mask) != 0;
    }
}
