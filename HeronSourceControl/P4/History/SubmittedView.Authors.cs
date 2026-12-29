using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using static HeronUAssetDiff.P4FileReview;

namespace HeronUAssetDiff;

public sealed partial class SubmittedView
{
    async void OnChooseAuthor(object? sender, RoutedEventArgs e)
    {
        if (workspace is not { } ws || TopLevel.GetTopLevel(this) is not Window owner) return;
        var current = Author.Text?.Trim() ?? "";
        var query = new TextBox
        {
            Name = "AuthorSearch", PlaceholderText = "查姓名或 P4 账号", Text = current == user ? "" : current,
        };
        var list = new ListBox
        {
            Name = "AuthorList", Focusable = true,
            ItemTemplate = new FuncDataTemplate<P4SubmissionAuthor>((author, _) => author == null ? null : new TextBlock
            {
                Text = author.Name.Length > 0 ? $"{author.Name}    {author.User}" : author.User,
                TextTrimming = TextTrimming.CharacterEllipsis,
            }),
        };
        AutomationProperties.SetName(query, "查姓名或 P4 账号");
        AutomationProperties.SetName(list, "选择提交人");
        var count = Note("");
        var keepClient = new CheckBox
        {
            Name = "KeepAuthorClient", Content = $"同时限定提交工作区 {ClientFilter.Text?.Trim()}",
            IsVisible = !string.IsNullOrWhiteSpace(ClientFilter.Text), IsChecked = false,
        };
        var cancel = Button("取消");
        var accept = Button("查此人的提交", true);
        var actions = Line(cancel, accept);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new Grid
        {
            RowDefinitions = new("Auto,*,Auto,Auto,Auto"), Margin = new Thickness(16), RowSpacing = 8,
            Children = { query, list, count, keepClient, actions },
        };
        for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
        var dialog = Dialog("选择提交人", panel, 470, 480);
        using var lookup = new CancellationTokenSource();
        // Give recent authors priority, and keep them usable even when the server restricts 'users'.
        var people = items.Select(c => c.User).Where(u => u.Length > 0).Distinct(StringComparer.Ordinal)
            .ToDictionary(u => u, u => new P4SubmissionAuthor(u, ""), StringComparer.Ordinal);
        var source = "正在读取用户列表，当前显示查询结果中的提交人";
        void Filter()
        {
            var text = query.Text?.Trim() ?? "";
            var selected = (list.SelectedItem as P4SubmissionAuthor)?.User ?? current;
            var matches = people.Values.Where(p => p.User.Contains(text, StringComparison.OrdinalIgnoreCase)
                || p.Name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            list.SelectedItem = matches.FirstOrDefault(p => p.User == selected) ?? matches.FirstOrDefault();
            if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
            accept.IsEnabled = list.SelectedItem != null;
            count.Text = $"{matches.Length} / {people.Count} 人  ·  {source}";
        }
        async Task LoadAsync()
        {
            try
            {
                var authors = await P4ChangelistSource.SubmissionAuthorsAsync(ws, lookup.Token);
                if (lookup.IsCancellationRequested) return;
                foreach (var author in authors) people[author.User] = author;
                source = "选择后按 Enter 查提交，最近提交的人优先显示";
            }
            catch (Exception error)
            {
                if (lookup.IsCancellationRequested) return;
                source = "用户列表不可用，仅显示当前结果中的提交人。也可返回直接输入账号。";
                ToolTip.SetTip(count, error.GetBaseException().Message);
            }
            Filter();
        }
        void Accept()
        {
            if (list.SelectedItem is P4SubmissionAuthor author) dialog.Close(author);
        }
        query.TextChanged += (_, _) => Filter();
        list.DoubleTapped += (_, e) => { if (P4ListMenu.IsRow(e)) Accept(); };
        accept.Click += (_, _) => Accept();
        dialog.KeyDown += (_, key) =>
        {
            if (key.Key == Key.Enter && (query.IsKeyboardFocusWithin || list.IsKeyboardFocusWithin))
            {
                key.Handled = true;
                Accept();
            }
            else if (key.Key == Key.Down && query.IsKeyboardFocusWithin && list.SelectedIndex >= 0)
            {
                key.Handled = true;
                P4ListMenu.FocusSelection(list);
            }
            else if (key.Key == Key.F && key.KeyModifiers == KeyModifiers.Control)
            {
                key.Handled = true;
                query.Focus();
                query.SelectAll();
            }
        };
        Filter();
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (!dialog.IsVisible) return;
            query.Focus();
            query.SelectAll();
        });
        var load = LoadAsync();
        var selected = await ShowAsync<P4SubmissionAuthor>(owner, dialog, cancel, CancellationToken.None);
        lookup.Cancel();
        await load;
        if (selected != null && workspace == ws)
            FilterChanges(selected.User, keepClient.IsChecked == true ? ClientFilter.Text?.Trim() ?? "" : "");
    }
}
