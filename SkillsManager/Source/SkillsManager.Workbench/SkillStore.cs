using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SkillsManager;

internal sealed record Agent(string Name, string Root);
internal sealed record Skill(string Name, string Folder, string Hash);
internal sealed record Snapshot(Dictionary<string, Skill> Skills, List<string> Warnings, HashSet<string>? Ambiguous = null);
internal sealed record Receipt(string Hash, string? Backup);
internal sealed record SkillFileEntry(string RelativePath, bool IsDirectory, long SizeBytes);
internal sealed record BackupEntry(string SkillName, string Folder, DateTimeOffset TimestampUtc, int FileCount);

internal sealed class Settings
{
    public string? Source { get; set; }
    public Dictionary<string, string> CustomAgents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SourceBaselines { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double? SidebarWidth { get; set; }
    public string? Language { get; set; }
    internal static string DataRoot => Environment.GetEnvironmentVariable("HERON_SKILLS_MANAGER_DATA_DIR") is { } root && Path.IsPathFullyQualified(root)
        ? Path.GetFullPath(root)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nest", "SkillsManager");
    internal static string DefaultSourceRoot => Path.Combine(DataRoot, "Library");
    internal string SourceRoot => string.IsNullOrWhiteSpace(Source) ? DefaultSourceRoot : SkillStore.Full(Source);
    private static string FileName => Path.Combine(DataRoot, "settings.json");

    public static Settings Load() => File.Exists(FileName)
        ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(FileName)) ?? new() : new();

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileName)!);
        var temporary = FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FileName, true);
        }
        finally { File.Delete(temporary); }
    }

    internal string? GetSourceBaseline(string targetRoot, string name) =>
        SourceBaselines.GetValueOrDefault(SkillStore.Key(SourceRoot, targetRoot, name));

    internal void RecordTransfer(string targetRoot, string name, string hash, bool fromSource)
    {
        if (fromSource) SourceBaselines[SkillStore.Key(SourceRoot, targetRoot, name)] = hash;
    }

    public IEnumerable<Agent> Agents()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Home(string path) => Path.Combine(home, path);
        var codex = Environment.GetEnvironmentVariable("CODEX_HOME");
        var claude = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Codex"] = Path.Combine(string.IsNullOrWhiteSpace(codex) ? Home(".codex") : codex, "skills"),
            ["Claude Code"] = Path.Combine(string.IsNullOrWhiteSpace(claude) ? Home(".claude") : claude, "skills"),
            ["CodeBuddy Code"] = Path.Combine(home, ".codebuddy", "skills"),
            ["Cursor"] = Path.Combine(home, ".cursor", "skills"),
            ["Heron"] = Path.Combine(home, ".heron-ai", ".agents", "skills"),
            ["Antigravity (AGY)"] = Path.Combine(home, ".gemini", "config", "skills"),
            ["AGENTS"] = Path.Combine(home, ".agents", "skills")
        };
        foreach (var (name, root) in CustomAgents) defaults[name] = root;
        return defaults.Select(pair => new Agent(pair.Key, pair.Value));
    }
}

internal static class SkillStore
{
    private static readonly StringComparison Comparison = StringComparison.OrdinalIgnoreCase;
    internal static string Full(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    private static bool Within(string path, string root) => path.Equals(root, Comparison) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, Comparison);
    internal static bool Overlaps(string left, string right) => Within(Full(left), Full(right)) || Within(Full(right), Full(left));
    internal static string Key(string sourceRoot, string targetRoot, string name) =>
        $"{Full(sourceRoot).ToUpperInvariant()}|{Full(targetRoot).ToUpperInvariant()}|{name.ToUpperInvariant()}";

    internal static string Status(Skill? source, Skill? target, string? baseline) => (source, target) switch
    {
        (null, null) => "未安装",
        (null, _) => "未纳管",
        (_, null) => "未安装",
        _ when source.Hash == target.Hash => "与源一致",
        _ when target.Hash == baseline => "可更新",
        _ when source.Hash == baseline => "目标有本地修改",
        _ when baseline is not null => "冲突 · 两边都有改动",
        _ => "内容不同 · 新旧未知"
    };

    // Only operate on regular files and directories. Do not follow junctions or symlinks.
    internal static void CheckPath(string path)
    {
        for (string? current = Full(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try { RejectLink(current, File.GetAttributes(current)); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void RejectLink(string path, FileAttributes attributes)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException(Tr("store.rejectLink", path));
    }

    internal static Snapshot Scan(string? root, bool recursive = false)
    {
        var skills = new Dictionary<string, Skill>(StringComparer.OrdinalIgnoreCase);
        List<string> warnings = [];
        HashSet<string> duplicates = new(StringComparer.OrdinalIgnoreCase);
        if (root is null) return new(skills, warnings, duplicates);
        try { CheckPath(root); if (Directory.Exists(root)) Visit(Full(root), true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { warnings.Add(e.Message); }
        return new(skills, warnings, duplicates);

        void Visit(string folder, bool first)
        {
            try
            {
                CheckPath(folder);
                if ((!first || recursive) && File.Exists(Path.Combine(folder, "SKILL.md")))
                {
                    var skill = Read(folder);
                    if (duplicates.Contains(skill.Name)) return;
                    if (!skills.TryAdd(skill.Name, skill))
                    {
                        warnings.Add(Tr("store.duplicateSkill", skills[skill.Name].Folder, folder));
                        skills.Remove(skill.Name);
                        duplicates.Add(skill.Name);
                    }
                    return;
                }
                if (!first && !recursive) return;
                foreach (var sub in Directory.EnumerateDirectories(folder))
                    if (!Path.GetFileName(sub).StartsWith('.')) Visit(sub, false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            { warnings.Add(e.Message); }
        }
    }

    internal static Skill Read(string folder)
    {
        CheckPath(folder);
        var name = Path.GetFileName(Full(folder));
        if (name.Length == 0 || name.StartsWith('.') || name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !File.Exists(Path.Combine(folder, "SKILL.md")))
            throw new IOException(Tr("store.invalidSkillFolder", folder));
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in Entries(folder).OrderBy(x => x.Relative, StringComparer.Ordinal))
        {
            combined.AppendData(Encoding.UTF8.GetBytes((entry.Directory ? "D" : "F") + entry.Relative + "\0"));
            if (!entry.Directory)
            {
                using var stream = File.OpenRead(Path.Combine(folder, entry.Relative));
                combined.AppendData(SHA256.HashData(stream));
            }
        }
        return new(name, Full(folder), Convert.ToHexString(combined.GetHashAndReset()));
    }

    private static IEnumerable<(string Relative, bool Directory)> Entries(string root)
    {
        return List(root);
        IEnumerable<(string, bool)> List(string parent)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(parent))
            {
                if (Path.GetFileName(path) is ".git" or "__pycache__" or "Thumbs.db" or ".DS_Store") continue;
                var attributes = File.GetAttributes(path);
                RejectLink(path, attributes);
                var directory = (attributes & FileAttributes.Directory) != 0;
                yield return (Path.GetRelativePath(root, path).Replace('\\', '/'), directory);
                if (directory)
                    foreach (var entry in List(path)) yield return entry;
            }
        }
    }

    internal static IReadOnlyList<SkillFileEntry> ListFiles(string folder)
    {
        CheckPath(folder);
        if (!Directory.Exists(folder)) return [];
        var root = Full(folder);
        return Entries(root)
            .OrderBy(e => e.Relative, StringComparer.OrdinalIgnoreCase)
            .Select(e =>
            {
                long size = 0;
                if (!e.Directory)
                {
                    try { size = new FileInfo(Path.Combine(root, e.Relative)).Length; }
                    catch (IOException) { }
                }
                return new SkillFileEntry(e.Relative, e.Directory, size);
            })
            .ToArray();
    }

    internal static IReadOnlyList<BackupEntry> ListBackups(string backupRoot)
    {
        if (!Directory.Exists(backupRoot)) return [];
        try { CheckPath(backupRoot); }
        catch { return []; }
        var items = new List<BackupEntry>();
        foreach (var stampDir in Directory.EnumerateDirectories(backupRoot))
        {
            try
            {
                CheckPath(stampDir);
                var stampName = Path.GetFileName(stampDir);
                DateTimeOffset timestamp;
                if (stampName.Length >= 15 &&
                    DateTimeOffset.TryParseExact(stampName[..15], "yyyyMMdd-HHmmss",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    timestamp = parsed;
                }
                else
                {
                    timestamp = new DateTimeOffset(Directory.GetLastWriteTimeUtc(stampDir), TimeSpan.Zero);
                }
                foreach (var skillDir in Directory.EnumerateDirectories(stampDir))
                {
                    if (!File.Exists(Path.Combine(skillDir, "SKILL.md"))) continue;
                    var count = 0;
                    try { count = Entries(skillDir).Count(e => !e.Directory); }
                    catch { }
                    items.Add(new BackupEntry(Path.GetFileName(skillDir), Full(skillDir), timestamp, count));
                }
            }
            catch { }
        }
        return items.OrderByDescending(b => b.TimestampUtc).ToArray();
    }

    internal static IReadOnlyList<(string Path, string State)> Differences(Skill incoming, Skill existing)
    {
        var left = Files(incoming);
        var right = Files(existing);
        return left.Keys.Union(right.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(path => left.GetValueOrDefault(path) != right.GetValueOrDefault(path))
            .Select(path => (path, !right.ContainsKey(path) ? "新增" : !left.ContainsKey(path) ? "移除" : "修改")).ToArray();

        static Dictionary<string, string> Files(Skill skill)
        {
            if (Read(skill.Folder).Hash != skill.Hash) throw new IOException(Tr("store.versionChanged"));
            return Entries(skill.Folder).ToDictionary(e => e.Relative, e =>
            {
                if (e.Directory) return "目录";
                using var stream = File.OpenRead(Path.Combine(skill.Folder, e.Relative));
                return Convert.ToHexString(SHA256.HashData(stream));
            }, StringComparer.Ordinal);
        }
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var (relative, directory) in Entries(source))
        {
            var path = Path.Combine(destination, relative);
            if (directory) Directory.CreateDirectory(path);
            else File.Copy(Path.Combine(source, relative), path);
        }
    }

    internal static string ValidateName(string name)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9]+(?:-[a-z0-9]+)*$") || name.Length > 64 ||
            System.Text.RegularExpressions.Regex.IsMatch(name, "^(con|prn|aux|nul|com[1-9]|lpt[1-9])$"))
            throw new IOException(Tr("store.invalidName"));
        return name;
    }

    internal static Receipt SaveText(string root, string name, string text, Skill? expected, string backupRoot)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new IOException(Tr("store.emptySkillMd"));
        if (expected is null) ValidateName(name);
        else if (expected.Name != name || !Full(Path.Combine(root, name)).Equals(expected.Folder, Comparison))
            throw new IOException(Tr("store.editMismatch"));
        var staging = Path.Combine(Path.GetTempPath(), "nest-skills-edit-" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(staging, name);
        try
        {
            if (expected is null) Directory.CreateDirectory(folder);
            else
            {
                if (Read(expected.Folder).Hash != expected.Hash) throw new IOException(Tr("store.skillChanged"));
                Copy(expected.Folder, folder);
                if (Read(folder).Hash != expected.Hash) throw new IOException(Tr("store.copyChanged"));
            }
            File.WriteAllText(Path.Combine(folder, "SKILL.md"), text);
            return Install(Read(folder), root, backupRoot, expected);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    internal static string Remove(Skill expected, string root, string backupRoot)
    {
        var folder = Path.Combine(Full(root), expected.Name);
        if (!folder.Equals(expected.Folder, Comparison) || Overlaps(folder, backupRoot))
            throw new IOException(Tr("store.removeInvalid"));
        CheckPath(backupRoot);
        Verify();
        var id = Guid.NewGuid().ToString("N");
        var backup = Path.Combine(backupRoot, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{id}", expected.Name);
        Copy(folder, backup);
        if (Read(backup).Hash != expected.Hash) throw new IOException(Tr("store.backupVerifyRemove"));
        Verify();
        var retired = Path.Combine(root, ".nest-removed-" + id);
        Directory.Move(folder, retired);
        try { Directory.Delete(retired, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return backup;

        void Verify()
        {
            if (Read(folder).Hash != expected.Hash) throw new IOException(Tr("store.targetChanged"));
        }
    }

    internal static Receipt Install(Skill source, string destinationRoot, string backupRoot, Skill? expected)
    {
        var destination = Path.Combine(Full(destinationRoot), source.Name);
        if (Overlaps(source.Folder, destination) || Overlaps(backupRoot, destination) || Within(Full(backupRoot), source.Folder))
            throw new IOException(Tr("store.overlap"));
        CheckPath(destination);
        CheckPath(backupRoot);
        if (Read(source.Folder).Hash != source.Hash) throw new IOException(Tr("store.sourceChanged"));
        VerifyTarget();
        if (expected?.Hash == source.Hash) return new(source.Hash, null);
        Directory.CreateDirectory(destinationRoot);
        var id = Guid.NewGuid().ToString("N");
        var work = Path.Combine(destinationRoot, ".nest-sync-" + id);
        var staged = Path.Combine(work, "new", source.Name);
        var previous = Path.Combine(work, "previous");
        string? backup = null;
        var preserve = false;
        try
        {
            Copy(source.Folder, staged);
            if (Read(staged).Hash != source.Hash) throw new IOException(Tr("store.sourceCopyChanged"));
            VerifyTarget();
            if (expected is not null)
            {
                backup = Path.Combine(backupRoot, $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{id}", source.Name);
                Copy(destination, backup);
                if (Read(backup).Hash != expected.Hash) throw new IOException(Tr("store.backupVerifyReplace"));
                VerifyTarget();
                Directory.Move(destination, previous);
            }
            try { Directory.Move(staged, destination); }
            catch (Exception error)
            {
                if (expected is not null)
                {
                    try { Directory.Move(previous, destination); }
                    catch (Exception restore)
                    {
                        preserve = true;
                        throw new IOException(Tr("store.installRestoreFailed", previous, backup ?? "", restore.Message), error);
                    }
                }
                throw;
            }
            return new(source.Hash, backup);
        }
        finally
        {
            if (!preserve && Directory.Exists(work))
            {
                try { Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        void VerifyTarget()
        {
            CheckPath(destination);
            if (File.Exists(destination) || Directory.Exists(destination) != (expected is not null) ||
                (expected is not null && Read(destination).Hash != expected.Hash))
                throw new IOException(Tr("store.targetInvalid", destination));
        }
    }
}

