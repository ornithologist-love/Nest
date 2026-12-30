using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace HeronUAssetDiff;

/// <summary>
/// 新建 CL 的对话框，模仿 P4V：填描述，并可从 default（或当前 CL）勾选要一起挪进来的文件。
/// 只负责收集输入，真正的 p4 操作在 <see cref="P4ChangelistCommands"/>。
/// </summary>
internal sealed class NewChangelistDialog : Window
{
    internal sealed record FileChoice(string[] Paths, string Display, string Badge);

    internal sealed record Result(string Description, IReadOnlyList<string> SelectedFiles);

    private readonly TextBox description;
    private readonly ObservableCollection<FileRow> rows = [];
    private readonly ListBox fileList;

    internal Result? Outcome { get; private set; }

    internal NewChangelistDialog(string workspaceLabel, IReadOnlyList<FileChoice> candidates, string initialDescription)
    {
        Title = Tr("pending.newCl");
        Width = 620;
        Height = 520;
        MinWidth = 480;
        MinHeight = 360;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        description = new TextBox
        {
            Text = initialDescription,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 84,
            MaxHeight = 128,
            PlaceholderText = Tr("changelists.descriptionPlaceholder"),
        };

        rows.Clear();
        foreach (var candidate in candidates)
            rows.Add(new FileRow(candidate, selected: true));

        fileList = new ListBox
        {
            ItemsSource = rows,
            SelectionMode = SelectionMode.Multiple,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FileRow>((row, _) =>
            {
                if (row == null) return null;
                var check = new CheckBox
                {
                    IsChecked = row.Selected,
                    Tag = row,
                    Content = new TextBlock { Text = row.Display, TextWrapping = TextWrapping.Wrap },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                ToolTip.SetTip(check, row.Display);
                check.IsCheckedChanged += (_, _) =>
                {
                    if (row.Selected == (check.IsChecked == true)) return;
                    row.Selected = check.IsChecked == true;
                    SelectedChanged?.Invoke();
                };
                var badge = new TextBlock
                {
                    Text = row.Badge,
                    FontSize = 10.5,
                    Opacity = 0.7,
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                badge.IsVisible = row.Badge.Length > 0;
                var panel = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 2 };
                panel.Children.Add(check);
                Grid.SetColumn(badge, 1);
                panel.Children.Add(badge);
                return panel;
            }),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(fileList, ScrollBarVisibility.Disabled);

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var selectAll = new Button { Content = Tr("common.selectAll"), MinWidth = 88 };
        selectAll.Click += (_, _) => SetAll(selected: true);
        var selectNone = new Button { Content = Tr("common.selectNone"), MinWidth = 100 };
        selectNone.Click += (_, _) => SetAll(selected: false);
        var count = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0.72,
            FontSize = 11.5,
        };
        toolbar.Children.Add(selectAll);
        toolbar.Children.Add(selectNone);
        toolbar.Children.Add(count);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
        };
        var cancel = new Button { Content = Tr("common.cancel"), MinWidth = 80 };
        cancel.Click += (_, _) => Close();
        var create = new Button { MinWidth = 140 };
        void Refresh()
        {
            var total = rows.Count(r => r.Selected);
            count.Text = Tr("changelists.selectedCount", total, rows.Count);
            create.Content = total == 0 ? Tr("changelists.createEmpty") : Tr("changelists.createAndMove");
        }
        Refresh();
        SelectedChanged = Refresh;
        void Save()
        {
            if (string.IsNullOrWhiteSpace(description.Text)) return;
            Outcome = new(description.Text.Trim(), rows.Where(r => r.Selected).SelectMany(r => r.Candidate.Paths).ToArray());
            Close();
        }
        create.IsEnabled = !string.IsNullOrWhiteSpace(description.Text);
        description.TextChanged += (_, _) => create.IsEnabled = !string.IsNullOrWhiteSpace(description.Text);
        create.Click += (_, _) => Save();
        Opened += (_, _) => description.Focus();
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); }
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.Control) { e.Handled = true; Save(); }
        }, RoutingStrategies.Tunnel);
        buttons.Children.Add(cancel);
        buttons.Children.Add(create);

        var fileSection = new Grid { RowDefinitions = new("Auto,Auto,*"), RowSpacing = 6 };
        fileSection.Children.Add(new TextBlock
        {
            Text = candidates.Count == 0
                ? Tr("changelists.noFilesCreateEmpty")
                : Tr("changelists.chooseFilesFrom", workspaceLabel),
            FontWeight = FontWeight.SemiBold,
        });
        if (candidates.Count > 0)
        {
            fileSection.Children.Add(Place(toolbar, 1));
            fileSection.Children.Add(Place(new Border
            {
                BorderBrush = new SolidColorBrush(Color.Parse("#33FFFFFF")),
                BorderThickness = new Thickness(1),
                Child = fileList,
            }, 2));
        }

        Content = new Grid
        {
            Margin = new Thickness(16),
            RowDefinitions = new RowDefinitions("Auto,*,Auto"),
            RowSpacing = 10,
            Children =
            {
                new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new TextBlock { Text = Tr("changelists.description"), FontWeight = FontWeight.SemiBold },
                        description,
                    },
                },
                Place(fileSection, row: 1),
                Place(buttons, row: 2),
            },
        };
    }

    private Action? SelectedChanged { get; }

    private void SetAll(bool selected)
    {
        foreach (var row in rows) row.Selected = selected;
        foreach (var check in fileList.GetVisualDescendants().OfType<CheckBox>())
            if (check.Tag is FileRow row) check.IsChecked = row.Selected;
        SelectedChanged?.Invoke();
    }

    private static Control Place(Control control, int row)
    {
        Grid.SetRow(control, row);
        return control;
    }

    /// <summary>列表行：包一层可观察的勾选状态。</summary>
    internal sealed class FileRow(FileChoice candidate, bool selected)
    {
        internal FileChoice Candidate { get; } = candidate;
        internal string Display { get; } = candidate.Display;
        internal string Badge { get; } = candidate.Badge;
        internal bool Selected { get; set; } = selected;
    }
}
