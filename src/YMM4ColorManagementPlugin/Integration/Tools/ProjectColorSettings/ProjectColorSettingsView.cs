using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using YMM4ColorManagementPlugin.Integration.Localization;
using YukkuriMovieMaker.Controls;

namespace YMM4ColorManagementPlugin.Integration.Tools.ProjectColorSettings
{
    public sealed class ProjectColorSettingsView : UserControl
    {
        public ProjectColorSettingsView()
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = new(200) });
            for (var row = 0; row < 8; row++)
            {
                grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            }

            var scene = new CommonComboBox
            {
                Name = "ProjectScene",
                DisplayMemberPath = nameof(ProjectColorSettingsViewModel.SceneOption.DisplayName),
                SelectedValuePath = nameof(ProjectColorSettingsViewModel.SceneOption.Timeline),
            };
            scene.SetBinding(CommonComboBox.ItemsSourceProperty, nameof(ProjectColorSettingsViewModel.SceneOptions));
            scene.SetBinding(CommonComboBox.ValueProperty, Edit(nameof(ProjectColorSettingsViewModel.SelectedScene)));
            scene.SetBinding(IsEnabledProperty, new Binding("SceneOptions.Count") { Converter = new HasScenesConverter() });
            Add(grid, 0, IntegrationResources.SceneActive, scene);

            Add(grid, 1, IntegrationResources.OutputColorSpaceLabel, ColorCombo("ProjectOutputProfile",
                nameof(ProjectColorSettingsViewModel.OutputOptions), nameof(ProjectColorSettingsViewModel.OutputEncodingId)));
            Add(grid, 2, IntegrationResources.ProjectTimelineColorSpaceLabel, ColorCombo("TimelineColorSpace",
                nameof(ProjectColorSettingsViewModel.TimelineOptions), nameof(ProjectColorSettingsViewModel.TimelineColorSpace)));
            Add(grid, 3, IntegrationResources.BackgroundColorSpaceLabel, ColorCombo("ProjectBackgroundProfile",
                nameof(ProjectColorSettingsViewModel.BackgroundOptions), nameof(ProjectColorSettingsViewModel.BackgroundColorSpace)));

            Add(grid, 4, IntegrationResources.SdrReferenceWhiteLabel, Number("ProjectTimelineWhite",
                nameof(ProjectColorSettingsViewModel.SdrReferenceWhiteText)));
            var peak = Number("ProjectTimelineTonePeak", nameof(ProjectColorSettingsViewModel.ToneMappingTargetPeakText));
            peak.ToolTip = IntegrationResources.ProjectHdrTargetPeakHelp;
            AutomationProperties.SetHelpText(peak, IntegrationResources.ProjectHdrTargetPeakHelp);
            Add(grid, 5, IntegrationResources.ProjectToneMappingPeakLabel, peak);

            var note = new TextBlock { Name = "ProjectStatus", TextWrapping = TextWrapping.Wrap, Margin = new(6) };
            note.SetBinding(TextBlock.TextProperty, nameof(ProjectColorSettingsViewModel.StatusText));
            note.SetBinding(VisibilityProperty, new Binding(nameof(ProjectColorSettingsViewModel.HasStatusText))
            {
                Converter = new BooleanToVisibilityConverter()
            });
            AddFullRow(grid, 6, note);

            var buttons = new StackPanel { Name = "ProjectActions", Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(6) };
            var discard = new Button { Name = "ProjectDiscard", Content = IntegrationResources.DiscardChangesButton, MinWidth = 70 };
            discard.SetBinding(IsEnabledProperty, nameof(ProjectColorSettingsViewModel.CanDiscardChanges));
            discard.Click += (_, _) => (DataContext as ProjectColorSettingsViewModel)?.Refresh();
            var apply = new Button { Name = "ProjectApply", Content = IntegrationResources.ApplyButton, MinWidth = 70, Margin = new(8, 0, 0, 0) };
            apply.SetBinding(IsEnabledProperty, nameof(ProjectColorSettingsViewModel.IsAvailable));
            apply.Click += (_, _) => (DataContext as ProjectColorSettingsViewModel)?.Apply();
            buttons.Children.Add(discard);
            buttons.Children.Add(apply);
            AddFullRow(grid, 7, buttons);

            Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = grid };
            Loaded += (_, _) => (DataContext as ProjectColorSettingsViewModel)?.Attach();
            Unloaded += (_, _) => (DataContext as ProjectColorSettingsViewModel)?.Detach();
            DataContextChanged += (_, e) =>
            {
                (e.OldValue as ProjectColorSettingsViewModel)?.Detach();
                if (IsLoaded)
                {
                    (e.NewValue as ProjectColorSettingsViewModel)?.Attach();
                }
            };
        }

        private static Binding Edit(string path) => new(path) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged };

        private static CommonComboBox ColorCombo(string name, string options, string path)
        {
            var control = new CommonComboBox
            {
                Name = name,
                DisplayMemberPath = nameof(ProjectColorSettingsViewModel.ColorOption.DisplayName),
                SelectedValuePath = nameof(ProjectColorSettingsViewModel.ColorOption.Value),
            };
            control.SetBinding(CommonComboBox.ItemsSourceProperty, options);
            control.SetBinding(CommonComboBox.ValueProperty, Edit(path));
            control.SetBinding(IsEnabledProperty, nameof(ProjectColorSettingsViewModel.IsAvailable));
            return control;
        }

        private static TextBox Number(string name, string path)
        {
            var control = new TextBox { Name = name, MinHeight = 26, VerticalContentAlignment = VerticalAlignment.Center };
            control.SetBinding(TextBox.TextProperty, Edit(path));
            control.SetBinding(IsEnabledProperty, nameof(ProjectColorSettingsViewModel.IsAvailable));
            return control;
        }

        private static void Add(Grid grid, int row, string label, FrameworkElement control)
        {
            var text = new Label { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, Target = control, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(control, label);
            Grid.SetRow(text, row);
            Grid.SetRow(control, row);
            Grid.SetColumn(control, 1);
            grid.Children.Add(text);
            grid.Children.Add(control);
        }

        private static void AddFullRow(Grid grid, int row, FrameworkElement control)
        {
            Grid.SetRow(control, row);
            Grid.SetColumnSpan(control, 2);
            grid.Children.Add(control);
        }

        private sealed class HasScenesConverter : IValueConverter
        {
            public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
                => value is int count && count > 0;
            public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
                => Binding.DoNothing;
        }
    }
}
