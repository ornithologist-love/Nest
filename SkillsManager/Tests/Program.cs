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
    var markdown = "# 标题\r\n\r\n段落 **重点** 和 `x`，以及 [链接](https://example.org)。\r\n\r\n- 条目\r\n\r\n| 键 | 值 |\r\n| --- | --- |\r\n| a | b |\r\n\r\n```text\r\n**原样**\r\n```\r\n";
    var marks = MarkdownLayout.Parse(markdown);
    Check(marks.Any(m => m.Heading == 1 && markdown[m.Start..m.End] == "# 标题"), "native heading projection");
    Check(marks.Any(m => m.Bold && m.Heading == 0 && markdown[m.Start..m.End] == "**重点**"), "bold projection uses source offsets");
    Check(marks.Any(m => m.Replacement == "•"), "list marker projection");
    Check(marks.Any(m => m.Table) && marks.Any(m => m.TableIndex >= 0), "table row projection");
    Check(marks.Any(m => m.Link) && marks.Any(m => m.Code), "link and code have native styles");
    Check(marks.Where(m => m.Replacement is not null).All(m => !markdown[m.Start..m.End].Contains('\r') && !markdown[m.Start..m.End].Contains('\n')), "projection never consumes document newlines");
    var codeDocument = "```python\r\nprint('你好')\r\n```\r\n\r\n正文\r\n";
    var codeMarks = MarkdownLayout.Parse(codeDocument);
    Check(codeMarks.Single(m => m.CodeHeader).End == "```python".Length, "fence header excludes CRLF");
    var python = codeMarks.Single(m => m.Language == "python");
    Check(codeDocument[python.Start..python.End] == "print('你好')\r\n", "code language range excludes both fences");
    var openCode = "```js\nconst a = 1;";
    var openMark = MarkdownLayout.Parse(openCode).Single(m => m.Language == "js");
    Check(openCode[openMark.Start..openMark.End] == "const a = 1;", "unfinished fence remains editable and highlighted");
    var tableDoc = "| A | 名称 |\n| --- | --- |\n| long value | X |\n";
    var (tableMarks, tableSpecs) = MarkdownLayout.ParseWithTables(tableDoc);
    Check(tableMarks.Any(m => m.TableHeader) && tableMarks.Any(m => m.TableIndex == 0) &&
        tableSpecs.Count == 1 && tableSpecs[0].ColumnCount == 2 && tableSpecs[0].Rows.Count == 3,
        "pipe tables emit structured table spec and row-0 projection without changing source");
    var imageDoc = "前文 ![图](assets/example.png) 后文";
    var imageMark = MarkdownLayout.Parse(imageDoc).Single(m => m.Image is not null);
    Check(imageMark.Image == "assets/example.png" && imageDoc[imageMark.Start..imageMark.End] == "![图](assets/example.png)", "image projection covers only source image markup");
    var hrDoc = "段一\n\n---\n\n> 引用内容\n";
    var hrMarks = MarkdownLayout.Parse(hrDoc);
    Check(hrMarks.Any(m => m.HorizontalRule) && hrMarks.Any(m => m.Quote), "horizontal rule and quote marks parsed");
    var fmDoc = "---\nname: demo\ndescription: 示例描述\n---\n\n# 标题\n";
    var fmMarks = MarkdownLayout.Parse(fmDoc);
    Check(fmMarks.Any(m => m.FrontMatterLabel) && fmMarks.Any(m => m.FrontMatterKey) && fmMarks.Any(m => m.Heading == 1 && fmDoc[m.Start..m.End] == "# 标题"), "inline front matter projects cleanly without breaking body offsets");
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
