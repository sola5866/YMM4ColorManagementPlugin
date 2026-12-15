using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Color;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Views.Converters;

using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Localization;
using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.Settings.Serialization;

using YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    internal enum ColorPresetEditorKind
    {
        Gamut,
        Transfer,
    }

    internal sealed record ColorPresetOption(string Id, string DisplayName, bool IsSelectable)
    {
        public string SearchText => IsSelectable ? DisplayName : string.Empty;
        public override string ToString() => DisplayName;
    }

    [AttributeUsage(AttributeTargets.Property)]
    internal sealed class ColorPresetComboBoxAttribute(ColorPresetEditorKind kind) : PropertyEditorAttribute2
    {
        private readonly CstEditorAvailability availability = new();
        public override FrameworkElement Create() => new PresetComboBox
        {
            Focusable = true,
            DisplayMemberPath = nameof(ColorPresetOption.DisplayName),
        };

        private sealed class PresetComboBox : CommonComboBox
        {
            private DataTemplate? itemTemplate;

            public override void OnApplyTemplate()
            {
                base.OnApplyTemplate();
                if (GetTemplateChild("PART_ComboBox") is ComboBox selector)
                {
                    // WPF の文字検索では IsEnabled を見ずに一致する項目へ移動する。
                    TextSearch.SetTextPath(selector, "Tag." + nameof(ColorPresetOption.SearchText));
                    itemTemplate = selector.ItemTemplate;
                    if (ItemsSource is ComboBoxItem[] rows)
                    {
                        SetOptions(rows.Select(row => (ColorPresetOption)row.Tag));
                        RefreshSelection();
                    }
                }
            }

            internal void RefreshSelection()
            {
                var selector = GetTemplateChild("PART_ComboBox") as ComboBox;
                // 候補が入れ替わる際に内側の選択が解除される。候補を確定してから設定の値を選び直す。
                selector?.GetBindingExpression(ItemsControl.ItemsSourceProperty)?.UpdateTarget();
                GetBindingExpression(ValueProperty)?.UpdateTarget();
                selector?.GetBindingExpression(ComboBox.SelectedValueProperty)?.UpdateTarget();
            }

            internal void SetOptions(IEnumerable<ColorPresetOption> options)
            {
                // 自前の行には WPF が ItemTemplate を適用しない。YMM4 標準の表示を行にも渡す。
                ItemsSource = options.Select(option => new ComboBoxItem
                {
                    Content = option,
                    ContentTemplate = itemTemplate,
                    Tag = option,
                    IsEnabled = option.IsSelectable,
                }).ToArray();
            }
        }

        public override void SetBindings(FrameworkElement control, ItemProperty[] itemProperties)
        {
            if (control is not PresetComboBox combo || itemProperties.Length == 0)
            {
                return;
            }

            ClearBindings(control);
            combo.SelectedValuePath = "Tag." + nameof(ColorPresetOption.Id);
            var effects = itemProperties.Select(p => p.Item).OfType<ColorSpaceTransformVideoEffect>().Distinct().ToArray();
            var source = itemProperties[0].PropertyInfo.Name.StartsWith("Source", StringComparison.Ordinal);
            var transfer = kind == ColorPresetEditorKind.Transfer;
            var candidates = transfer ? CstColorDefinitions.Transfers : CstColorDefinitions.Gamuts;
            string[]? previousDisplay = null;
            IReadOnlyList<ColorPresetOption> previousOptions = [];
            void Refresh()
            {
                var displayed = effects.Select(effect => effect.EditorAxis(source, transfer)).Distinct().ToArray();
                if (HasMixedIcc(effects, source, displayed))
                {
                    displayed = ["mixed"];
                }

                var names = displayed.ToDictionary(id => id, id => effects.Select(effect => effect.TimelineAxisDisplayName(source, transfer, id)).FirstOrDefault(value => value is not null));
                var visible = candidates.Where(axis => axis.Selectable && (source ? axis.Input : axis.Output))
                    .Select(axis => new ColorPresetOption(axis.Id, ColorSpaceTransformVideoEffect.PresetDisplayName(axis.Id),
                        effects.All(effect => !IsManual(effect, source) || IsAllowed(effect, source, transfer, axis.Id))))
                    .ToList();
                foreach (var id in displayed.Where(id => !visible.Any(option => option.Id.Equals(id, StringComparison.OrdinalIgnoreCase))))
                {
                    visible.Add(new(id, names[id] ?? CstColorDefinitions.DisplayName(id) ?? (id switch
                    {
                        "unavailable" => ColorSpaceTransformResources.InheritedValueUnavailable,
                        "mixed" => ColorSpaceTransformResources.MixedInheritedValue,
                        "icc" => "ICC",
                        _ => string.Format(ColorSpaceTransformResources.NotFoundFormat, id),
                    }), IsSelectable: false));
                }
                // フレーム到着時に候補 ID の順と内容が同じなら、開いている ComboBox の項目コンテナーを保持する。
                var optionsChanged = !previousOptions.SequenceEqual(visible);
                if (!optionsChanged && previousDisplay is not null && previousDisplay.SequenceEqual(displayed))
                {
                    return;
                }

                previousDisplay = displayed;
                if (optionsChanged)
                {
                    previousOptions = visible;
                    // 行自体を無効にし、パネルを閉じた状態の矢印キーでも選択されないようにする。
                    combo.SetOptions(visible);
                }

                combo.RefreshSelection();
            }
            var binding = ItemPropertiesBinding.Create2(itemProperties);
            binding.Converter = new AxisDisplayConverter(binding.Converter, effects, source, transfer);
            combo.ItemsSource = Array.Empty<ComboBoxItem>();
            combo.SetBinding(CommonComboBox.ValueProperty, binding);
            availability.Bind(combo, itemProperties, effect => IsManual(effect, source), Refresh,
                [nameof(ColorSpaceTransformVideoEffect.InputInformation),
                 source ? nameof(ColorSpaceTransformVideoEffect.UseAutomaticInputColor) : nameof(ColorSpaceTransformVideoEffect.UseTimelineOutput),
                 source ? nameof(ColorSpaceTransformVideoEffect.SourceGamutId) : nameof(ColorSpaceTransformVideoEffect.DestinationGamutId),
                 source ? nameof(ColorSpaceTransformVideoEffect.SourceTransferId) : nameof(ColorSpaceTransformVideoEffect.DestinationTransferId)]);
        }

        public override void ClearBindings(FrameworkElement control)
        {
            availability.Clear(control);
            if (control is not CommonComboBox combo)
            {
                return;
            }

            BindingOperations.ClearBinding(combo, CommonComboBox.ValueProperty);
            combo.ItemsSource = null;
            combo.SelectedValuePath = null;
        }

        private static bool HasMixedIcc(ColorSpaceTransformVideoEffect[] effects, bool source, string[] axes)
            => source && (axes.Contains("mixed") || axes.Contains("icc") && (axes.Length > 1
                || effects.Select(effect => effect.SourceIccProfile).Distinct().Skip(1).Any()));

        private static bool IsManual(ColorSpaceTransformVideoEffect effect, bool source)
            => source ? !effect.EditorAutomaticInputColor : effect.EditorOutputTarget == CstOutputTarget.Explicit;

        private static bool IsAllowed(ColorSpaceTransformVideoEffect effect, bool source, bool transfer, string id)
        {
            var gamut = source ? effect.SourceGamutId : effect.DestinationGamutId;
            var curve = source ? effect.SourceTransferId : effect.DestinationTransferId;
            return CstColorDefinitions.IsAllowed(transfer ? gamut : id, transfer ? id : curve, input: source);
        }

        // 継承値の表示だけを変換する。書き戻しには YMM4 標準の複数選択編集と元に戻す処理を使う。
        private sealed class AxisDisplayConverter(IValueConverter writer, ColorSpaceTransformVideoEffect[] effects, bool source, bool transfer) : IValueConverter
        {
            public object? Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
            {
                var values = effects.Select(effect => effect.EditorAxis(source, transfer)).Distinct().ToArray();
                return HasMixedIcc(effects, source, values) ? "mixed" : values.Length == 1 ? values[0] : null;
            }
            public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
                => value is not string id || effects.Any(effect => !IsManual(effect, source) || !IsAllowed(effect, source, transfer, id))
                    ? Binding.DoNothing : writer.ConvertBack(value, targetType, parameter, culture);
        }
    }
}
