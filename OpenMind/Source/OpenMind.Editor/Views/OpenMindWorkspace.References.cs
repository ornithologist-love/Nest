using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using OpenMind.MindView;
using OpenMind.MindView.Controls;
using OpenMind.ViewModels;
using FluentIcons.Common;

namespace OpenMind.Views;

public partial class OpenMindWorkspace
{
    private Control ReferenceFields(MainWindowViewModel vm, MindMapNode node)
    {
        var list = new StackPanel { Spacing = 6 };
        if (node.References.IsDefaultOrEmpty && vm.IsPreview) return list;
        var heading = InspectorLabel(Tr("refs.title"));
        heading.VerticalAlignment = VerticalAlignment.Center;
        var titleGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titleGroup.Children.Add(heading);
        if (!node.References.IsDefaultOrEmpty)
        {
            titleGroup.Children.Add(new TextBlock
            {
                Text = node.References.Length.ToString(),
                Classes = { "textMeta" },
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Children = { titleGroup } };
        if (!vm.IsPreview && !node.References.IsDefaultOrEmpty)
        {
            var add = InspectorButton(Tr("refs.add"), () => _ = EditReferenceAsync(vm, node), Icon.Add, iconOnly: true);
            Grid.SetColumn(add, 1);
            header.Children.Add(add);
        }
        list.Children.Add(header);
        if (node.References.IsDefaultOrEmpty)
        {
            if (!vm.IsPreview)
            {
                var emptyAdd = InspectorButton(Tr("refs.add"), () => _ = EditReferenceAsync(vm, node), Icon.Add);
                emptyAdd.Classes.Add("inspectorEmptyAction");
                list.Children.Add(emptyAdd);
            }
            return list;
        }
        foreach (var item in node.References)
        {
            var text = $"{item.Category} · {item.Label}";
            var iconClass = item.Kind switch
            {
                TopicReferenceKind.MindMap => "refMindMap",
                TopicReferenceKind.Markdown => "refMarkdown",
                _ => "refWeb"
            };
            var iconChip = new Border
            {
                Classes = { "inspectorRefIcon", iconClass },
                Child = new FluentIcons.Avalonia.FluentIcon
                {
                    Icon = MindMapEditor.ReferenceIcon(item),
                    IconSize = IconSize.Size16,
                    Width = 14,
                    Height = 14,
                    FontSize = 14,
                    IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            var meta = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            meta.Children.Add(new TextBlock
            {
                Text = item.Label,
                FontSize = 12,
                FontWeight = FontWeight.Medium,
                TextTrimming = TextTrimming.CharacterEllipsis,
                [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("FgPrimaryBrush")
            });
            meta.Children.Add(new TextBlock
            {
                Text = ReferenceSubtitle(item),
                Classes = { "textMeta" },
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(meta, 1);
            var open = new Button
            {
                Classes = { "workbenchAction", "inspectorRefMain" },
                Content = new Grid { ColumnDefinitions = new("Auto,*"), ColumnSpacing = 8, Children = { iconChip, meta } }
            };
            Avalonia.Automation.AutomationProperties.SetName(open, text);
            ToolTip.SetTip(open, $"{text}\n{item.Target}");
            open.Click += (_, _) => _ = OpenReferenceAsync(node, item);

            var row = new Grid { ColumnDefinitions = new("*,Auto,Auto"), ColumnSpacing = 2, Children = { open } };
            if (!vm.IsPreview)
            {
                var edit = InspectorButton(Tr("refs.editNamed", item.Label), () => _ = EditReferenceAsync(vm, node, item), Icon.Edit, iconOnly: true);
                edit.Classes.Add("inspectorRefTool");
                Add(1, edit);
                var remove = InspectorButton(Tr("refs.removeNamed", item.Label), () => vm.ChangeTopicReference(node, item, null), Icon.Dismiss, iconOnly: true);
                remove.Classes.Add("inspectorRemove");
                remove.Classes.Add("inspectorRefTool");
                Add(2, remove);
            }
            list.Children.Add(new Border { Classes = { "inspectorRefCard" }, Child = row });
            void Add(int column, Button button) { Grid.SetColumn(button, column); row.Children.Add(button); }
        }
        return list;
    }

    private static string ReferenceSubtitle(TopicReference item)
    {
        if (item.Kind == TopicReferenceKind.Web)
        {
            return TopicReference.WebAddress(item.Target) is { } uri ? $"{item.Category} · {uri.Host}" : item.Category;
        }
        var file = Path.GetFileName(item.Target);
        return string.IsNullOrEmpty(file) || string.Equals(Path.GetFileNameWithoutExtension(file), item.Label, StringComparison.OrdinalIgnoreCase)
            ? item.Category
            : $"{item.Category} · {file}";
    }

    private async Task OpenReferenceAsync(MindMapNode node, TopicReference item)
    {
        if (_viewModel is not { } vm || !item.IsValid) return;
        if (item.Kind == TopicReferenceKind.Web)
        {
            if (TopicReference.WebAddress(item.Target) is { } address) await TopicLinkPreview.OpenAsync(this, address, vm.ShowMessage);
            return;
        }
        var originatingTab = vm.ActiveDocumentTab;
        var document = vm.CurrentFilePath;
        var path = TopicReference.ResolveFile(item, document);
        if (path != null && await Task.Run(() => File.Exists(path)))
        {
            if (vm.ActiveDocumentTab == originatingTab) await vm.OpenTopicReferenceFileAsync(path);
            return;
        }
        if (vm.ActiveDocumentTab != originatingTab) return;
        vm.ShowMessage(Tr("refs.missing", item.Label));
        if (!vm.IsPreview) await EditReferenceAsync(vm, node, item, missing: true);
    }

    private async Task EditReferenceAsync(MainWindowViewModel vm, MindMapNode node, TopicReference? item = null, bool missing = false)
    {
        if (vm.IsPreview || TopLevel.GetTopLevel(this) is not Window owner) return;
        var target = new TextBox
        {
            Text = item?.Target,
            PlaceholderText = Tr("refs.targetPlaceholder"),
            MaxLength = 4096,
            Classes = { "workbenchField" }
        };
        var title = new TextBox
        {
            Text = item?.Label,
            PlaceholderText = Tr("refs.labelPlaceholder"),
            MaxLength = 120,
            Classes = { "workbenchField" }
        };
        var feedback = new TextBlock
        {
            Text = missing ? Tr("refs.missingHint") : Tr("refs.keepHint"),
            Classes = { "textMeta" },
            TextWrapping = TextWrapping.Wrap
        };
        var dialog = new Window
        {
            Title = missing ? Tr("refs.relocate") : item == null ? Tr("refs.add") : Tr("refs.edit"),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            [!Window.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("BgSurfaceBrush")
        };
        InstallEditorStyles(dialog.Styles);
        var browse = new Button { Content = Tr("common.browse"), Classes = { "contentButton", "buttonSecondary" }, VerticalAlignment = VerticalAlignment.Stretch };
        browse.Click += async (_, _) =>
        {
            try
            {
                var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
                {
                    Title = Tr("refs.pickFile"), FileTypeFilter = [new FilePickerFileType(Tr("refs.fileTypes")) { Patterns = ["*.omind", "*.md", "*.markdown"] }]
                });
                if (files.FirstOrDefault() is { } file)
                {
                    using (file) target.Text = file.TryGetLocalPath();
                }
            }
            catch (Exception ex) { feedback.Text = Tr("refs.pickFailed", ex.Message); }
        };
        Grid.SetColumn(browse, 1);
        var targetRow = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 6, Children = { target, browse } };
        var save = new Button { Content = Tr("refs.save"), Classes = { "contentButton", "buttonPrimary" }, IsDefault = true };
        var cancel = new Button { Content = Tr("common.cancel"), Classes = { "contentButton", "buttonSecondary" }, IsCancel = true };
        save.Click += (_, _) =>
        {
            if (TopicReference.Create(target.Text, title.Text) is not { } result)
            {
                feedback.Text = Tr("refs.invalid");
                return;
            }
            if (result.Kind != TopicReferenceKind.Web && !File.Exists(result.Target)) { feedback.Text = Tr("refs.notFound"); return; }
            dialog.Close(result);
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(20, 18),
            Spacing = 12,
            Children =
            {
                new StackPanel { Spacing = 5, Children = { InspectorLabel(Tr("refs.target")), targetRow } },
                new StackPanel { Spacing = 5, Children = { InspectorLabel(Tr("refs.label")), title } },
                feedback,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8,
                    Margin = new Thickness(0, 4, 0, 0),
                    Children = { cancel, save }
                }
            }
        };
        if (await dialog.ShowDialog<TopicReference?>(owner) is { } edited) vm.ChangeTopicReference(node, item, edited);
    }
}
