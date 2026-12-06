using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Projection;
using YMM4ColorManagementPlugin.PluginApi.Effects;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Newtonsoft.Json;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.ItemEditor.CustomVisibilityAttributes;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.Observations
{
    internal sealed partial class CstManagedState
    {
        internal CstPlanningEndpoint Planning => model.Snapshot.Plan;

        internal void RequireCommonTransform(bool available) => model.RequireCommonTransform(available);

        internal CstInputFacts InputFacts(ManagedInputInterpretation input, double? projectInputWhiteNits,
            bool describeTransfer = false)
            => (describeTransfer ? DescribeKnownInput(input).Transfer : null, input.CurrentSemantics?.ReferenceWhiteNits,
                input.CurrentSemantics?.NominalPeakNits, input.CurrentEncoding?.Parameters.HlgPeakNits, input.ReferencePeakNits,
                input.EffectSdrWhiteNits, projectInputWhiteNits);

        internal double ResolveAutomaticInputPeak(ManagedInputInterpretation input, ManagedEffectProcessingSemantics? processing = null,
            string? processingTransfer = null, double? projectInputWhiteNits = null)
        {
            var plan = Planning;
            var facts = InputFacts(input, projectInputWhiteNits, describeTransfer: plan.InheritInput);
            return plan.InputPeak(facts, plan.PlaceScene(facts.ReferenceWhiteNits, projectInputWhiteNits));
        }

        internal bool MobiusAutomatic => model.MobiusAutomatic;
        internal bool RgbClipAutomatic => model.RgbClipAutomatic;

        internal CstInputPeakSource InputPqPeakSource => model.InputPqPeakSource;
        internal CstOutputPeakSource OutputPqPeakSource => model.OutputPqPeakSource;
        public CstInputPeakSource EditorInputPeakSource
        {
            get => UseAutomaticInputColor ? CstInputPeakSource.Metadata : InputPqPeakSource;
        }
        public CstOutputPeakSource EditorOutputPeakSource
        {
            get => UseTimelineOutput ? CstOutputPeakSource.Project : OutputPqPeakSource;
        }

        public bool ShowOutputSdr => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(false, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.ReferenceWhite);
        public bool ShowOutputHlg => UseTimelineOutput ? TimelineOutputContext?.WorkingEncoding?.Parameters.HlgPeakNits is not null : YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(false, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Hlg);

        internal CstWhiteLuminanceMode InputWhiteMode => model.InputWhiteMode;
        internal CstWhiteLuminanceMode OutputWhiteMode => model.OutputWhiteMode;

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
        internal double? ResolveInputWhite(ManagedInputInterpretation input, double? projectInputWhiteNits)
            => Planning.InputWhite(InputFacts(input, projectInputWhiteNits));

        internal double OutputWhiteNits => model.OutputWhiteNits;
        internal double OutputHlgPeakNits => model.OutputHlgPeakNits;
        internal double OutputHlgSystemGamma => model.OutputHlgSystemGamma;

        public double EditorOutputWhite
        {
            get => UseTimelineOutput ? TimelineOutputContext?.WorkingSemantics?.ReferenceWhiteNits ?? double.NaN : OutputWhiteIsInherited ? ObservedProjectContext?.SdrWhiteNits ?? double.NaN : OutputWhiteNits;
        }
        public double EditorOutputHlgPeak
        {
            get => UseTimelineOutput ? TimelineOutputContext?.WorkingEncoding?.Parameters.HlgPeakNits ?? double.NaN : OutputHlgPeakNits;
        }
        public double EditorOutputHlgGamma
        {
            get => UseTimelineOutput ? TimelineOutputContext?.WorkingEncoding?.Parameters.HlgSystemGamma ?? double.NaN : DisplayHlgGamma(false);
        }

        internal CstHlgGammaMode InputHlgGammaMode => model.InputHlgGammaMode;
        internal CstHlgGammaMode OutputHlgGammaMode => model.OutputHlgGammaMode;
        internal double EffectiveInputHlgGamma => InputHlgGammaMode == CstHlgGammaMode.Automatic
            ? YMM4ColorManagementPlugin.ColorModel.Mathematics.HlgDisplayParameters.SystemGammaFromPeak(InputHlgPeakNits) : InputHlgSystemGamma;
        internal double EffectiveOutputHlgGamma => OutputHlgGammaMode == CstHlgGammaMode.Automatic
            ? YMM4ColorManagementPlugin.ColorModel.Mathematics.HlgDisplayParameters.SystemGammaFromPeak(OutputHlgPeakNits) : OutputHlgSystemGamma;
        private double DisplayHlgGamma(bool source)
        {
            try
            {
                return source ? EffectiveInputHlgGamma : EffectiveOutputHlgGamma;
            }
            catch (ArgumentException) { return double.NaN; }
        }
        public bool ShowInputLinear => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(true, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Linear);
        public bool ShowOutputLinear => YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstColorDefinitions.HasRole(EditorAxis(false, true), YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorManagement.Adapter.ColorSettings.CstTransferRole.Linear);
        public bool ShowInputReferenceWhite => ShowInputSdr && !ShowInputLinear;
        public bool ShowOutputReferenceWhite => ShowOutputSdr && !ShowOutputLinear;
        internal double InputLinearUnitNits => model.InputLinearUnitNits;
        internal double OutputLinearUnitNits => model.OutputLinearUnitNits;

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
            get => UseAutomaticInputColor ? ObservedInput.CurrentSemantics?.ReferenceWhiteNits ?? double.NaN : InputLinearUnitNits;
        }
        public double EditorOutputLinearUnitNits
        {
            get => UseTimelineOutput ? TimelineOutputContext?.WorkingSemantics?.ReferenceWhiteNits ?? double.NaN : OutputLinearUnitNits;
        }
    }
}
