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
            Name = "AuthorSearch", PlaceholderText = Tr("history.authorSearch"), Text = current == user ? "" : current,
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
        AutomationProperties.SetName(query, Tr("history.authorSearch"));
        AutomationProperties.SetName(list, Tr("history.chooseAuthor"));
        var count = Note("");
        var keepClient = new CheckBox
        {
            Name = "KeepAuthorClient", Content = Tr("history.alsoLimitWorkspace", ClientFilter.Text?.Trim()),
            IsVisible = !string.IsNullOrWhiteSpace(ClientFilter.Text), IsChecked = false,
        };
        var cancel = Button(Tr("common.cancel"));
        var accept = Button(Tr("history.searchThisAuthor"), true);
        var actions = Line(cancel, accept);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var panel = new Grid
        {
            RowDefinitions = new("Auto,*,Auto,Auto,Auto"), Margin = new Thickness(16), RowSpacing = 8,
            Children = { query, list, count, keepClient, actions },
        };
        for (var i = 1; i < panel.Children.Count; i++) Grid.SetRow(panel.Children[i], i);
        var dialog = Dialog(Tr("history.chooseAuthor"), panel, 470, 480);
        using var lookup = new CancellationTokenSource();
        // Give recent authors priority, and keep them usable even when the server restricts 'users'.
        var people = items.Select(c => c.User).Where(u => u.Length > 0).Distinct(StringComparer.Ordinal)
            .ToDictionary(u => u, u => new P4SubmissionAuthor(u, ""), StringComparer.Ordinal);
        var source = Tr("history.loadingUsers");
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
            count.Text = Tr("history.authorCount", matches.Length, people.Count, source);
        }
        async Task LoadAsync()
        {
            try
            {
                var authors = await P4ChangelistSource.SubmissionAuthorsAsync(ws, lookup.Token);
                if (lookup.IsCancellationRequested) return;
                foreach (var author in authors) people[author.User] = author;
                source = Tr("history.authorPickHint");
            }
            catch (Exception error)
            {
                if (lookup.IsCancellationRequested) return;
                source = Tr("history.usersUnavailable");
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
