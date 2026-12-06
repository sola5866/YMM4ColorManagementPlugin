// タイムラインカラースペースに出すか出力色を明示するかを切り替え、標準経路では設定の編集を無効にする。
using System.Windows;
using System.Windows.Data;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class OutputTargetChoiceAttribute : PropertyEditorAttribute2
    {
        private readonly CstEditorAvailability availability = new();

        public override FrameworkElement Create() => new EditorWithHint();

        public override void SetBindings(FrameworkElement control, ItemProperty[] properties)
        {
            ClearBindings(control);
            if (control is not EditorWithHint wrapper || properties.Length == 0)
            {
                return;
            }

            availability.BindToggle(wrapper.Editor, properties, nameof(ColorSpaceTransformVideoEffect.EditorOutputTarget),
                CstOutputTarget.Timeline, CstOutputTarget.Explicit, effect => !effect.HasCstStandardObservation());
            wrapper.SetCaption(ColorSpaceTransformResources.OutputToTimeline);
            wrapper.Name = "OutputTargetEditor";
        }

        public override void ClearBindings(FrameworkElement control)
        {
            if (control is not EditorWithHint wrapper)
            {
                return;
            }

            availability.Clear(wrapper.Editor);
            BindingOperations.ClearBinding(wrapper.Editor, ToggleSlider.ValueProperty);
            wrapper.SetCaption("");
        }
    }
}
