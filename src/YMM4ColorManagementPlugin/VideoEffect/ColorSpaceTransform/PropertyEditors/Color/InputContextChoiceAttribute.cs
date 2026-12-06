// 入力色を自動解釈するか明示するかを YMM4 標準の複数選択編集につなぐ。標準経路では切り替えを無効にする。
using System.Windows;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Views.Converters;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class InputContextChoiceAttribute : PropertyEditorAttribute2
    {
        private readonly CstEditorAvailability availability = new();
        public override FrameworkElement Create() => new ToggleSlider();

        public override void SetBindings(FrameworkElement control, ItemProperty[] properties)
        {
            ClearBindings(control);
            if (control is not ToggleSlider toggle || properties.Length == 0)
            {
                return;
            }

            var projected = CstEditorAvailability.Project(properties, nameof(ColorSpaceTransformVideoEffect.EditorAutomaticInputColor));
            toggle.SetBinding(ToggleSlider.ValueProperty, ItemPropertiesBinding.Create2(projected));
            availability.Bind(toggle, properties, effect => !effect.HasCstStandardObservation());
        }

        public override void ClearBindings(FrameworkElement control)
        {
            availability.Clear(control);
            BindingOperations.ClearBinding(control, ToggleSlider.ValueProperty);
        }
    }
}
