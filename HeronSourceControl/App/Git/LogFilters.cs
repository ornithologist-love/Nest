namespace GitDeck.Desktop;

internal sealed partial class WorkspaceView
{
    readonly Dictionary<string, string> authors = new(StringComparer.OrdinalIgnoreCase);
    Action updateFilters = () => { };
    string? dateLabel;

    Control LogToolbar(Button more)
    {
        var filters = new WrapPanel { VerticalAlignment = V.Center };
        var refresh = new List<Action>();
        void Filter(string caption, Func<string?> active, Action<Control> open, Action clear, int maxWidth = 98)
        {
            var label = Label(caption, Ink, 12);
            label.MaxWidth = maxWidth;
            var button = Flat("", () => { });
            var arrow = Icons.Create(IconId.ChevronDown, 11, Dim);
            button.Content = Line(4, label, arrow);
            button.Click += (_, _) => open(button);
            var remove = Tool(IconId.Close, Tr("console.clear") + " · " + caption, clear, 11);
            var chip = Pad(Line(0, button, remove), 0, 0);
            chip.Margin = new(2, 1);
            filters.Children.Add(chip);
            refresh.Add(() =>
            {
                var value = active();
                label.Text = value ?? caption;
                label.Foreground = value == null ? Ink : Jade;
                chip.Background = value == null ? Brushes.Transparent : Selection;
                remove.IsVisible = value != null;
                arrow.IsVisible = value == null;
                Tip(button, value == null ? caption : caption + " · " + value);
            });
        }
        Filter("HEAD", () => logRef.Name == "HEAD" ? null : logRef.Label, SelectLogRef, () => SetRef(new(Target, "HEAD", "HEAD")), 126);
        Filter(Tr("log.filter.author"), () => author, SelectAuthor, () => SetAuthor(null));
        Filter(Tr("log.filter.date"), () => dateLabel, SelectDate, () => SetDate(null, null, null));
        Filter(Tr("submodules.path"), () => filterPath, SelectLogPath, () => SetPath(null), 137);
        var reset = Tool(IconId.ClearAll, Tr("log.filter.resetFilters"), ClearLogFilters);
        var side = Tool(IconId.Branch, Tr("log.filter.branchesSidebar"), ToggleLogBranches);
        updateFilters = () =>
        {
            foreach (var apply in refresh) apply();
        };
        updateFilters();
        return Bar(new FilterBar(side, query, filters, reset, more));
    }

    sealed class FilterBar : Grid
    {
        readonly Control filters;
        public FilterBar(Control side, TextBox search, Control filters, Control reset, Control more)
        {
            this.filters = filters;
            ColumnDefinitions = new("32,*,Auto,Auto,Auto");
            RowDefinitions = new("Auto,Auto");
            foreach (var item in new[] { side, search, filters, reset, more })
            {
                SetColumn(item, Children.Count);
                Children.Add(item);
            }
        }
        protected override Size MeasureOverride(Size size)
        {
            filters.Measure(Size.Infinity);
            bool wrap = size.Width < filters.DesiredSize.Width + 245;
            SetRow(filters, wrap ? 1 : 0);
            SetColumn(filters, wrap ? 0 : 2);
            SetColumnSpan(filters, wrap ? 5 : 1);
            return base.MeasureOverride(size);
        }
    }

    static bool Matches(string value, string search) => value.Contains(search, StringComparison.OrdinalIgnoreCase);

    void SelectLogRef(Control anchor)
    {
        var root = Target;
        var panel = new ChoicePanel(host, Tr("log.filter.searchBranchesAndTags"));
        var choices = new List<Choice>();
        void Add(string? name, string title, string kind, IconId icon)
        {
            choices.Add(new(title, () => SetRef(new(root, name, title)), kind, logRef.Name == name, icon));
        }
        Add(null, Tr("log.filter.allBranches"), "", IconId.Branch);
        Add("HEAD", "HEAD", root.Branch, IconId.Target);
        foreach (var b in root.Branches.OrderByDescending(b => b.IsCurrent).ThenBy(b => b.Kind).ThenBy(b => b.Name, Paths))
            Add(b.FullRef, b.Name, b.Kind == BranchKind.Local ? Tr("branches.section.local") : Tr("branches.section.remote"), IconId.Branch);
        foreach (var tag in root.Tags) Add("refs/tags/" + tag.Name, tag.Name, Tr("log.filter.tag"), IconId.Tag);
        panel.Changed = text => panel.Show(choices.Where(c => Matches(c.Text, text)));
        panel.Changed("");
        host.ShowDropdown(anchor, panel, panel.Search, 398);
    }

    void SelectAuthor(Control anchor)
    {
        var panel = new ChoicePanel(host, Tr("log.filter.searchNameOrEmail"));
        panel.Changed = text =>
        {
            var results = new List<Choice>();
            if (text.Length == 0)
                results.Add(new(Tr("log.filter.allAuthors"), () => SetAuthor(null), Current: author == null));
            foreach (var (name, email) in authors.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
                if (Matches(name, text) || Matches(email, text))
                    results.Add(new(name, () => SetAuthor(name), email, author == name));
            if (text.Length != 0 && !authors.ContainsKey(text))
                results.Add(new(text, () => SetAuthor(text), Tr("log.filter.useTypedText"), Icon: IconId.Search));
            panel.Show(results);
        };
        panel.Changed("");
        host.ShowDropdown(anchor, panel, panel.Search, 341);
    }

    void SetAuthor(string? name)
    {
        author = name;
        updateFilters();
        ReloadLog();
    }

    void SelectDate(Control anchor)
    {
        var options = Stack(2);
        Button? selected = null;
        foreach (var (days, key) in new[] { (0, "all"), (1, "day"), (7, "week"), (30, "month"), (365, "year") })
        {
            var title = days == 0 ? Tr("log.filter.allDates") : Tr("log.filter.date." + key);
            bool current = days == 0 ? dateLabel == null : dateLabel == title;
            var button = Flat("", () =>
            {
                host.HideDropdown(true);
                SetDate(days == 0 ? null : DateTimeOffset.Now.AddDays(-days).ToUnixTimeSeconds(), null, days == 0 ? null : title);
            });
            button.HorizontalAlignment = H.Stretch;
            button.HorizontalContentAlignment = H.Stretch;
            button.Content = Columns("22,*", current ? Icons.Create(IconId.Check, 14, Jade) : new Border(),
                Label(title, current ? Jade : Ink, 12, current));
            if (current) { button.Background = Selection; selected = button; }
            options.Children.Add(button);
        }
        var today = DateTime.Today;
        CalendarDatePicker Field(long? value, DateTime fallback) => new()
        {
            SelectedDate = value.HasValue ? DateTimeOffset.FromUnixTimeSeconds(value.Value).LocalDateTime.Date : fallback,
            SelectedDateFormat = CalendarDatePickerFormat.Custom, CustomDateFormatString = "yyyy-MM-dd",
            HorizontalAlignment = H.Stretch, MinWidth = 0, Background = Chrome, Foreground = Ink, BorderBrush = Rule,
        };
        var start = Field(since, today.AddMonths(-1));
        var end = Field(until, today);
        var error = Label("", Red, 12);
        var apply = Btn(Tr("merge.apply"), () =>
        {
            if (start.SelectedDate is not { } a || end.SelectedDate is not { } b || a.Date > b.Date)
            {
                error.Text = Tr("log.filter.checkDateRange");
                return;
            }
            host.HideDropdown(true);
            SetDate(new DateTimeOffset(a.Date).ToUnixTimeSeconds(), new DateTimeOffset(b.Date.AddDays(1)).ToUnixTimeSeconds() - 1,
                a.Date == b.Date ? $"{a:yyyy-MM-dd}" : $"{a:yyyy-MM-dd} – {b:yyyy-MM-dd}");
        }, true);
        var range = Stack(6, Label(Tr("log.filter.customRange"), Dim, 12),
            Columns("*,24,*", start, Pad(Label("–", Dim), 7, 0), end), Columns("*,Auto", error, apply));
        var content = Stack(5, options, new Border { Height = 1, Background = Rule }, Pad(range, 6, 5));
        host.ShowDropdown(anchor, content, selected ?? apply, 365);
    }

    void SetDate(long? from, long? to, string? label)
    {
        (since, until, dateLabel) = (from, to, label);
        updateFilters();
        ReloadLog();
    }

    void SetPath(string? value)
    {
        filterPath = Empty(value?.Replace('\\', '/').TrimEnd('/'));
        updateFilters();
        ReloadLog();
    }

    void SelectLogPath(Control anchor)
    {
        var root = Target;
        var panel = new ChoicePanel(host, Tr("log.filter.enterAPathToBrowse"), filterPath);
        var cache = new Dictionary<string, (string Name, bool Folder)[]>(Paths);
        int version = 0;
        void Browse(string value)
        {
            panel.Search.Text = value + "/";
            panel.Search.CaretIndex = panel.Search.Text.Length;
            panel.Search.Focus();
        }
        async Task Suggest(string input)
        {
            int request = ++version;
            string text = input.Replace('\\', '/');
            if (Path.IsPathFullyQualified(text))
            {
                try { text = Path.GetRelativePath(root.Folder, text).Replace('\\', '/'); }
                catch (ArgumentException) { panel.Show([], Tr("log.filter.invalidPath")); return; }
            }
            if (text == ".") text = "";
            int split = text.LastIndexOf('/') + 1;
            string prefix = text[..split], part = text[split..];
            var rows = new List<Choice>();
            if (text == "") rows.Add(new(Tr("log.filter.allPaths"), () => SetPath(null), Current: filterPath == null));
            else rows.Add(new(text, () => SetPath(text), Tr("log.filter.filterByPath"), Icon: IconId.Search));
            if (Path.IsPathRooted(text) || text.Split('/').Any(p => p == ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            {
                panel.Show([], Tr("log.filter.useAPathInsideThis"));
                return;
            }
            if (!cache.TryGetValue(prefix, out var names))
            {
                panel.Show(rows);
                try
                {
                    var folder = root.Resolve(prefix);
                    names = await Task.Run(() => new DirectoryInfo(folder).EnumerateFileSystemInfos()
                        .Where(f => !f.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                        .Select(f => (f.Name, Folder: f is DirectoryInfo))
                        .OrderByDescending(f => f.Folder).ThenBy(f => f.Name, Paths).ToArray());
                    cache[prefix] = names;
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException) { return; }
                if (disposed || request != version || root != Target) return;
            }
            foreach (var (name, folder) in names)
            {
                if (!Matches(name, part)) continue;
                var path = prefix + name;
                rows.Add(new(name, () => SetPath(path), "", path == filterPath, folder ? IconId.Folder : IconId.File,
                    folder ? () => Browse(path) : null));
            }
            panel.Show(rows);
        }
        panel.Changed = text => _ = Guard(() => Suggest(text), host);
        panel.Changed(filterPath ?? "");
        host.ShowDropdown(anchor, panel, panel.Search, 390);
    }
}
