using System.ComponentModel;
using Avalonia.Interactivity;
using OpenMind.ViewModels;
using global::Avalonia.Controls;
using OpenMind.MindView;

namespace OpenMind.Views;

public partial class WorkspaceOutlineView : UserControl
{
    private MainWindowViewModel? _model;
    private bool _showSource;

    public WorkspaceOutlineView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_model != null) _model.PropertyChanged -= ModeChanged;
            _model = DataContext as MainWindowViewModel;
            if (_model != null) _model.PropertyChanged += ModeChanged;
            _showSource = false;
            ApplyMode();
        };
    }

    private void ModeChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainWindowViewModel.IsMarkdownMode) or nameof(MainWindowViewModel.ActiveDocumentTab))
        {
            _showSource = false;
            ApplyMode();
        }
    }

    private void ToggleMarkdownSource_Click(object? sender, RoutedEventArgs e)
    {
        _showSource = !_showSource;
        ApplyMode();
        if (_showSource) MarkdownEditor.FocusEditor();
    }

    private void ApplyMode()
    {
        var markdown = _model?.IsMarkdownMode == true;
        RenderedMarkdown.SetModel(markdown && !_showSource ? _model : null);
        RenderedMarkdown.IsVisible = markdown && !_showSource;
        MarkdownEditor.IsVisible = markdown && _showSource;
        ToggleMarkdownSource.Content = _showSource ? Tr("markdown.render") : Tr("markdown.source");
    }

    internal void CommitPendingMarkdownEdit() => RenderedMarkdown.CommitPendingEdit();

    internal Action<bool>? RequestTopicInspector { set => OutlineEditorControl.RequestTopicInspector = value; }

    internal void FocusNode(MindMapNode node) => OutlineEditorControl.FocusNode(node);

    public Control EditorHost => OutlineEditorHost;

    public Control EditorModeToggleTarget => EditorModeToggleButton;

    public IMindMapEditorController? Controller
    {
        get => OutlineEditorControl.Controller;
        set => OutlineEditorControl.Controller = value;
    }
}
