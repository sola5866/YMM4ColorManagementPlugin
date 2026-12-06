using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Views.Converters;
using CstEffect = YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorSpaceTransformVideoEffect;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.ToneMapping
{
    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class ToneParameterAttribute(string format, string unit, double minimum, double maximum)
        : TextBoxSliderAttribute(format, unit, minimum, maximum)
    {
        private readonly CstEditorAvailability availability = new();

        public override FrameworkElement Create() => new ToneEditor(new TextBoxSlider());

        public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
        {
            var editor = (ToneEditor)control;
            ClearBindings(editor);
            if (itemProperties.Length == 0)
            {
                return;
            }

            // レンジ・単位・刻みは作成時の属性ではなく、今回の項目から決める。
            var property = itemProperties[0].PropertyInfo;
            var name = property.Name;
            var range = CstEffect.NumericRange(name);
            var values = CstEditorAvailability.Project(itemProperties, ProjectedPropertyName(name));
            var effects = itemProperties.Select(item => CstEditorAvailability.MappingBody(item.Item)!).Distinct().ToArray();
            var slider = editor.Numeric;
            slider.Name = name + "Editor";
            AutomationProperties.SetName(slider, property.GetCustomAttributes(typeof(DisplayAttribute), true)
                .OfType<DisplayAttribute>().Single().GetName());
            slider.Unit = UnitText;
            slider.Delta = Delta;
            slider.Delay = Delay;
            slider.DefaultValue = property.GetCustomAttributes(typeof(DefaultValueAttribute), true)
                .OfType<DefaultValueAttribute>().FirstOrDefault()?.Value is double reset ? reset
                : name is nameof(CstEffect.ClippingLuminanceNits) or nameof(CstEffect.ToneHighlightSaturation) ? 100 : 0;

            // 表示と書き込みの両方を、同じ投影プロパティに接続する。
            availability.Bind(editor, itemProperties, _ => true, RefreshEditor);
            slider.SetBinding(TextBoxSlider.ValueProperty, ItemPropertiesBinding.Create2(values));

            void RefreshEditor()
            {
                slider.IsEnabled = effects.All(effect => effect.EnableToneMapping && !effect.AutomaticTone
                    && (effect.ToneMapping == ColorSpaceTransformToneMappingMode.Mobius
                        || effect.RgbClipTone && name == nameof(CstEffect.ClippingLuminanceNits)));

                var shown = values.Select(value => value.GetValue<double>()).ToArray();
                var finite = shown.Where(double.IsFinite).ToArray();
                // 自動値は手動編集の範囲を超える場合も表示する。
                slider.DefaultMin = !slider.IsEnabled && finite.Length > 0 ? Math.Min(range.Minimum, finite.Min()) : range.Minimum;
                slider.DefaultMax = !slider.IsEnabled && finite.Length > 0 ? Math.Max(range.Maximum, finite.Max()) : range.Maximum;
                slider.Min = slider.IsEnabled ? range.Minimum : -double.MaxValue;
                slider.Max = slider.IsEnabled ? range.Maximum : double.MaxValue;
                var magnitude = Math.Abs(shown[0]);
                slider.StringFormat = magnitude >= 1e6 || magnitude is > 0 and < 0.001 ? "G6" : StringFormat;

                var unavailable = finite.Length != shown.Length;
                slider.Visibility = unavailable ? Visibility.Collapsed : Visibility.Visible;
                // 手法全体の警告はピーク輝度欄に一度表示する。
                var status = name is nameof(CstEffect.ToneInputPeakNits) or nameof(CstEffect.ClippingLuminanceNits)
                    ? string.Join(Environment.NewLine, effects.Select(effect => effect.ToneValidationStatus)
                        .Where(value => value.Length != 0).Distinct())
                    : "";
                editor.SetStatus(status.Length != 0 ? status : unavailable ? ColorSpaceTransformResources.ValueUnavailable : "");
                slider.GetBindingExpression(TextBoxSlider.ValueProperty)?.UpdateTarget();
            }
        }

        private static string ProjectedPropertyName(string propertyName)
        {
            return propertyName switch
            {
                nameof(CstEffect.ToneInputPeakNits) => nameof(CstEffect.EditorToneInputPeak),
                nameof(CstEffect.ToneOutputPeakNits) => nameof(CstEffect.EditorToneOutputPeak),
                nameof(CstEffect.ClippingLuminanceNits) => nameof(CstEffect.EditorClippingLuminance),
                nameof(CstEffect.ToneKneeNits) => nameof(CstEffect.EditorToneKnee),
                nameof(CstEffect.ToneExposure) => nameof(CstEffect.EditorToneExposure),
                nameof(CstEffect.ToneHighlightSaturation) => nameof(CstEffect.EditorToneSaturation),
                _ => propertyName,
            };
        }

        public override void ClearBindings(FrameworkElement control)
        {
            var editor = (ToneEditor)control;
            availability.Clear(editor);
            base.ClearBindings(editor.Numeric);
            editor.Numeric.Name = "";
            AutomationProperties.SetName(editor.Numeric, "");
            editor.SetStatus("");
        }

        private sealed class ToneEditor : StackPanel, IPropertyEditorControl
        {
            private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };

            internal ToneEditor(TextBoxSlider numeric)
            {
                Numeric = numeric;
                Children.Add(numeric);
                Children.Add(status);
                numeric.BeginEdit += (_, args) => BeginEdit?.Invoke(this, args);
                numeric.EndEdit += (_, args) => EndEdit?.Invoke(this, args);
            }

            internal TextBoxSlider Numeric
            {
                get;
            }

            internal void SetStatus(string text)
            {
                status.Text = text;
                status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            }

            public event EventHandler? BeginEdit;
            public event EventHandler? EndEdit;
            public void SetFocus() => ((IPropertyEditorControl)Numeric).SetFocus();
        }
    }
}
