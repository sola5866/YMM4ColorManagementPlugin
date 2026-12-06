using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;
using YukkuriMovieMaker.Views.Converters;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors
{
    internal sealed class CstEditorAvailability
    {
        private readonly Dictionary<FrameworkElement, (ColorSpaceTransformVideoEffect[] Effects, PropertyChangedEventHandler Handler, object Token)> subscriptions = [];

        // 値の書き戻しには、編集可否の判定を伴う YMM4 標準の複数選択編集を使う。
        internal void BindToggle<T>(ToggleSlider control, ItemProperty[] properties, string projection,
            T on, T off, Func<ColorSpaceTransformVideoEffect, bool> enabled) where T : struct, Enum
        {
            var effects = properties.Select(p => p.Item).OfType<ColorSpaceTransformVideoEffect>().ToArray();
            var binding = ItemPropertiesBinding.Create2(Project(properties, projection));
            binding.Converter = new ToggleModeConverter<T>(binding.Converter, on, off, () => effects.All(enabled));
            control.SetBinding(ToggleSlider.ValueProperty, binding);
            Bind(control, properties, enabled, () => control.GetBindingExpression(ToggleSlider.ValueProperty)?.UpdateTarget());
        }


        private sealed class ToggleModeConverter<T>(IValueConverter writer, T on, T off, Func<bool> enabled) : IValueConverter where T : struct, Enum
        {
            public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
                => value is T mode && EqualityComparer<T>.Default.Equals(mode, on);
            public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
                => value is bool selected && enabled()
                    ? writer.ConvertBack(selected ? on : off, targetType, parameter, culture) : Binding.DoNothing;
        }

        internal static void SetToggleLabel(ToggleSlider toggle, string label)
        {
            System.Windows.Automation.AutomationProperties.SetName(toggle, label);
            void Update()
            {
                toggle.ApplyTemplate();
                SetChild(toggle);
            }
            void SetChild(DependencyObject parent)
            {
                for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
                {
                    var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                    if (child is System.Windows.Controls.Primitives.ToggleButton button)
                    {
                        System.Windows.Automation.AutomationProperties.SetName(button, label);
                    }

                    SetChild(child);
                }
            }
            Update();
        }

        internal static ItemProperty[] Project(ItemProperty[] properties, string name)
        {
            InitializeEffects(properties);
            var cache = new PropertiesCache();
            return properties.Select(p => new ItemProperty(p.Item, p.PropertyOwner,
                p.PropertyOwner.GetType().GetProperty(name)!, cache)).ToArray();
        }

        internal void Bind(FrameworkElement control, ItemProperty[] properties, Func<ColorSpaceTransformVideoEffect, bool> enabled, Action? refresh = null, string[]? relevantProperties = null)
        {
            Clear(control);
            var effects = properties.Select(p => MappingBody(p.Item)).OfType<ColorSpaceTransformVideoEffect>().Distinct().ToArray();
            if (effects.Length == 0)
            {
                return;
            }

            var token = new object();
            var queued = 0;
            void Update()
            {
                if (!control.Dispatcher.CheckAccess())
                {
                    if (Interlocked.Exchange(ref queued, 1) == 0)
                    {
                        _ = control.Dispatcher.BeginInvoke((Action)(() => { Volatile.Write(ref queued, 0); Update(); }));
                    }

                    return;
                }
                if (!subscriptions.TryGetValue(control, out var current) || !ReferenceEquals(current.Token, token))
                {
                    return;
                }

                control.IsEnabled = effects.All(enabled);
                refresh?.Invoke();
            }
            PropertyChangedEventHandler handler = (_, args) =>
            {
                if (relevantProperties is null || string.IsNullOrEmpty(args.PropertyName) || relevantProperties.Contains(args.PropertyName))
                {
                    Update();
                }
            };
            subscriptions[control] = (effects, handler, token);
            foreach (var effect in effects)
            {
                effect.PropertyChanged += handler;
            }

            InitializeControl(control, properties);
            Update();
        }

        internal static void InitializeControl(FrameworkElement control, ItemProperty[] properties)
        {
            InitializeEffects(properties);
            control.Name = properties[0].PropertyInfo.Name + "Editor";
            var label = properties[0].PropertyInfo.GetCustomAttributes(typeof(DisplayAttribute), true).OfType<DisplayAttribute>().FirstOrDefault()?.GetName();
            var caption = System.Windows.Automation.AutomationProperties.GetLabeledBy(control) as TextBlock;
            System.Windows.Automation.AutomationProperties.SetName(control, label ?? caption?.Text ?? properties[0].PropertyInfo.Name);
        }

        private static void InitializeEffects(ItemProperty[] properties)
        {
            foreach (var effect in properties.Select(property => MappingBody(property.Item)).OfType<ColorSpaceTransformVideoEffect>().Distinct())
            {
                effect.InitializeEditorAvailability();
            }
        }

        internal static ColorSpaceTransformVideoEffect? MappingBody(object? item)
            => item as ColorSpaceTransformVideoEffect ?? (item as IMappingVideoEffect)?.Mapping;

        internal void Clear(FrameworkElement control)
        {
            if (subscriptions.Remove(control, out var subscription))
            {
                foreach (var effect in subscription.Effects)
                {
                    effect.PropertyChanged -= subscription.Handler;
                }
            }

            control.ClearValue(UIElement.IsEnabledProperty);
        }
    }
}
