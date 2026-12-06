// 入出力に応じたガンマの表示値を選び、該当する伝達関数のときに編集欄を出す。
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using Effect = YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorSpaceTransformVideoEffect;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class GammaParameterAttribute(bool isSource) : CstNumberParameterAttribute
    {
        protected override CstNumberField Field => isSource
            ? new(ColorSpaceTransformResources.InputGammaName, true, e => e.ShowSourceGamma, e => e.EditorSourceGamma,
                OptionalValueProperty: nameof(Effect.SourceGammaOverride))
            : new(ColorSpaceTransformResources.OutputGammaName, false, e => e.ShowDestinationGamma, e => e.EditorDestinationGamma,
                OptionalValueProperty: nameof(Effect.DestinationGammaOverride));
    }
}
