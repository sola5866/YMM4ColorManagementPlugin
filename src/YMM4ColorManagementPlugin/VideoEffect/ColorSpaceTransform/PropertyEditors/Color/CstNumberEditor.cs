using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Views.Converters;
using CstEffect = YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.ColorSpaceTransformVideoEffect;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors.Color
{
    internal sealed record CstNumberMode(string Property, object Automatic, object Manual);

    internal sealed record CstNumberField(string Caption, bool Input, Func<CstEffect, bool> IsVisible,
        Func<CstEffect, double> Resolve, CstNumberMode? Mode = null, string? OptionalValueProperty = null);

    internal abstract class CstNumberParameterAttribute : PropertyEditorAttribute2
    {
        protected abstract CstNumberField Field
        {
            get;
        }

        public override FrameworkElement Create() => new CstNumberEditor();

        public override void SetBindings(FrameworkElement control, ItemProperty[] properties)
            => ((CstNumberEditor)control).Bind(Field, properties);

        public override void ClearBindings(FrameworkElement control) => ((CstNumberEditor)control).Clear();
    }

    internal sealed class CstNumberEditor : Grid, IPropertyEditorControl
    {
        private static readonly DependencyProperty ManualValueProperty =
            DependencyProperty.Register("ManualValue", typeof(object), typeof(CstNumberEditor));
        private static readonly DependencyProperty ModeValueProperty =
            DependencyProperty.Register("ModeValue", typeof(object), typeof(CstNumberEditor));

        private sealed record BoundField(CstNumberField Field, ItemProperty[] Targets, ItemProperty[] ModeTargets,
            (double Minimum, double Maximum) Range);

        private readonly TextBlock label;
        private readonly TextBox input;
        private readonly TextBlock hint;
        private readonly CstEditorAvailability availability = new();
        private BoundField? binding;
        private double? candidate;
        private string committedText = "";
        private bool presenting;
        private bool committing;
        private bool hasDraft;

        internal CstNumberEditor()
        {
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            ColumnDefinitions.Add(new ColumnDefinition());
            label = new TextBlock { TextWrapping = TextWrapping.NoWrap };
            input = new TextBox
            {
                MinHeight = 26,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsReadOnly = true,
                IsTabStop = false,
            };
            AutomationProperties.SetLabeledBy(input, label);
            hint = new TextBlock
            {
                IsHitTestVisible = false,
                VerticalAlignment = VerticalAlignment.Top,
                Visibility = Visibility.Collapsed,
            };
            hint.SetBinding(TextBlock.FontFamilyProperty, new Binding(nameof(TextBox.FontFamily)) { Source = input });
            hint.SetBinding(TextBlock.FontSizeProperty, new Binding(nameof(TextBox.FontSize)) { Source = input });
            hint.SetBinding(TextBlock.FontStyleProperty, new Binding(nameof(TextBox.FontStyle)) { Source = input });
            hint.SetBinding(TextBlock.FontWeightProperty, new Binding(nameof(TextBox.FontWeight)) { Source = input });
            hint.SetBinding(TextBlock.FontStretchProperty, new Binding(nameof(TextBox.FontStretch)) { Source = input });
            hint.SetResourceReference(TextBlock.ForegroundProperty, SystemColors.GrayTextBrushKey);
            var value = new Grid { ClipToBounds = true };
            value.Children.Add(input);
            value.Children.Add(hint);
            SetColumn(value, 1);
            Children.Add(EditorWithHint.CreateLabelHost(label));
            Children.Add(value);

            input.TextChanged += (_, _) =>
            {
                if (!presenting)
                {
                    hasDraft = input.Text != committedText;
                }

                ShowHint();
            };
            input.PreviewKeyDown += HandleKey;
            input.LostKeyboardFocus += (_, _) => CommitDraft();
            input.LayoutUpdated += (_, _) => AlignHint();
        }

        public event EventHandler? BeginEdit;
        public event EventHandler? EndEdit;
        public void SetFocus() => input.Focus();

        internal void Bind(CstNumberField field, ItemProperty[] properties)
        {
            Clear();
            if (properties.Length == 0)
            {
                return;
            }

            // YMM4 は同じ属性型の欄を再利用する。表示と書き込みを今回の項目にそろえる。
            string propertyName = properties[0].PropertyInfo.Name;
            var range = CstEffect.NumericRange(propertyName);
            var modeTargets = field.Mode is { } mode ? CstEditorAvailability.Project(properties, mode.Property) : [];
            var editableValues = field.OptionalValueProperty is { } optional
                ? CstEditorAvailability.Project(properties, optional)
                : properties;
            try
            {
                BindWriter(ManualValueProperty, editableValues);
                if (modeTargets.Length != 0)
                {
                    BindWriter(ModeValueProperty, modeTargets);
                }

                binding = new(field, editableValues, modeTargets, range);
                label.Text = field.Caption;
                input.Name = propertyName + "Input";
                AutomationProperties.SetName(input, field.Caption);
                availability.Bind(this, properties, _ => true, Present);
            }
            catch
            {
                Clear();
                throw;
            }
        }

        private void BindWriter(DependencyProperty property, ItemProperty[] items)
        {
            var valueBinding = ItemPropertiesBinding.Create2(items);
            valueBinding.Mode = BindingMode.TwoWay;
            valueBinding.UpdateSourceTrigger = UpdateSourceTrigger.Explicit;
            SetBinding(property, valueBinding);
        }

        internal void Clear()
        {
            binding = null;
            availability.Clear(this);
            BindingOperations.ClearBinding(this, ManualValueProperty);
            BindingOperations.ClearBinding(this, ModeValueProperty);
            Name = "";
            AutomationProperties.SetName(this, "");
            label.Text = "";
            input.Name = "";
            AutomationProperties.SetName(input, "");
            input.IsReadOnly = true;
            input.IsTabStop = false;
            candidate = null;
            SetCommittedText("");
            ShowHint();
        }

        private enum ValueKind
        {
            Manual, Automatic, Inherited
        }

        private static bool Inherits(CstNumberField field, CstEffect effect) => effect.HasCstStandardObservation() ||
            (field.Input ? effect.UseAutomaticInputColor : effect.UseTimelineOutput);

        private static bool CanEdit(BoundField current) => current.Targets.All(item =>
            item.Item is CstEffect effect && !Inherits(current.Field, effect) && current.Field.IsVisible(effect));

        private static (ValueKind Kind, double Value) Read(BoundField current, ItemProperty item, int index)
        {
            var field = current.Field;
            var effect = (CstEffect)item.Item;
            if (Inherits(field, effect))
            {
                return (ValueKind.Inherited, field.Resolve(effect));
            }

            if (field.Mode is { } mode && Equals(current.ModeTargets[index].GetValue<object>(), mode.Automatic))
            {
                return (ValueKind.Automatic, field.Resolve(effect));
            }

            if (field.OptionalValueProperty is not null && item.GetValue<object>() is null)
            {
                return (ValueKind.Automatic, field.Resolve(effect));
            }

            return (ValueKind.Manual, item.GetValue<double>());
        }

        private void Present()
        {
            if (committing || binding is not { } current)
            {
                return;
            }

            var values = current.Targets.Select((item, index) => Read(current, item, index)).Distinct().ToArray();
            var shared = values.Length == 1 && double.IsFinite(values[0].Value) ? values[0] : ((ValueKind Kind, double Value)?)null;
            input.IsReadOnly = !CanEdit(current);
            input.IsTabStop = !input.IsReadOnly;
            candidate = shared is { Kind: ValueKind.Automatic } automatic ? automatic.Value : null;
            if (!hasDraft || input.IsReadOnly)
            {
                SetCommittedText(shared is { Kind: not ValueKind.Automatic } shown
                    ? shown.Value.ToString(shown.Kind == ValueKind.Manual ? "G" : "G6", CultureInfo.CurrentCulture)
                    : "");
            }
            ShowHint();
        }

        private void SetCommittedText(string text)
        {
            committedText = text;
            presenting = true;
            try
            {
                if (input.Text != text)
                {
                    input.Text = text;
                }
            }
            finally
            {
                presenting = false;
            }
            hasDraft = false;
        }

        private void ShowHint()
        {
            bool visible = candidate.HasValue && input.Text.Length == 0 && !input.IsReadOnly;
            hint.Text = visible ? candidate!.Value.ToString("G6", CultureInfo.CurrentCulture) : "";
            hint.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AlignHint()
        {
            if (hint.Visibility != Visibility.Visible)
            {
                return;
            }

            // 入力位置を TextBox のレイアウトから取得し、YMM4 のテーマと表示倍率に追従する。
            var textOrigin = input.GetRectFromCharacterIndex(0);
            if (!textOrigin.IsEmpty)
            {
                var margin = new Thickness(textOrigin.X, textOrigin.Y, 0, 0);
                if (hint.Margin != margin)
                {
                    hint.Margin = margin;
                }
            }
        }

        private static bool InRange(BoundField current, double value) =>
            double.IsFinite(value) && value >= current.Range.Minimum && value <= current.Range.Maximum;

        private void HandleKey(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Enter && !input.IsReadOnly)
            {
                CommitDraft();
                args.Handled = true;
            }
            else if (args.Key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None && input.Text.Length == 0
                && binding is { } current && candidate is double value && InRange(current, value) && CanEdit(current))
            {
                Commit(current, value);
                input.CaretIndex = input.Text.Length;
                args.Handled = true;
            }
        }

        private void CommitDraft()
        {
            if (!hasDraft || binding is not { } current)
            {
                return;
            }

            if (CanEdit(current))
            {
                string text = input.Text;
                if (string.IsNullOrWhiteSpace(text) && (current.Field.Mode is not null || current.Field.OptionalValueProperty is not null))
                {
                    Commit(current, null);
                    return;
                }
                if ((double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                    || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) && InRange(current, value))
                {
                    Commit(current, value);
                    return;
                }
            }
            hasDraft = false;
            Present();
        }

        private void Commit(BoundField current, double? value)
        {
            if (committing)
            {
                return;
            }

            committing = true;
            try
            {
                BeginEdit?.Invoke(this, EventArgs.Empty);
                try
                {
                    if (!ReferenceEquals(binding, current) || !CanEdit(current))
                    {
                        return;
                    }

                    // 手動値とモードの変更は、YMM4 の一つの undo 記録にまとめる。
                    // 自動に戻す場合は、次の手動切り替えに備えて保存済みの手動値を保持する。
                    if (current.Field.OptionalValueProperty is not null)
                    {
                        Write(ManualValueProperty, value);
                    }
                    else if (value is double manual)
                    {
                        Write(ManualValueProperty, manual);
                    }

                    if (ReferenceEquals(binding, current) && current.Field.Mode is { } mode)
                    {
                        Write(ModeValueProperty, value.HasValue ? mode.Manual : mode.Automatic);
                    }
                }
                finally
                {
                    EndEdit?.Invoke(this, EventArgs.Empty);
                }
            }
            finally
            {
                committing = false;
                hasDraft = false;
                Present();
            }
        }

        private void Write(DependencyProperty property, object? value)
        {
            SetCurrentValue(property, value);
            GetBindingExpression(property)?.UpdateSource();
        }
    }
}
