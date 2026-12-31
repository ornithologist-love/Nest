using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Text;
using OpenMind.MindView;
using OpenMind.Services;
using OpenMind.Views;
using static OpenMind.L10n;

namespace Heron.Plugins.OpenMind;

internal sealed class MarkdownTab : DockPanel, IDisposable
{
    private readonly string _path;
    private readonly Action<string> _setTitle;
    private readonly RenderAsEdit _editor = new() { Compact = true, ShowYamlFrontMatter = true, IsVisible = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Classes = { "textMeta" } };
    private readonly Button _save = Tool(Tr("files.save"));
    private readonly SemaphoreSlim _writes = new(1);
    private Encoding _encoding = null!;
    private string? _version;
    private string _baseline = "";
    private bool _dirty, _disposed;

    public MarkdownTab(string path, Action<string> setTitle)
    {
        _path = path;
        _setTitle = setTitle;
        _setTitle(Path.GetFileName(path));
        var mode = Tool(Tr("markdown.source"));
        mode.Click += (_, _) =>
        {
            _editor.ShowSource = !_editor.ShowSource;
            mode.Content = _editor.ShowSource ? Tr("markdown.render") : Tr("markdown.source");
            _editor.FocusEditor();
        };
        var find = Tool(Tr("find.title"));
        find.Click += (_, _) => _editor.OpenFind();
        _save.Click += async (_, _) => await SaveAsync();
        var toolbar = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8, 4),
            Children = { mode, find, _save }
        };
        SetDock(toolbar, Dock.Top);
        SetDock(_status, Dock.Bottom);
        _status.Margin = new Thickness(8, 4);
        _status.Text = Tr("status.reading", Path.GetFileName(path));
        AutomationProperties.SetName(_editor, Path.GetFileName(path));
        _editor.FindRequested += _editor.OpenFind;
        _editor.SaveRequested += () => _ = SaveAsync();
        // Moving a tab between panes detaches the editor and clears its live table cell.
        DetachedFromVisualTree += (_, _) => _editor.CommitPendingEdit();
        Children.Add(toolbar);
        Children.Add(_status);
        Children.Add(_editor);
        _ = LoadAsync(toolbar);
    }

    private static Button Tool(string label) =>
        new() { Content = label, Classes = { "contentButton", "buttonSecondary", "buttonSmall" } };

    private async Task LoadAsync(Control toolbar)
    {
        toolbar.IsEnabled = false;
        try
        {
            var file = await Task.Run(() => DocumentFileStore.Read(_path, stream =>
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                return (Text: reader.ReadToEnd(), Encoding: reader.CurrentEncoding,
                    ReadOnly: (File.GetAttributes(_path) & FileAttributes.ReadOnly) != 0);
            }));
            if (_disposed) return;
            _version = file.Version;
            _encoding = file.Content.Encoding;
            _editor.IsReadOnly = file.Content.ReadOnly;
            _save.IsVisible = !_editor.IsReadOnly;
            _editor.Text = _baseline = file.Content.Text;
            _editor.StateChanged += UpdateDirty;
            _editor.IsVisible = toolbar.IsEnabled = true;
            _status.Text = Tr("files.preview");
            _status.IsVisible = _editor.IsReadOnly;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            _status.Text = Tr("error.openFailed", Path.GetFileName(_path), ex.Message);
        }
    }

    private void UpdateDirty()
    {
        var dirty = _editor.Text != _baseline;
        if (_dirty == dirty || _disposed) return;
        _dirty = dirty;
        _setTitle(Path.GetFileName(_path) + (dirty ? " *" : ""));
        _status.IsVisible = false;
    }

    private async Task<bool> SaveAsync()
    {
        _editor.CommitPendingEdit();
        await _writes.WaitAsync();
        try
        {
            if (_version == null || _editor.Text == _baseline) return true;
            _save.IsEnabled = false;
            var text = _editor.Text;
            _version = await Task.Run(() => DocumentFileStore.Save(_path, _version, stream =>
            {
                using var writer = new StreamWriter(stream, _encoding, leaveOpen: true);
                writer.Write(text);
            }));
            _baseline = text;
            UpdateDirty();
            return _editor.Text == _baseline;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EncoderFallbackException)
        {
            Serilog.Log.Warning(ex, "Could not save Markdown document {FilePath}", _path);
            _status.Text = Tr("status.editFailed", Tr("files.save"), ex.Message);
            _status.IsVisible = true;
            return false;
        }
        finally
        {
            _save.IsEnabled = true;
            _writes.Release();
        }
    }

    public async Task<bool> ConfirmCloseAsync()
    {
        _editor.CommitPendingEdit();
        await _writes.WaitAsync();
        _writes.Release();
        if (!_dirty) return true;
        if (TopLevel.GetTopLevel(this) is not Window owner) return false;
        var dialog = new SaveChangesWindow(Path.GetFileName(_path));
        switch (await dialog.ShowDialog<MindMapSaveChangesDecision>(owner))
        {
            case MindMapSaveChangesDecision.Save: return await SaveAsync();
            case MindMapSaveChangesDecision.Discard:
                _version = null; // Disposal also flushes views when a plugin is unloaded.
                return true;
            default: return false;
        }
    }

    public Task FlushPendingEditsAsync() => SaveAsync();

    public void Dispose()
    {
        _disposed = true;
        _editor.StateChanged -= UpdateDirty;
    }
}
