using System.ComponentModel;
using YMM4ColorManagementPlugin.PluginApi;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Planning;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Processing;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Observations
{
    internal sealed partial class CstManagedState
    {
        internal CstManagedPlan Planning => Snapshot.Plan;

        internal CstInputFacts InputFacts(ColorEffectInput input, double? projectInputWhiteNits,
            bool describeTransfer = false)
            => (describeTransfer ? input.Current?.TransferId : null, input.Current?.ReferenceWhiteNits,
                input.Current?.NominalPeakNits, input.Current?.HlgPeakNits, input.ReferencePeakNits,
                input.EffectSdrWhiteNits, projectInputWhiteNits);

        internal double ResolveAutomaticInputPeak(ColorEffectInput input, double? projectInputWhiteNits = null)
        {
            var plan = Planning;
            var facts = InputFacts(input, projectInputWhiteNits, describeTransfer: plan.InheritInput);
            return plan.InputPeak(facts, plan.PlaceScene(facts.ReferenceWhiteNits, projectInputWhiteNits));
        }

        internal bool MobiusAutomatic => Planning.MobiusAutomatic;
        internal bool RgbClipAutomatic => Planning.RgbClipAutomatic;

        internal CstInputPeakSource InputPqPeakSource => Planning.InputPqPeakSource;
        internal CstOutputPeakSource OutputPqPeakSource => Planning.OutputPqPeakSource;
        public CstInputPeakSource EditorInputPeakSource
        {
            get => UseAutomaticInputColor ? CstInputPeakSource.Metadata : InputPqPeakSource;
        }
        public CstOutputPeakSource EditorOutputPeakSource
        {
            get => UseTimelineOutput ? CstOutputPeakSource.Project : OutputPqPeakSource;
        }

        public bool ShowOutputSdr => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.ReferenceWhite);
        public bool ShowOutputHlg => UseTimelineOutput ? TimelineOutputContext?.Working?.HlgPeakNits is not null : CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Hlg);

        internal CstWhiteLuminanceMode InputWhiteMode => Planning.InputWhiteMode;
        internal CstWhiteLuminanceMode OutputWhiteMode => Planning.OutputWhiteMode;

        public CstWhiteLuminanceMode EditorInputWhiteMode
        {
            get => UseAutomaticInputColor ? CstWhiteLuminanceMode.Automatic : InputWhiteMode;
        }
        public CstWhiteLuminanceMode EditorOutputWhiteMode
        {
            get => UseTimelineOutput ? CstWhiteLuminanceMode.Automatic : OutputWhiteMode;
        }
        internal bool InputWhiteIsInherited => UseAutomaticInputColor || InputWhiteMode == CstWhiteLuminanceMode.Automatic;
        internal bool OutputWhiteIsInherited => UseTimelineOutput || OutputWhiteMode == CstWhiteLuminanceMode.Automatic;
        // 描画側は当該描画で固定したプロジェクトの白を、編集側は最新の観測済みプロジェクトの白を渡す。
        internal double? ResolveInputWhite(ColorEffectInput input, double? projectInputWhiteNits)
            => Planning.InputWhite(InputFacts(input, projectInputWhiteNits));

        internal double OutputWhiteNits => Planning.OutputWhiteNits;
        internal double OutputHlgPeakNits => Planning.OutputHlgPeakNits;
        internal double OutputHlgSystemGamma => Planning.OutputHlgSystemGamma;

        public double EditorOutputWhite
        {
            get => UseTimelineOutput ? TimelineOutputContext?.Working?.ReferenceWhiteNits ?? double.NaN : OutputWhiteIsInherited ? ObservedProjectContext?.SdrWhiteNits ?? double.NaN : OutputWhiteNits;
        }
        public double EditorOutputHlgPeak
        {
            get => UseTimelineOutput ? TimelineOutputContext?.Working?.HlgPeakNits ?? double.NaN : OutputHlgPeakNits;
        }
        public double EditorOutputHlgGamma
        {
            get => UseTimelineOutput ? TimelineOutputContext?.Working?.HlgSystemGamma ?? double.NaN : DisplayHlgGamma(false);
        }

        internal CstHlgGammaMode InputHlgGammaMode => Planning.InputHlgGammaMode;
        internal CstHlgGammaMode OutputHlgGammaMode => Planning.OutputHlgGammaMode;
        internal double EffectiveInputHlgGamma => InputHlgGammaMode == CstHlgGammaMode.Automatic
            ? HlgDisplayParameters.SystemGammaFromPeak(InputHlgPeakNits) : InputHlgSystemGamma;
        internal double EffectiveOutputHlgGamma => OutputHlgGammaMode == CstHlgGammaMode.Automatic
            ? HlgDisplayParameters.SystemGammaFromPeak(OutputHlgPeakNits) : OutputHlgSystemGamma;
        private double DisplayHlgGamma(bool source)
        {
            try
            {
                return source ? EffectiveInputHlgGamma : EffectiveOutputHlgGamma;
            }
            catch (ArgumentException) { return double.NaN; }
        }
        public bool ShowInputLinear => CstColorDefinitions.HasRole(EditorAxis(true, true), CstTransferRole.Linear);
        public bool ShowOutputLinear => CstColorDefinitions.HasRole(EditorAxis(false, true), CstTransferRole.Linear);
        public bool ShowInputReferenceWhite => ShowInputSdr && !ShowInputLinear;
        public bool ShowOutputReferenceWhite => ShowOutputSdr && !ShowOutputLinear;
        internal double InputLinearUnitNits => Planning.InputLinearUnitNits;
        internal double OutputLinearUnitNits => Planning.OutputLinearUnitNits;

        // 画面、API、JSON の読み込みが参照する手動値の範囲をまとめる。
        // 編集時は非有限値や確定前の入力で直前の値を保ち、確定した有限値は許容範囲に収める。
        internal static (double Minimum, double Maximum) NumericRange(string property) => property switch
        {
            nameof(SceneWhiteNits) => (1, 1000),
            nameof(InputWhiteNits) or nameof(OutputWhiteNits) => (1, 10000),
            nameof(InputLinearUnitNits) or nameof(OutputLinearUnitNits) or nameof(InputPqPeakNits) or nameof(ToneInputPeakNits) => (.001, 10000),
            nameof(InputHlgPeakNits) or nameof(OutputHlgPeakNits) => (10, 10000),
            nameof(InputHlgSystemGamma) or nameof(OutputHlgSystemGamma) => (.5, 2),
            nameof(SourceGamma) or nameof(DestinationGamma) => (1, 4),
            nameof(ToneExposure) => (-16, 16),
            nameof(ToneScale) => (1d / 65536, 65536),
            nameof(ToneChannelMixPercent) or nameof(ToneHighlightSaturation) => (0, 100),
            nameof(GamutCompressionStartPercent) => (0, 99),
            nameof(OutputPqPeakNits) or nameof(ToneOutputPeakNits) or nameof(ClippingLuminanceNits) or nameof(ToneKneeNits) => (0, 10000),
            _ => throw new ArgumentException("cst-numeric-property-unknown", nameof(property))
        };

        internal const double InheritedHlgPeakNits = 1000;
        internal const double InheritedHlgGamma = 1.2;
        public CstHlgGammaMode EditorInputHlgGammaMode
        {
            get => UseAutomaticInputColor ? CstHlgGammaMode.Automatic : InputHlgGammaMode;
        }
        public CstHlgGammaMode EditorOutputHlgGammaMode
        {
            get => UseTimelineOutput ? CstHlgGammaMode.Automatic : OutputHlgGammaMode;
        }

        public double EditorInputLinearUnitNits
        {
            get => UseAutomaticInputColor ? ObservedInput.Current?.ReferenceWhiteNits ?? double.NaN : InputLinearUnitNits;
        }
        public double EditorOutputLinearUnitNits
        {
            get => UseTimelineOutput ? TimelineOutputContext?.Working?.ReferenceWhiteNits ?? double.NaN : OutputLinearUnitNits;
        }
    }
}
