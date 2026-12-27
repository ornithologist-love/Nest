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
            var remove = Tool(IconId.Close, T("清除", "Clear") + " · " + caption, clear, 11);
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
        Filter(T("作者", "Author"), () => author, SelectAuthor, () => SetAuthor(null));
        Filter(T("日期", "Date"), () => dateLabel, SelectDate, () => SetDate(null, null, null));
        Filter(T("路径", "Path"), () => filterPath, SelectLogPath, () => SetPath(null), 137);
        var reset = Tool(IconId.ClearAll, T("重置筛选", "Reset filters"), ClearLogFilters);
        var side = Tool(IconId.Branch, T("分支侧栏", "Branches sidebar"), ToggleLogBranches);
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
        var panel = new ChoicePanel(host, T("搜索本地分支、远程分支或标签", "Search branches and tags"));
        var choices = new List<Choice>();
        void Add(string? name, string title, string kind, IconId icon)
        {
            choices.Add(new(title, () => SetRef(new(root, name, title)), kind, logRef.Name == name, icon));
        }
        Add(null, T("全部分支", "All branches"), "", IconId.Branch);
        Add("HEAD", "HEAD", root.Branch, IconId.Target);
        foreach (var b in root.Branches.OrderByDescending(b => b.IsCurrent).ThenBy(b => b.Kind).ThenBy(b => b.Name, Paths))
            Add(b.FullRef, b.Name, b.Kind == BranchKind.Local ? T("本地", "Local") : T("远程", "Remote"), IconId.Branch);
        foreach (var tag in root.Tags) Add("refs/tags/" + tag.Name, tag.Name, T("标签", "Tag"), IconId.Tag);
        panel.Changed = text => panel.Show(choices.Where(c => Matches(c.Text, text)));
        panel.Changed("");
        host.ShowDropdown(anchor, panel, panel.Search, 398);
    }

    void SelectAuthor(Control anchor)
    {
        var panel = new ChoicePanel(host, T("搜索姓名或邮箱", "Search name or email"));
        panel.Changed = text =>
        {
            var results = new List<Choice>();
            if (text.Length == 0)
                results.Add(new(T("全部作者", "All authors"), () => SetAuthor(null), Current: author == null));
            foreach (var (name, email) in authors.OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase))
                if (Matches(name, text) || Matches(email, text))
                    results.Add(new(name, () => SetAuthor(name), email, author == name));
            if (text.Length != 0 && !authors.ContainsKey(text))
                results.Add(new(text, () => SetAuthor(text), T("按输入筛选", "Use typed text"), Icon: IconId.Search));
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
            var title = days == 0 ? T("不限日期", "All dates") : Tr("log.filter.date." + key);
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
        var apply = Btn(T("应用", "Apply"), () =>
        {
            if (start.SelectedDate is not { } a || end.SelectedDate is not { } b || a.Date > b.Date)
            {
                error.Text = T("请检查起止日期", "Check date range");
                return;
            }
            host.HideDropdown(true);
            SetDate(new DateTimeOffset(a.Date).ToUnixTimeSeconds(), new DateTimeOffset(b.Date.AddDays(1)).ToUnixTimeSeconds() - 1,
                a.Date == b.Date ? $"{a:yyyy-MM-dd}" : $"{a:yyyy-MM-dd} – {b:yyyy-MM-dd}");
        }, true);
        var range = Stack(6, Label(T("自定义范围", "Custom range"), Dim, 12),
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
        var panel = new ChoicePanel(host, T("输入路径，回车筛选，→ 浏览目录", "Enter a path, → to browse"), filterPath);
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
                catch (ArgumentException) { panel.Show([], T("无效路径", "Invalid path")); return; }
            }
            if (text == ".") text = "";
            int split = text.LastIndexOf('/') + 1;
            string prefix = text[..split], part = text[split..];
            var rows = new List<Choice>();
            if (text == "") rows.Add(new(T("全部路径", "All paths"), () => SetPath(null), Current: filterPath == null));
            else rows.Add(new(text, () => SetPath(text), T("按路径筛选", "Filter by path"), Icon: IconId.Search));
            if (Path.IsPathRooted(text) || text.Split('/').Any(p => p == ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            {
                panel.Show([], T("请输入当前仓库内的路径", "Use a path inside this repository"));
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
