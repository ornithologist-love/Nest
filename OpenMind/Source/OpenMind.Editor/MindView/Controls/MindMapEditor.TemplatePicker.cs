using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using OpenMind.ViewModels;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private Control TemplatePicker(Flyout menu)
    {
        var panel = new StackPanel { Spacing = 8, Width = 430 };
        panel.Children.Add(Label(Tr("template.library"), 17));
        panel.Children.Add(Label(Tr("template.libraryHint"), 12));
        foreach (var group in MainWindowViewModel.StarterTemplates.GroupBy(t => t.Category))
        {
            var heading = Label(group.Key, 12);
            heading.FontWeight = FontWeight.SemiBold;
            panel.Children.Add(heading);
            var cards = new UniformGrid { Columns = 3 };
            foreach (var template in group)
            {
                var title = Label(template.Name, 13);
                title.FontWeight = FontWeight.SemiBold;
                var detail = Label(template.Description, 11);
                detail.TextWrapping = TextWrapping.Wrap;
                detail.Foreground = GetSecondaryTextBrush();
                var button = DesignButton(new StackPanel
                {
                    Spacing = 4,
                    Children = { ArrangementSample(template.Arrangement, false, template.Palette, template.Line), title, detail }
                });
                button.Height = 108;
                button.Margin = new Thickness(2);
                button.Padding = new Thickness(7, 5);
                button.BorderThickness = new Thickness(1);
                button.BorderBrush = GetPanelBorderBrush();
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                AutomationProperties.SetName(button, template.Name);
                button.Click += async (_, _) =>
                {
                    if (Controller is not MainWindowViewModel vm) return;
                    menu.Hide();
                    await vm.CreateTemplateAsync(template);
                };
                cards.Children.Add(button);
            }
            panel.Children.Add(cards);
        }
        return new ScrollViewer { Content = panel, MaxHeight = 480, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }
}
