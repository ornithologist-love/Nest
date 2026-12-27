using System;
using System.IO;
using System.Threading.Tasks;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Snap.Capture;
using Snap.Interop;

namespace Snap;

internal sealed class RecordingPreview : Window
{
    private readonly string draft;
    private readonly VideoPreviewHost player;
    private readonly Image poster;
    private readonly TextBlock previewStatus;
    private readonly Slider scrubber;
    private readonly Button play, copy, save, gif, close;
    private readonly TextBlock time, status;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private string? exportedPath;
    private bool playing, synchronizing, exporting, closed;

    internal RecordingPreview(string path)
    {
        draft = path;
        Title = "HeronSnapshot — 录屏预览";
        Width = 780;
        Height = 560;
        MinWidth = 460;
        MinHeight = 330;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = CaptureUi.Surface;
        Foreground = CaptureUi.Text;

        var root = new DockPanel { Margin = new Thickness(16) };
        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);
        var playback = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        play = CaptureUi.IconButton(CaptureIconKind.Play, "播放");
        play.Margin = new Thickness(0, 0, 10, 0);
        play.IsEnabled = false;
        play.Click += (_, _) => TogglePlayback();
        playback.Children.Add(play);
        time = new TextBlock
        {
            Text = "00:00 / 00:00", Foreground = CaptureUi.Muted, FontFamily = new FontFamily("Consolas"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0)
        };
        DockPanel.SetDock(time, Dock.Right);
        playback.Children.Add(time);
        scrubber = new Slider { Minimum = 0, IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(scrubber, "播放进度");
        playback.Children.Add(scrubber);
        footer.Children.Add(playback);

        var actions = new DockPanel { LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Right);
        actions.Children.Add(buttons);
        close = CaptureUi.TextButton("丢弃", CaptureIconKind.Close, tone: ButtonTone.Danger);
        close.Click += (_, _) => Close();
        save = CaptureUi.TextButton("另存为", CaptureIconKind.Save);
        save.Margin = new Thickness(6, 0, 6, 0);
        save.Click += (_, _) => Save();
        gif = CaptureUi.TextButton("转 GIF");
        gif.Margin = new Thickness(0, 0, 6, 0);
        CaptureUi.SetToolTip(gif, $"导出 GIF 动图，最长 {RecordingGif.MaxSeconds} 秒");
        gif.Click += async (_, _) => await SaveGifAsync();
        copy = CaptureUi.TextButton("复制视频", CaptureIconKind.Copy, tone: ButtonTone.Accent);
        CaptureUi.Highlight(copy, true, primary: true, tone: ButtonTone.Accent);
        copy.Click += async (_, _) => await CopyAsync();
        buttons.Children.Add(close);
        buttons.Children.Add(save);
        buttons.Children.Add(gif);
        buttons.Children.Add(copy);
        status = new TextBlock
        {
            Foreground = CaptureUi.Muted, Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        footer.Children.Add(actions);
        footer.Children.Add(status);

        player = new VideoPreviewHost(path) { IsVisible = false };
        poster = new Image { Stretch = Stretch.Uniform };
        previewStatus = new TextBlock
        {
            Text = "正在加载预览…", Foreground = CaptureUi.Muted,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var preview = new Grid();
        preview.Children.Add(poster);
        preview.Children.Add(previewStatus);
        preview.Children.Add(player);
        root.Children.Add(new Border { Background = Brushes.Black, Child = preview });
        Content = root;
        scrubber.ValueChanged += (_, _) =>
        {
            if (synchronizing || !scrubber.IsEnabled) return;
            ShowPlayer(playing || scrubber.Value > 0);
            player.Seek(TimeSpan.FromSeconds(scrubber.Value));
        };
        timer.Tick += (_, _) => UpdatePosition();
        Opened += async (_, _) =>
        {
            timer.Start();
            await LoadPosterAsync();
        };
        Closing += (_, e) => e.Cancel = exporting;
        Closed += async (_, _) =>
        {
            closed = true;
            timer.Stop();
            player.Close();
            (poster.Source as IDisposable)?.Dispose();
            poster.Source = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try { File.Delete(draft); break; }
                catch (IOException) { await Task.Delay(100); }
            }
        };
    }

    private async Task LoadPosterAsync()
    {
        try
        {
            var frame = await Task.Run(() => DecodedVideoFrame.LoadFirst(draft));
            if (closed) { frame.Dispose(); return; }
            poster.Source = frame;
            previewStatus.IsVisible = false;
        }
        catch (Exception error)
        {
            if (closed) return;
            previewStatus.Text = "无法加载首帧预览";
            ToolTip.SetTip(previewStatus, error.Message);
        }
    }

    private void ShowPlayer(bool visible)
    {
        player.IsVisible = visible;
        poster.IsVisible = !visible;
        previewStatus.IsVisible = !visible && poster.Source == null;
    }

    private void TogglePlayback()
    {
        if (playing) player.Pause();
        else
        {
            ShowPlayer(true);
            if (scrubber.Maximum - player.Position.TotalSeconds < 0.2) player.Seek(TimeSpan.Zero);
            player.Play();
        }
        playing = !playing;
        SetPlayState(playing);
    }

    private void SetPlayState(bool isPlaying)
    {
        play.Content = CaptureIcons.Create(isPlaying ? CaptureIconKind.Pause : CaptureIconKind.Play, 15);
        string label = isPlaying ? "暂停" : "播放";
        CaptureUi.SetToolTip(play, label);
        AutomationProperties.SetName(play, label);
    }

    private void UpdatePosition()
    {
        if (player.Failed)
        {
            playing = false;
            SetPlayState(false);
            previewStatus.Text = "无法播放预览，可复制或另存 MP4。";
            ShowPlayer(false);
            if (string.IsNullOrEmpty(status.Text)) status.Text = previewStatus.Text;
            play.IsEnabled = scrubber.IsEnabled = false;
            timer.Stop();
            return;
        }
        if (player.Duration <= TimeSpan.Zero) return;
        scrubber.Maximum = player.Duration.TotalSeconds;
        play.IsEnabled = scrubber.IsEnabled = true;
        if (playing && !player.IsPlaying)
        {
            playing = false;
            SetPlayState(false);
            if (player.Position == TimeSpan.Zero || scrubber.Maximum - player.Position.TotalSeconds < 0.2)
                ShowPlayer(false);
        }
        synchronizing = true;
        scrubber.Value = player.Position.TotalSeconds;
        synchronizing = false;
        time.Text = $"{Format(player.Position)} / {Format(TimeSpan.FromSeconds(scrubber.Maximum))}";
    }

    private static string Format(TimeSpan value) => value.ToString(value.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss");

    private void SetExporting(bool active)
    {
        exporting = active;
        copy.IsEnabled = save.IsEnabled = gif.IsEnabled = close.IsEnabled = !active;
    }

    private async Task SaveGifAsync()
    {
        if (RecordingGif.IsTooLong(player.Duration))
        {
            status.Text = RecordingGif.LimitMessage;
            return;
        }

        SetExporting(true);
        try
        {
            var path = await Output.ChooseGifPathAsync(this);
            if (path == null) return;
            status.Text = "正在转换 GIF…";
            await Task.Run(() => RecordingGif.Export(draft, path));
            status.Text = "已保存 GIF 动图。";
            ToolTip.SetTip(status, path);
            close.Content = CaptureUi.IconLabel(CaptureIconKind.Close, "关闭");
        }
        catch (InvalidDataException error) { status.Text = error.Message; ToolTip.SetTip(status, null); }
        catch (Exception error) { status.Text = "转换 GIF 失败。"; ToolTip.SetTip(status, error.Message); }
        finally { SetExporting(false); }
    }

    private async Task CopyAsync()
    {
        SetExporting(true);
        try
        {
            if (exportedPath == null || !File.Exists(exportedPath))
            {
                string path = Output.NewPath(true);
                await Task.Run(() => File.Copy(draft, path));
                exportedPath = path;
            }
            bool copied = await Output.CopyVideoAsync(exportedPath);
            status.Text = copied ? "已复制 MP4 文件，可以粘贴为附件。" : "剪贴板被占用，请再次复制。";
            close.Content = CaptureUi.IconLabel(CaptureIconKind.Close, "关闭");
        }
        catch (Exception error) { status.Text = "复制失败。"; ToolTip.SetTip(status, error.Message); }
        finally { SetExporting(false); }
    }

    private async void Save()
    {
        string? path = await Output.ChoosePathAsync(true, this);
        if (path == null) return;
        SetExporting(true);
        try
        {
            await Task.Run(() => File.Copy(draft, path, overwrite: true));
            exportedPath = path;
            status.Text = "已保存录屏。";
            ToolTip.SetTip(status, path);
            close.Content = CaptureUi.IconLabel(CaptureIconKind.Close, "关闭");
        }
        catch (Exception error) { status.Text = "保存失败。"; ToolTip.SetTip(status, error.Message); }
        finally { SetExporting(false); }
    }
}
