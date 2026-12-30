using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace HeronUAssetDiff;

public sealed partial class LocalFilesView
{
    // The main toolbar remains a quick destination for one-key checkout. Review
    // dialogs can override it or create a numbered changelist on confirmation.
    sealed class TargetPicker : StackPanel
    {
        readonly ComboBox destination;
        readonly TextBlock validation = new() { Text = Tr("files.target.needDesc"), IsVisible = false };
        readonly TextBox description = new()
        {
            PlaceholderText = Tr("files.target.descPlaceholder"), IsVisible = false, AcceptsReturn = true,
            MinHeight = 54, MaxHeight = 76, TextWrapping = TextWrapping.Wrap,
        };

        public TargetPicker(LocalFilesView view)
            : this(view.Target.Items.OfType<LocalChangeChoice>(), view.TargetNumber) { }

        public TargetPicker(IEnumerable<LocalChangeChoice> candidates, int preferredTarget)
        {
            Spacing = 6;
            var choices = candidates.ToList();
            choices.Insert(choices.FirstOrDefault()?.Number == 0 ? 1 : 0, new(-1, Tr("common.newPending")));
            destination = new ComboBox
            {
                MinWidth = 210, MaxWidth = 580, ItemsSource = choices,
                SelectedItem = choices.FirstOrDefault(c => c.Number == preferredTarget)
                    ?? throw new IOException(Tr("files.target.missing")),
            };
            AutomationProperties.SetName(destination, Tr("files.drop.addPending"));
            description.IsVisible = CreatesChange;
            destination.SelectionChanged += (_, _) =>
            {
                description.IsVisible = CreatesChange;
                validation.IsVisible = false;
                DestinationChanged?.Invoke();
            };
            description.TextChanged += (_, _) => validation.IsVisible = false;
            Children.Add(P4FileReview.Line(new TextBlock { Text = Tr("files.drop.addPending"), VerticalAlignment = VerticalAlignment.Center }, destination));
            Children.Add(description);
            Children.Add(validation);
        }

        LocalChangeChoice? Selected => destination.SelectedItem as LocalChangeChoice;
        public event Action? DestinationChanged;
        public bool CreatesChange => Selected?.Number == -1;
        public bool Validate()
        {
            if (Selected == null) { destination.Focus(); return false; }
            validation.IsVisible = CreatesChange && string.IsNullOrWhiteSpace(description.Text);
            if (validation.IsVisible) description.Focus();
            return !validation.IsVisible;
        }

        public async Task<int> ResolveAsync(P4WorkspaceRecord ws, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Validate()) throw new IOException(Tr("files.target.check"));
            if (Selected!.Number >= 0) return Selected.Number;
            var created = await P4ChangelistCommands.CreateAsync(ws, description.Text!.Trim(), token);
            if (!created.Success || created.ChangeNumber <= 0) throw new IOException(created.Message);
            return created.ChangeNumber;
        }
    }
}
