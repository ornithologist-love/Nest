using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using System.Globalization;

namespace OpenMind.MindView.Controls;

public partial class MindMapEditor
{
    private TopicStyle CurrentStyle => SelectedNode?.Layout.Style ?? default;

    private Control EmojiPicker(Flyout menu)
    {
        var panel = new StackPanel { Width = 280, Spacing = 6 };
        var emojis = new UniformGrid { Columns = 8 };
        string[] symbols = [
            "😀","😄","😊","😍","😎","🤔","😅","😴",
            "👍","👎","👏","🙌","💪","🙏","🤝","👀",
            "❤️","⭐","🔥","💡","🎯","🚀","🎉","🏆",
            "✅","❌","⚠️","❓","❗","💬","📌","🔔",
            "🕒","📅","📝","📚","📁","📊","🔍","🔧",
            "🌱","🌳","☀️","🌈","☕","🍎","🚲","✈️"
        ];
        foreach (var symbol in symbols)
        {
            var button = Choice(menu, symbol, TopicLabels.Emoji(symbol, 20), CurrentStyle.Emoji == symbol,
                () => SetEmoji(symbol));
            button.Padding = new Thickness(0);
            button.Height = 34;
            emojis.Children.Add(button);
        }
        panel.Children.Add(emojis);
        panel.Children.Add(CustomInput(menu, "其他表情 · Win + .", 32,
            text => SetEmoji(StringInfo.GetNextTextElement(text))));
        panel.Children.Add(Choice(menu, "移除表情", Label("移除表情"), false, () => SetEmoji(null)));
        return panel;
    }

    private void SetEmoji(string? value) =>
        Commands.StyleSelection(s => s with { Emoji = value }, value == null ? "移除表情" : "添加表情");

    private Control BadgePicker(Flyout menu)
    {
        var panel = new StackPanel { Width = 252, Spacing = 6 };
        var badges = new UniformGrid { Columns = 3 };
        string[] labels = ["P1", "P2", "P3", "待办", "进行中", "已完成", "重点", "紧急", "待确认"];
        foreach (var label in labels)
        {
            var button = Choice(menu, label, TopicLabels.Badge(label, PaletteColors),
                CurrentStyle.Badge == label, () => SetBadge(label));
            button.Height = 34;
            badges.Children.Add(button);
        }
        panel.Children.Add(badges);
        panel.Children.Add(CustomInput(menu, "自定义徽标", TopicStyle.MaxBadgeLength, SetBadge));
        panel.Children.Add(Choice(menu, "移除徽标", Label("移除徽标"), false, () => SetBadge(null)));
        return panel;
    }

    private void SetBadge(string? value) =>
        Commands.StyleSelection(s => s with { Badge = value }, value == null ? "移除徽标" : "添加徽标");

    private static Control CustomInput(Flyout menu, string placeholder, int maxLength, Action<string> apply)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 5 };
        var input = new TextBox
        {
            PlaceholderText = placeholder, FontSize = 12, MaxLength = maxLength, MinWidth = 0,
            MinHeight = 28, Height = 30, Padding = new Thickness(7, 3), VerticalContentAlignment = VerticalAlignment.Center
        };
        void Commit()
        {
            if (input.Text?.Trim() is not { Length: > 0 } text) return;
            menu.Hide();
            apply(text);
        }
        var save = QuietButton("应用");
        save.Click += (_, e) => { e.Handled = true; Commit(); };
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || e.Handled) return;
            e.Handled = true;
            Commit();
        };
        Grid.SetColumn(save, 1);
        row.Children.Add(input);
        row.Children.Add(save);
        return row;
    }

    private Control PicturePicker(Flyout menu)
    {
        var panel = new StackPanel { Width = 132, Spacing = 2 };
        if (CurrentStyle.Picture != null)
            panel.Children.Add(Choice(menu, "原图另存为", Label("原图另存为"), false, () => _ = SavePictureAsync(CurrentStyle)));
        var label = CurrentStyle.Picture == null ? "插入图片" : "更换图片";
        panel.Children.Add(Choice(menu, label, Label(label), false, () => _ = ChoosePictureAsync()));
        if (CurrentStyle.Picture != null) panel.Children.Add(Choice(menu, "移除图片", Label("移除图片"), false,
            () => Commands.StyleSelection(s => s.WithPicture(null), "移除图片")));
        return panel;
    }

    internal async Task SavePictureAsync(TopicStyle style)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || style.Picture == null) return;
        try
        {
            var asset = PictureAsset.For(style);
            var ext = System.IO.Path.GetExtension(asset.Path);
            using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "原图另存为", SuggestedFileName = "图片" + ext,
                FileTypeChoices = [new FilePickerFileType("原图") { Patterns = ["*" + ext] }]
            });
            if (file == null) return;
            await using var output = await file.OpenWriteAsync();
            if (output.CanSeek) output.SetLength(0);
            await output.WriteAsync(asset.Bytes);
            Commands.ShowMessage("原图已保存");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Commands.ShowMessage($"保存原图失败，{ex.Message}"); }
    }

    internal async Task ChoosePictureAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var targets = Commands.SelectedNodes;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择图片",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("图片") { Patterns = TopicPictures.FilePickerPatterns }]
            });
            if (files.Count == 0) return;
            using var file = files[0];
            await using var stream = await file.OpenReadAsync();
            var image = await Task.Run(() => TopicPictures.Import(stream));
            if (!targets.SetEquals(Commands.SelectedNodes)) return;
            Commands.StyleSelection(s => s.WithPicture(image), "插入图片");
        }
        catch (OperationCanceledException) { }
        catch (InvalidDataException ex) { Commands.ShowMessage(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            Commands.ShowMessage("图片无法打开，请检查文件后重试");
        }
    }
}
