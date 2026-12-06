// 入出力の白、ピーク輝度、線形単位、HLG ガンマごとに、数値欄が参照する表示値と自動・手動の切り替え先を決める。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using Effect = YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorSpaceTransformVideoEffect;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    internal enum InputLuminanceKind
    {
        SceneWhite, White, HlgPeak, HlgGamma, PqPeak, OutputPqPeak,
        OutputWhite, OutputHlgPeak, OutputHlgGamma, InputLinear, OutputLinear,
    }

    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class InputLuminanceParameterAttribute(InputLuminanceKind kind) : CstNumberParameterAttribute
    {
        protected override CstNumberField Field => kind switch
        {
            InputLuminanceKind.SceneWhite => new(ColorSpaceTransformResources.SceneWhiteName, true,
                e => e.ShowInputScene, e => e.EditorSceneWhiteNits, WhiteMode(nameof(Effect.SceneWhiteMode))),
            InputLuminanceKind.White => new(ColorSpaceTransformResources.InputWhiteName, true,
                e => e.ShowInputReferenceWhite, e => e.EditorInputWhite, WhiteMode(nameof(Effect.InputWhiteMode))),
            InputLuminanceKind.OutputWhite => new(ColorSpaceTransformResources.ReferenceWhiteName, false,
                e => e.ShowOutputReferenceWhite, e => e.EditorOutputWhite, WhiteMode(nameof(Effect.OutputWhiteMode))),
            InputLuminanceKind.HlgPeak => new(ColorSpaceTransformResources.InputHlgPeakName, true,
                e => e.ShowInputHlg, e => e.EditorHlgPeak, OptionalValueProperty: nameof(Effect.InputHlgPeakNitsOverride)),
            InputLuminanceKind.OutputHlgPeak => new(ColorSpaceTransformResources.ReferencePeakName, false,
                e => e.ShowOutputHlg, e => e.EditorOutputHlgPeak, OptionalValueProperty: nameof(Effect.OutputHlgPeakNitsOverride)),
            InputLuminanceKind.HlgGamma => new(ColorSpaceTransformResources.InputHlgGammaName, true,
                e => e.ShowInputHlg, e => e.EditorHlgGamma, HlgMode(nameof(Effect.InputHlgGammaMode))),
            InputLuminanceKind.OutputHlgGamma => new(ColorSpaceTransformResources.HlgGammaModeName, false,
                e => e.ShowOutputHlg, e => e.EditorOutputHlgGamma, HlgMode(nameof(Effect.OutputHlgGammaMode))),
            InputLuminanceKind.PqPeak => new(ColorSpaceTransformResources.InputPqPeakName, true,
                e => e.ShowInputPq, e => e.EditorInputPqPeak,
                new(nameof(Effect.InputPqPeakSource), CstInputPeakSource.Metadata, CstInputPeakSource.Manual)),
            InputLuminanceKind.OutputPqPeak => new(ColorSpaceTransformResources.OutputPqPeakName, false,
                e => e.ShowOutputPq, e => e.EditorOutputPqPeak,
                new(nameof(Effect.OutputPqPeakSource), CstOutputPeakSource.Project, CstOutputPeakSource.Manual)),
            InputLuminanceKind.InputLinear => new(ColorSpaceTransformResources.ProcessingReferenceNitsName, true,
                e => e.ShowInputLinear, e => e.EditorInputLinearUnitNits, OptionalValueProperty: nameof(Effect.InputLinearUnitNitsOverride)),
            InputLuminanceKind.OutputLinear => new(ColorSpaceTransformResources.ProcessingReferenceNitsName, false,
                e => e.ShowOutputLinear, e => e.EditorOutputLinearUnitNits, OptionalValueProperty: nameof(Effect.OutputLinearUnitNitsOverride)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        private static CstNumberMode WhiteMode(string property)
            => new(property, CstWhiteLuminanceMode.Automatic, CstWhiteLuminanceMode.Manual);
        private static CstNumberMode HlgMode(string property)
            => new(property, CstHlgGammaMode.Automatic, CstHlgGammaMode.Manual);
    }
}
