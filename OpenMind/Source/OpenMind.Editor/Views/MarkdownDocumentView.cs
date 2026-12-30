using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Heron.ClientControls.Text;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;

namespace OpenMind.Views;

/// <summary>Renders the document as Markdown sections. Each edited field writes to its original node.</summary>
public sealed class MarkdownDocumentView : UserControl
{
    private readonly StackPanel _sections = new() { Spacing = 11, Margin = new Thickness(12, 10, 12, 18) };
    private MainWindowViewModel? _model;
    private MindMapNode? _root;
    private Control? _editor;
    private Action? _finishEdit;
    private bool _renderQueued;

    internal void CommitPendingEdit() => (_editor as RenderAsEdit)?.CommitPendingEdit();

    public MarkdownDocumentView()
    {
        Content = new ScrollViewer
        {
            Content = _sections, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        DetachedFromVisualTree += (_, _) => _finishEdit?.Invoke();
    }

    internal void SetModel(MainWindowViewModel? model)
    {
        if (!ReferenceEquals(_model, model))
        {
            if (_model != null) _model.PropertyChanged -= ModelChanged;
            _finishEdit?.Invoke();
            _model = model;
            if (_model != null) _model.PropertyChanged += ModelChanged;
        }
        _root = model?.Root;
        if (_editor == null) Render();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainWindowViewModel.MarkdownText) or nameof(MainWindowViewModel.IsPreview)
            or nameof(MainWindowViewModel.ActiveDocumentTab) or nameof(MainWindowViewModel.NodeCount) or nameof(MainWindowViewModel.IsDirty))) return;
        if (_model?.Root != _root)
        {
            _root = _model?.Root;
            _finishEdit?.Invoke();
        }
        if (_editor != null || _renderQueued) return;
        _renderQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _renderQueued = false;
            if (_editor == null) Render();
        }, DispatcherPriority.Background);
    }

    private void Render()
    {
        _sections.Children.Clear();
        if (_model == null || _root == null) return;
        AddTopic(_root, 0);
    }

    private void AddTopic(MindMapNode node, int level)
    {
        var title = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var note = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var summary = new StackPanel { Spacing = 5, Margin = new Thickness(Math.Min(level, 4) * 9, 0, 0, 0) };
        summary.Children.Add(title);
        if (node.Layout.Style.Picture is { } data && TopicPictures.Preview(data, node.Layout.Style.Visual) is { } image)
        {
            image.HorizontalAlignment = HorizontalAlignment.Left;
            summary.Children.Add(image);
        }
        summary.Children.Add(note);
        var body = new StackPanel { Spacing = 5 };
        body.Children.Add(summary);
        _sections.Children.Add(body);
        if (level <= 1) body.Children.Add(new Border { Height = 1, Opacity = 0.2,
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BorderDefaultBrush") });
        Show(title, isTitle: true);
        Show(note, isTitle: false);
        foreach (var child in node.Children) AddTopic(child, level + 1);

        void Show(ContentControl slot, bool isTitle)
        {
            var source = isTitle ? node.Title : node.Note;
            if (source.Length == 0 && !isTitle && _model?.IsPreview == true) { slot.Content = null; return; }
            var rendered = RenderField(source, isTitle, slot);
            if (_model?.IsPreview == false)
            {
                var emptyNote = !isTitle && source.Length == 0;
                var open = new Button { Content = emptyNote ? Tr("markdown.addBody") : Tr("edit.edit"), Classes = { "workbenchAction" },
                    VerticalAlignment = VerticalAlignment.Top };
                var action = isTitle ? Tr("markdown.editTitle") : (emptyNote ? Tr("markdown.addBodyAction") : Tr("markdown.editBody"));
                Avalonia.Automation.AutomationProperties.SetName(open, action);
                ToolTip.SetTip(open, action);
                open.Click += (_, _) => EditField(slot, isTitle);
                if (emptyNote) { open.HorizontalAlignment = HorizontalAlignment.Left; slot.Content = open; return; }
                Grid.SetColumn(open, 1);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 3,
                    Background = Brushes.Transparent, Children = { rendered, open } };
                row.DoubleTapped += (sender, args) => { if (!args.Handled) EditField(slot, isTitle); };
                slot.Content = row;
            }
            else slot.Content = rendered;
        }

        Control RenderField(string source, bool isTitle, Control anchor) => source.Length == 0
            ? new TextBlock { Text = isTitle ? (level == 0 ? Tr("defaults.center") : Tr("defaults.topic")) : "", Opacity = 0.65, FontSize = 12 }
            : MarkdownBodyRenderer.Render(source, isTitle ? Math.Max(14, 22 - level * 2) : 13, isTitle,
                address => _ = TopicLinkPreview.OpenAsync(anchor, address, message => _model?.ShowMessage(message)));

        void EditField(ContentControl slot, bool isTitle)
        {
            if (isTitle) EditTitle(slot);
            else EditBody(slot);
        }

        void EditBody(ContentControl slot)
        {
            if (_model is not { IsPreview: false } model || model.Root != _root) return;
            _finishEdit?.Invoke();
            var root = model.Root;
            var tab = model.ActiveDocumentTab;
            var editor = new RenderAsEdit { Text = node.Note, Compact = true, MinHeight = 120, MaxHeight = 360 };
            Avalonia.Automation.AutomationProperties.SetName(editor, Tr("markdown.body"));
            var source = new Button { Content = Tr("markdown.source"), Classes = { "workbenchAction" } };
            var done = new Button { Content = Tr("common.done"), Classes = { "workbenchAction" } };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 3, Children = { source, done } };
            var editing = new StackPanel { Spacing = 2, Children = { actions, editor } };
            source.Click += (_, _) =>
            {
                editor.ShowSource = !editor.ShowSource;
                source.Content = editor.ShowSource ? Tr("markdown.render") : Tr("markdown.source");
                editor.FocusEditor();
            };
            done.Click += (_, _) => _finishEdit?.Invoke();
            _editor = editor;
            _finishEdit = () =>
            {
                editor.CommitPendingEdit();
                _editor = null;
                _finishEdit = null;
                if (ReferenceEquals(model.Root, root) && ReferenceEquals(slot.Content, editing)) Show(slot, false);
                ModelChanged(model, new PropertyChangedEventArgs(nameof(MainWindowViewModel.MarkdownText)));
            };
            editor.StateChanged += () =>
            {
                if (!ReferenceEquals(_editor, editor) || model.IsPreview || model.Root != root || model.ActiveDocumentTab != tab) return;
                if (node.Note != editor.Text) node.Note = editor.Text;
            };
            editor.KeyDown += (_, args) =>
            {
                var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
                if (args.Handled || args.Key != Key.Enter || args.KeyModifiers != command) return;
                args.Handled = true;
                _finishEdit?.Invoke();
            };
            slot.Content = editing;
            Dispatcher.UIThread.Post(() => { if (_editor == editor) editor.FocusEditor(); }, DispatcherPriority.Loaded);
        }

        void EditTitle(ContentControl slot)
        {
            if (_model is not { IsPreview: false } model || model.Root != _root) return;
            _finishEdit?.Invoke();
            var editor = new TextBox
            {
                Text = node.Title, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true,
                MinHeight = 30, PlaceholderText = Tr("defaults.topic"),
            };
            Avalonia.Automation.AutomationProperties.SetName(editor, Tr("markdown.title"));
            var preview = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var editing = new StackPanel { Spacing = 5, Children = { editor, preview } };
            var refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            refresh.Tick += (_, _) =>
            {
                refresh.Stop();
                if (_editor == editor) preview.Content = RenderField(editor.Text ?? "", true, preview);
            };
            _editor = editor;
            _finishEdit = () =>
            {
                refresh.Stop();
                _editor = null;
                _finishEdit = null;
                if (ReferenceEquals(model.Root, _root) && ReferenceEquals(slot.Content, editing)) Show(slot, true);
                ModelChanged(model, new PropertyChangedEventArgs(nameof(MainWindowViewModel.MarkdownText)));
            };
            editor.TextChanged += (sender, args) =>
            {
                if (!ReferenceEquals(_editor, editor) || model.IsPreview || model.Root != _root) return;
                node.Title = editor.Text ?? "";
                if (!refresh.IsEnabled) refresh.Start();
            };
            editor.LostFocus += (sender, args) => { if (_editor == editor) _finishEdit?.Invoke(); };
            editor.KeyDown += (sender, args) =>
            {
                if (args.Key == Key.Escape || args.Key == Key.Enter && args.KeyModifiers.HasFlag(KeyModifiers.Control))
                {
                    args.Handled = true;
                    if (_editor == editor) _finishEdit?.Invoke();
                }
            };
            preview.Content = RenderField(editor.Text ?? "", true, preview);
            slot.Content = editing;
            editor.Focus();
            editor.CaretIndex = editor.Text?.Length ?? 0;
        }
    }
}
