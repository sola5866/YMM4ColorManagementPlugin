using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Automation;
using System.ComponentModel;
using YMM4ColorManagementPlugin.Preview.ColorManagement;
using YukkuriMovieMaker.Controls;

namespace YMM4ColorManagementPlugin.Preview.ColorManagement.Settings
{
    public partial class PreviewSettingsView : UserControl
    {
        private readonly DispatcherTimer statusTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private TextBox? peakTextBox;
        private DependencyPropertyDescriptor? peakErrorDescriptor;
        private DependencyPropertyDescriptor? sliderErrorDescriptor;

        public PreviewSettingsView()
        {
            InitializeComponent();
            AlgorithmComboBox.ItemsSource = PreviewSettingsViewModel.AlgorithmOptions;
            statusTimer.Tick += StatusTimer_Tick;
            Loaded += View_Loaded;
            Unloaded += View_Unloaded;
        }

        private void View_Loaded(object sender, RoutedEventArgs e)
        {
            DisplayPeakSlider.ApplyTemplate();
            sliderErrorDescriptor = DependencyPropertyDescriptor.FromProperty(Validation.HasErrorProperty, typeof(TextBoxSlider));
            sliderErrorDescriptor?.AddValueChanged(DisplayPeakSlider, PeakValidationChanged);
            peakTextBox = DisplayPeakSlider.Template?.FindName("PART_TextBox", DisplayPeakSlider) as TextBox;
            if (peakTextBox is not null)
            {
                peakErrorDescriptor = DependencyPropertyDescriptor.FromProperty(Validation.HasErrorProperty, typeof(TextBox));
                peakErrorDescriptor?.AddValueChanged(peakTextBox, PeakValidationChanged);
            }
            PeakValidationChanged(null, EventArgs.Empty);
            LabelFeatureToggle(ColorDisplayToggle);
            RefreshRuntimeStatus();
            statusTimer.Start();
        }

        private static void LabelFeatureToggle(ToggleSlider control)
        {
            control.ApplyTemplate();
            // YMM4 のトグルを操作するオートメーションピアはテンプレート内の PART_Toggle にある。
            // ホストのスタイルを保ったまま、画面に表示するラベルをその部品の操作名へ伝える。
            if (control.Template?.FindName("PART_Toggle", control) is System.Windows.Controls.Primitives.ToggleButton part)
            {
                AutomationProperties.SetName(part, AutomationProperties.GetName(control));
            }
        }

        private void View_Unloaded(object sender, RoutedEventArgs e)
        {
            statusTimer.Stop();
            if (peakTextBox is not null)
            {
                peakErrorDescriptor?.RemoveValueChanged(peakTextBox, PeakValidationChanged);
            }

            sliderErrorDescriptor?.RemoveValueChanged(DisplayPeakSlider, PeakValidationChanged);
            peakTextBox = null;
            peakErrorDescriptor = null;
            sliderErrorDescriptor = null;
            if (DataContext is PreviewSettingsViewModel settings)
            {
                settings.SetInputError(false);
            }
        }
        private void PeakValidationChanged(object? sender, EventArgs e)
        {
            if (DataContext is PreviewSettingsViewModel settings)
            {
                settings.SetInputError(Validation.GetHasError(DisplayPeakSlider) || peakTextBox is not null && Validation.GetHasError(peakTextBox));
            }
        }

        private void StatusTimer_Tick(object? sender, EventArgs e) => RefreshRuntimeStatus();

        private void RefreshRuntimeStatus()
        {
            if (DataContext is PreviewSettingsViewModel settings)
            {
                settings.RefreshCommittedSettings();
                settings.RefreshRuntimeStatus();
            }
        }

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not PreviewSettingsViewModel settings)
            {
                return;
            }

            if (settings.IsPeakEnabled)
            {
                peakTextBox?.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                DisplayPeakSlider.GetBindingExpression(TextBoxSlider.ValueProperty)?.UpdateSource();
                PeakValidationChanged(null, EventArgs.Empty);
                if (Validation.GetHasError(DisplayPeakSlider) || peakTextBox is not null && Validation.GetHasError(peakTextBox))
                {
                    DisplaySection.IsExpanded = true;
                    DisplayPeakSlider.Focus();
                    return;
                }
            }

            settings.Save();
        }

        private void DiscardChanges_Click(object sender, RoutedEventArgs e)
        {
            if (DataContext is not PreviewSettingsViewModel settings)
            {
                return;
            }

            settings.DiscardChanges();
            var outer = DisplayPeakSlider.GetBindingExpression(TextBoxSlider.ValueProperty);
            outer?.UpdateTarget();
            if (outer is not null)
            {
                Validation.ClearInvalid(outer);
            }

            var inner = peakTextBox?.GetBindingExpression(TextBox.TextProperty);
            inner?.UpdateTarget();
            if (inner is not null)
            {
                Validation.ClearInvalid(inner);
            }

            PeakValidationChanged(null, EventArgs.Empty);
        }

    }
}
