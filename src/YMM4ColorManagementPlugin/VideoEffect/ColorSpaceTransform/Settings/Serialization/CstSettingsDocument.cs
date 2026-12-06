using System.IO;
using Newtonsoft.Json;
#if !YMM4_CST_ADAPTER_WIRE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
#endif

#if YMM4_CST_ADAPTER_WIRE
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection
#else
namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization
#endif
{

    // CST の既定値と検証範囲を持つ保存用の型。観測値や画面の編集状態は別に管理する。
    // 省略時は初期値を使い、明示された null は検証で検出する。
    internal sealed class CstSettingsDocument
    {
        internal const double DefaultGamma = 2.4;
        internal const double DefaultHlgPeakNits = 1000;
        internal const double DefaultLinearUnitNits = 100;

        public InputDocument? Input { get; set; } = new();
        public OutputDocument? Output { get; set; } = new();
        public ToneDocument? ToneMapping { get; set; } = new();
        public GamutDocument? GamutMapping { get; set; } = new();
        public string? UnresolvedMappingId { get; set; }

        internal void Validate()
        {
            var i = Input ?? throw Bad("null-input");
            var o = Output ?? throw Bad("null-output");
            var t = ToneMapping ?? throw Bad("null-tone");
            var g = GamutMapping ?? throw Bad("null-gamut");
            if (i.Mode is not ("Automatic" or "Explicit") || o.Target is not ("TimelineColorSpace" or "Explicit"))
            {
                throw Bad("mode-or-target");
            }

            i.Validate(true);
            o.Validate(false);
            _ = Choice<CstWhiteLuminanceMode>(i.SceneWhiteMode);
            _ = Number(i.SceneWhiteNits, 1, 1000);
            _ = Choice<CstInputPeakSource>(i.PqPeakSource);
            _ = Choice<CstOutputPeakSource>(o.PqPeakSource);
            _ = Number(i.PqPeakNits, .001, 10000);
            _ = Number(o.PqPeakNits, 0, 10000);
            _ = Choice<ColorSpaceTransformToneMappingMode>(t.Method);
            _ = Choice<ColorSpaceTransformGamutMappingMode>(g.Method);
            var m = t.Mobius ?? throw Bad("null-mobius");
            var c = t.RgbClip ?? throw Bad("null-rgb-clip");
            _ = m.Automatic ?? throw Bad("null-mobius-automatic");
            _ = c.Automatic ?? throw Bad("null-clip-automatic");
            CstManualToneValidation.Validate(Number(m.InputPeakNits, .001, 10000), Number(m.OutputPeakNits, 0, 10000),
                Number(m.KneeNits, 0, 10000), Number(m.ExposureScale, 1d / 65536, 65536), Number(m.ChannelMixPercent, 0, 100) / 100);
            CstManualToneValidation.ValidateRgbClip(Number(c.LuminanceNits, 0, 10000));
            _ = Number(g.CompressionStartPercent, 0, 99);
        }

#if !YMM4_CST_ADAPTER_WIRE
        internal static CstSettingsDocument Capture(ColorSpaceTransformVideoEffect e)
        {
            var value = new CstSettingsDocument { UnresolvedMappingId = e.UnresolvedMappingId };
            var i = value.Input!;
            var o = value.Output!;
            i.SceneWhiteMode = e.SceneWhiteMode.ToString();
            i.SceneWhiteNits = e.SceneWhiteNits;
            i.Mode = e.UseAutomaticInputColor ? "Automatic" : "Explicit";
            o.Target = e.OutputTarget switch
            {
                CstOutputTarget.Timeline => "TimelineColorSpace",
                CstOutputTarget.Explicit => "Explicit",
                _ => throw Bad("output-target")
            };
            i.Capture(e.SourceGamutId, e.SourceTransferId, e.SourceGammaOverride, e.InputWhiteMode, e.InputWhiteNits,
                e.InputLinearUnitNitsOverride, e.InputHlgPeakNitsOverride, e.InputHlgGammaMode, e.InputHlgSystemGamma);
            o.Capture(e.DestinationGamutId, e.DestinationTransferId, e.DestinationGammaOverride, e.OutputWhiteMode, e.OutputWhiteNits,
                e.OutputLinearUnitNitsOverride, e.OutputHlgPeakNitsOverride, e.OutputHlgGammaMode, e.OutputHlgSystemGamma);
            i.PqPeakSource = e.InputPqPeakSource.ToString();
            i.PqPeakNits = e.InputPqPeakNits;
            o.PqPeakSource = e.OutputPqPeakSource.ToString();
            o.PqPeakNits = e.OutputPqPeakNits;
            value.ToneMapping!.Method = e.ToneMapping.ToString();
            value.ToneMapping.Mobius = new()
            {
                Automatic = e.MobiusAutomatic,
                InputPeakNits = e.ToneInputPeakNits,
                OutputPeakNits = e.ToneOutputPeakNits,
                KneeNits = e.ToneKneeNits,
                ExposureScale = e.ToneScale,
                ChannelMixPercent = e.ToneChannelMixPercent
            };
            value.ToneMapping.RgbClip = new()
            {
                Automatic = e.RgbClipAutomatic,
                LuminanceNits = e.ClippingLuminanceNits
            };
            value.GamutMapping!.Method = e.GamutMapping.ToString();
            value.GamutMapping.CompressionStartPercent = e.GamutCompressionStartPercent;
            return value;
        }

        // 保存内容の全項目を検証してから反映する。
        // UI・API のセッターが入力値を範囲内に収める前に、範囲外の保存値を拒否する。
        internal void Apply(ColorSpaceTransformVideoEffect e)
        {
            var i = Input!;
            var o = Output!;
            var t = ToneMapping!;
            var m = t.Mobius!;
            var c = t.RgbClip!;
            var g = GamutMapping!;
            e.SceneWhiteMode = Choice<CstWhiteLuminanceMode>(i.SceneWhiteMode);
            e.SceneWhiteNits = i.SceneWhiteNits!.Value;
            e.SourceGamutId = i.GamutId!;
            e.SourceTransferId = i.TransferId!;
            e.SourceGammaOverride = i.GammaUsesDefault ? null : i.Gamma!.Value;
            e.InputWhiteMode = Choice<CstWhiteLuminanceMode>(i.ReferenceWhiteMode);
            e.InputWhiteNits = i.ReferenceWhiteNits!.Value;
            e.InputLinearUnitNitsOverride = i.LinearUnitUsesDefault ? null : i.LinearUnitNits!.Value;
            e.InputHlgPeakNitsOverride = i.HlgPeakUsesDefault ? null : i.HlgPeakNits!.Value;
            e.InputHlgGammaMode = Choice<CstHlgGammaMode>(i.HlgSystemGammaMode);
            e.InputHlgSystemGamma = i.HlgSystemGamma!.Value;
            e.InputPqPeakSource = Choice<CstInputPeakSource>(i.PqPeakSource);
            e.InputPqPeakNits = i.PqPeakNits!.Value;
            e.UseAutomaticInputColor = i.Mode == "Automatic";
            e.DestinationGamutId = o.GamutId!;
            e.DestinationTransferId = o.TransferId!;
            e.DestinationGammaOverride = o.GammaUsesDefault ? null : o.Gamma!.Value;
            e.OutputWhiteMode = Choice<CstWhiteLuminanceMode>(o.ReferenceWhiteMode);
            e.OutputWhiteNits = o.ReferenceWhiteNits!.Value;
            e.OutputLinearUnitNitsOverride = o.LinearUnitUsesDefault ? null : o.LinearUnitNits!.Value;
            e.OutputHlgPeakNitsOverride = o.HlgPeakUsesDefault ? null : o.HlgPeakNits!.Value;
            e.OutputHlgGammaMode = Choice<CstHlgGammaMode>(o.HlgSystemGammaMode);
            e.OutputHlgSystemGamma = o.HlgSystemGamma!.Value;
            e.OutputPqPeakSource = Choice<CstOutputPeakSource>(o.PqPeakSource);
            e.OutputPqPeakNits = o.PqPeakNits!.Value;
            e.OutputTarget = o.Target == "TimelineColorSpace" ? CstOutputTarget.Timeline : CstOutputTarget.Explicit;
            e.MobiusAutomatic = m.Automatic!.Value;
            e.ToneInputPeakNits = m.InputPeakNits!.Value;
            e.ToneOutputPeakNits = m.OutputPeakNits!.Value;
            e.ToneKneeNits = m.KneeNits!.Value;
            e.ToneScale = m.ExposureScale!.Value;
            e.ToneChannelMixPercent = m.ChannelMixPercent!.Value;
            e.RgbClipAutomatic = c.Automatic!.Value;
            e.ClippingLuminanceNits = c.LuminanceNits!.Value;
            e.ToneMapping = Choice<ColorSpaceTransformToneMappingMode>(t.Method);
            e.GamutCompressionStartPercent = g.CompressionStartPercent!.Value;
            e.GamutMapping = Choice<ColorSpaceTransformGamutMappingMode>(g.Method);
        }

#endif
        private static T Choice<T>(string? value) where T : struct, Enum
            => Enum.TryParse<T>(value, out var parsed) && Enum.GetName(parsed) == value ? parsed : throw Bad("choice:" + value);
        private static double Number(double? value, double minimum, double maximum)
            => value is { } number && double.IsFinite(number) && number >= minimum && number <= maximum ? number : throw Bad("number");
        private static InvalidDataException Bad(string reason) => new("cst-settings-" + reason);

        internal class AxisDocument
        {
            public string? GamutId { get; set; } = "bt709-d65";
            public string? TransferId { get; set; } = "srgb";
            public double? Gamma { get; set; } = DefaultGamma;
            public string? ReferenceWhiteMode { get; set; } = "Automatic";
            public double? ReferenceWhiteNits { get; set; } = 100;
            public double? LinearUnitNits { get; set; } = DefaultLinearUnitNits;
            public double? HlgPeakNits { get; set; } = DefaultHlgPeakNits;
            public string? HlgSystemGammaMode { get; set; } = "Manual";
            public double? HlgSystemGamma { get; set; } = 1.2;
            // 実効値も保存して旧版が読めるようにし、フラグのない既存の値は手動として開く。
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool GammaUsesDefault { get; set; }
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool LinearUnitUsesDefault { get; set; }
            [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
            public bool HlgPeakUsesDefault { get; set; }
            internal void Validate(bool input)
            {
                if (!CstColorDefinitions.IsAllowed(GamutId, TransferId, input))
                {
                    throw Bad("definition-id");
                }

                _ = Choice<CstWhiteLuminanceMode>(ReferenceWhiteMode);
                _ = Choice<CstHlgGammaMode>(HlgSystemGammaMode);
                _ = Number(Gamma, 1, 4);
                _ = Number(ReferenceWhiteNits, 1, 10000);
                _ = Number(LinearUnitNits, .001, 10000);
                _ = Number(HlgPeakNits, 10, 10000);
                _ = Number(HlgSystemGamma, .5, 2);
                if ((GammaUsesDefault && Gamma != DefaultGamma) ||
                    (LinearUnitUsesDefault && LinearUnitNits != DefaultLinearUnitNits) ||
                    (HlgPeakUsesDefault && HlgPeakNits != DefaultHlgPeakNits))
                {
                    throw Bad("default-number");
                }
            }
            internal void Capture(string gamut, string transfer, double? gamma, CstWhiteLuminanceMode whiteMode, double white,
                double? linear, double? hlgPeak, CstHlgGammaMode hlgMode, double hlgGamma)
            {
                GamutId = gamut;
                TransferId = transfer;
                Gamma = gamma ?? DefaultGamma;
                GammaUsesDefault = gamma is null;
                ReferenceWhiteMode = whiteMode.ToString();
                ReferenceWhiteNits = white;
                LinearUnitNits = linear ?? DefaultLinearUnitNits;
                LinearUnitUsesDefault = linear is null;
                HlgPeakNits = hlgPeak ?? DefaultHlgPeakNits;
                HlgPeakUsesDefault = hlgPeak is null;
                HlgSystemGammaMode = hlgMode.ToString();
                HlgSystemGamma = hlgGamma;
            }
        }
        internal sealed class InputDocument : AxisDocument
        {
            public string? SceneWhiteMode { get; set; } = "Automatic";
            public double? SceneWhiteNits { get; set; } = 100;
            public string? Mode { get; set; } = "Automatic";
            public string? PqPeakSource { get; set; } = "Metadata";
            public double? PqPeakNits { get; set; } = 1000;
        }
        internal sealed class OutputDocument : AxisDocument
        {
            public string? Target { get; set; } = "TimelineColorSpace";
            public string? PqPeakSource { get; set; } = "Project";
            public double? PqPeakNits { get; set; } = 1000;
        }
        internal sealed class ToneDocument
        {
            public string? Method { get; set; } = "None";
            public MobiusDocument? Mobius { get; set; } = new();
            public ClipDocument? RgbClip { get; set; } = new();
        }
        internal sealed class MobiusDocument
        {
            public bool? Automatic { get; set; } = false;
            public double? InputPeakNits { get; set; } = 1000;
            public double? OutputPeakNits { get; set; } = 100;
            public double? KneeNits { get; set; } = 50;
            public double? ExposureScale { get; set; } = 1;
            public double? ChannelMixPercent { get; set; } = 0;
        }
        internal sealed class ClipDocument
        {
            public bool? Automatic { get; set; } = false;
            public double? LuminanceNits { get; set; } = 100;
        }
        internal sealed class GamutDocument
        {
            public string? Method { get; set; } = "None";
            public double? CompressionStartPercent { get; set; } = 80;
        }
    }
}
