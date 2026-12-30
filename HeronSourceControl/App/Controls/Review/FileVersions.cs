namespace GitDeck.Desktop;

internal sealed partial class ChangeReview
{
    // Keep the two layers in tree order when switching. Only request a lazy
    // section on an explicit click, and never open a result over a newer selection.
    Control VersionBar(Preview doc)
    {
        var id = doc.File.ID;
        var path = Tip(Label(id.Path, Dim, 12), id.Path);
        path.TextTrimming = TextTrimming.PrefixCharacterEllipsis;
        var versions = Line(2);
        var alternate = scope.Alternate(id);
        foreach (var section in scope.Sections)
        {
            if (section.ID == id.Version)
            {
                versions.Children.Add(Pad(Label(section.ShortTitle, Jade, 12, true), 7, 0));
                continue;
            }
            if (section != alternate) continue;
            if (section.Find(id.Path) == null && section.Load == null)
            {
                if (section.Shelf) versions.Children.Add(Pad(Label(Tr("review.versions.notShelved"), Dim, 12), 7, 0));
                continue;
            }
            var caption = section.Load == null ? section.ShortTitle :
                section.Loading ? Tr("review.versions.loading") :
                section.Status != null ? Tr("review.versions.retryShelf") : Tr("review.versions.findShelf");
            var button = Flat("", async () =>
            {
                var selection = selectionNumber;
                if (section.Load != null) await section.Load();
                if (disposed || !IsLoaded || active != doc || doc.File.ID != id || selection != selectionNumber) return;
                if (scope.Alternate(id)?.Find(id.Path) is { } file) await OpenFile(file, false);
            });
            button.IsEnabled = !section.Loading;
            button.Content = Label(caption, Ink, 12);
            button.Padding = new(7, 2);
            versions.Children.Add(Tip(button, section.Status ?? Tr("review.versions.viewVersion", section.ShortTitle)));
        }
        var bar = Columns("*,Auto", path, versions);
        bar.MinHeight = 27;
        return Pad(bar, 10, 1);
    }

    static Dictionary<FileID, string> TabSuffixes(IEnumerable<ReviewFile> files, ChangeScope scope)
    {
        var result = new Dictionary<FileID, string>();
        foreach (var names in files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (names.Count() < 2) continue;
            var paths = names.GroupBy(f => f.ID.Path).ToArray();
            foreach (var samePath in paths)
            {
                var folder = paths.Length > 1 ? DistinctFolder(samePath.Key, paths.Select(g => g.Key)) : "";
                foreach (var file in samePath)
                {
                    var version = samePath.Count() > 1 ? scope.Section(file.ID.Version)?.ShortTitle : null;
                    result[file.ID] = string.Join(" · ", new[] { folder, version }.Where(s => !string.IsNullOrEmpty(s)));
                }
            }
        }
        return result;
    }

    static string DistinctFolder(string path, IEnumerable<string> siblings)
    {
        var end = path.LastIndexOf('/');
        if (end <= 0) return "/";
        var start = path.LastIndexOf('/', end - 1) + 1;
        while (start > 0)
        {
            var suffix = path[start..];
            if (!siblings.Any(other => other != path && (other == suffix || other.EndsWith("/" + suffix, StringComparison.Ordinal))))
                return path[start..end];
            start = start == 1 ? 0 : path.LastIndexOf('/', start - 2) + 1;
        }
        return "/" + path[..end].TrimStart('/');
    }
}
