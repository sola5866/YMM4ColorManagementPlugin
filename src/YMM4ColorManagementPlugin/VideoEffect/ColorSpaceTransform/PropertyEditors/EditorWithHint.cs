using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using YukkuriMovieMaker.Commons;
using YukkuriMovieMaker.Controls;

namespace YMM4ColorManagementPlugin.VideoEffect.ColorSpaceTransform.PropertyEditors
{
    internal sealed class EditorWithHint : StackPanel, IPropertyEditorControl
    {
        private readonly TextBlock label = new() { TextWrapping = TextWrapping.NoWrap };

        internal EditorWithHint()
        {
            Editor = new ToggleSlider { HorizontalAlignment = HorizontalAlignment.Left };
            AutomationProperties.SetLabeledBy(Editor, label);
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(80) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(Editor, 1);
            row.Children.Add(CreateLabelHost(label));
            row.Children.Add(Editor);
            Children.Add(row);

            Editor.Loaded += (_, _) => CstEditorAvailability.SetToggleLabel(Editor, label.Text);
            Editor.BeginEdit += (_, args) => BeginEdit?.Invoke(this, args);
            Editor.EndEdit += (_, args) => EndEdit?.Invoke(this, args);
        }

        internal ToggleSlider Editor
        {
            get;
        }

        internal void SetCaption(string caption)
        {
            label.Text = caption;
            CstEditorAvailability.SetToggleLabel(Editor, caption);
        }

        // YMM4 のラベル列に合わせて幅を 80 DIP にし、収まらない場合だけ 1 行のまま縮小する。
        internal static Grid CreateLabelHost(TextBlock label) => new()
        {
            Height = 26,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
            Children =
            {
                new Viewbox
                {
                    StretchDirection = StretchDirection.DownOnly,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = label,
                },
            },
        };

        public event EventHandler? BeginEdit;
        public event EventHandler? EndEdit;
        public void SetFocus() => ((IPropertyEditorControl)Editor).SetFocus();
    }
}
