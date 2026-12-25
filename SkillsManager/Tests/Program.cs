using SkillsManager;

var sandbox = Path.Combine(Path.GetTempPath(), "nest-skills-smoke-" + Guid.NewGuid().ToString("N"));
try
{
    var upstream = Path.Combine(sandbox, "source", "skills", "tools", "example");
    var library = Path.Combine(sandbox, "library");
    var agent = Path.Combine(sandbox, "agent");
    var backupRoot = Path.Combine(library, ".backups");
    var installedPath = Path.Combine(agent, "example");
    Directory.CreateDirectory(Path.Combine(upstream, "references"));
    File.WriteAllText(Path.Combine(upstream, "SKILL.md"), "sample");
    File.WriteAllText(Path.Combine(upstream, "references", "guide.md"), "v1");
    var first = SkillStore.Scan(Path.Combine(sandbox, "source"), true).Skills["example"];
    Check(!SkillStore.Scan(agent).Skills.ContainsKey("example"), "empty agent");
    SkillStore.Install(first, library, backupRoot, null);
    var local = SkillStore.Scan(library).Skills["example"];
    Check(first.Hash == local.Hash, "import content verified");
    SkillStore.Install(local, agent, backupRoot, null);
    var installed = SkillStore.Scan(agent).Skills["example"];
    Check(SkillStore.Status(first, installed, null) == "与源一致", "same version");
    File.WriteAllText(Path.Combine(upstream, "references", "guide.md"), "v2");
    var second = SkillStore.Read(upstream);
    Check(SkillStore.Status(second, installed, first.Hash) == "可更新", "reference-only change detected");
    Check(SkillStore.Status(second, installed, null).Contains("新旧未知"), "different without history");
    File.WriteAllText(Path.Combine(installedPath, "extra.txt"), "local edit");
    var modified = SkillStore.Read(installedPath);
    Check(SkillStore.Status(first, modified, first.Hash) == "目标有本地修改", "target-only changes");
    Check(SkillStore.Status(second, modified, first.Hash).StartsWith("冲突"), "concurrent changes");
    ExpectFailure(() => SkillStore.Install(second, agent, backupRoot, installed));
    Check(File.Exists(Path.Combine(installedPath, "extra.txt")), "changed target not overwritten");
    var receipt = SkillStore.Install(second, agent, backupRoot, modified);
    Check(receipt.Backup is not null && SkillStore.Read(receipt.Backup).Hash == modified.Hash, "previous content backed up");
    Check(!File.Exists(Path.Combine(installedPath, "extra.txt")) && SkillStore.Read(installedPath).Hash == second.Hash, "full directory replacement");
    ExpectFailure(() => SkillStore.Install(second, Path.GetDirectoryName(upstream)!, backupRoot, second));
    Check(SkillStore.Scan(library).Skills.Count == 1, "backups are not listed as skills");
    var duplicate = Path.Combine(sandbox, "source", "other", "example");
    Directory.CreateDirectory(duplicate);
    File.WriteAllText(Path.Combine(duplicate, "SKILL.md"), "duplicate");
    var ambiguous = SkillStore.Scan(Path.Combine(sandbox, "source"), true);
    Check(!ambiguous.Skills.ContainsKey("example") && ambiguous.Warnings.Count == 1, "ambiguous source rejected");
    var directAgent = Path.Combine(sandbox, "direct-agent");
    SkillStore.Install(SkillStore.Read(installedPath), directAgent, backupRoot, null);
    Check(SkillStore.Scan(directAgent).Skills["example"].Hash == second.Hash, "agent-to-agent transfer without staging in library");
    SkillStore.SaveText(library, "new-example", "# New", null, backupRoot);
    var created = SkillStore.Scan(library).Skills["new-example"];
    ExpectFailure(() => SkillStore.SaveText(library, "new-example", "must not replace", null, backupRoot));
    var edited = SkillStore.SaveText(library, created.Name, "# Edited", created, backupRoot);
    Check(edited.Backup is not null && File.ReadAllText(Path.Combine(edited.Backup, "SKILL.md")) == "# New", "edit produces backup");
    var latest = SkillStore.Scan(library).Skills[created.Name];
    ExpectFailure(() => SkillStore.Remove(created, library, backupRoot));
    var removed = SkillStore.Remove(latest, library, backupRoot);
    Check(!SkillStore.Scan(library).Skills.ContainsKey(created.Name), "remove uninstalls only selected copy");
    SkillStore.Install(SkillStore.Read(removed), library, backupRoot, null);
    Check(File.ReadAllText(Path.Combine(latest.Folder, "SKILL.md")) == "# Edited", "restore from backup");
    var prefs = new Settings();
    Check(prefs.SourceRoot == Settings.DefaultSourceRoot, "new settings use personal default directory");
    prefs.Source = Path.Combine(sandbox, "first-source");
    prefs.RecordTransfer(agent, "example", first.Hash, fromSource: false);
    Check(prefs.GetSourceBaseline(agent, "example") is null, "one-off copy does not establish source baseline");
    prefs.RecordTransfer(agent, "example", first.Hash, fromSource: true);
    Check(prefs.GetSourceBaseline(agent, "example") == first.Hash, "source transfer establishes baseline");
    prefs.RecordTransfer(agent, "example", second.Hash, fromSource: false);
    Check(prefs.GetSourceBaseline(agent, "example") == first.Hash, "one-off copy does not rewrite source baseline");
    prefs.Source = Path.Combine(sandbox, "second-source");
    Check(prefs.GetSourceBaseline(agent, "example") is null, "switching source does not reuse another source's baseline");
    Check(SkillStore.Status(null, installed, null) == "未纳管", "tool only skills are unmanaged");
    var diff = SkillStore.Differences(second, SkillStore.Read(receipt.Backup!));
    Check(diff.Contains(("extra.txt", "移除")) && diff.Contains(("references/guide.md", "修改")), "overwrite review shows removed and changed files");
    var fileList = SkillStore.ListFiles(upstream);
    Check(fileList.Any(f => f.RelativePath == "SKILL.md" && !f.IsDirectory) && fileList.Any(f => f.RelativePath == "references/guide.md"), "list files enumerates nested files");
    var backupList = SkillStore.ListBackups(backupRoot);
    Check(backupList.Count >= 2 && backupList.Any(b => b.SkillName == "example"), "list backups enumerates timestamped backups");
    var diffLines = TextDiff.Compute("line1\nline2\nline3", "line1\nline2-mod\nline3\nline4");
    Check(diffLines.Any(l => l.Kind == DiffLineKind.Removed && l.Text == "line2") &&
          diffLines.Any(l => l.Kind == DiffLineKind.Added && l.Text == "line2-mod") &&
          diffLines.Any(l => l.Kind == DiffLineKind.Added && l.Text == "line4"), "line diff computes added and removed lines");
    Console.WriteLine("SkillsManager smoke checks passed.");
}
finally { if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true); }

static void Check(bool condition, string reason) { if (!condition) throw new Exception(reason); }
static void ExpectFailure(Action action)
{
    try { action(); }
    catch (IOException) { return; }
    throw new Exception("Expected a guarded failure.");
}
