using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace HeronUAssetDiff;

internal readonly record struct P4VIntegrationStatus(bool DiffIntegrated, bool CustomToolIntegrated, bool IsP4VRunning,
    bool FileShortcut)
{
    public bool IsFullyIntegrated => DiffIntegrated && CustomToolIntegrated;
}

internal readonly record struct P4VIntegrationResult(bool Success, string Message);

internal static class P4VIntegration
{
    internal static readonly string[] DiffExtensions = [".uasset", ".umap"];
    internal const string CustomToolName = "HeronSourceControl · 整单对比";
    internal const string CustomToolArguments = "--p4v-cl \"$r\" %C";
    internal const string FileToolName = "HeronSourceControl · 文件对比";
    internal const string FileToolArguments = "--p4v-files \"$r\" %D";
    private const string FileKey = "Ctrl+D";
    private const string NativeKey = "Ctrl+Alt+D";
    internal const string DiffArguments = "%1 %2";

    internal static string CurrentExecutablePath => Path.Combine(AppContext.BaseDirectory, "HeronSourceControl.exe");

    private static string P4QtDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".p4qt");

    internal static bool IsP4VRunning()
    {
        var processes = Process.GetProcessesByName("p4v");
        try { return processes.Length > 0; }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    internal static P4VIntegrationStatus CheckStatus(string? executablePath = null)
    {
        var exe = Path.GetFullPath(executablePath ?? CurrentExecutablePath);
        var dir = P4QtDirectory;
        var diffOk = CheckDiffAssociations(Path.Combine(dir, "ApplicationSettings.xml"), exe);
        var toolOk = CheckCustomTool(Path.Combine(dir, "customtools.xml"), exe, out var shortcut);
        return new(diffOk, toolOk, IsP4VRunning(), shortcut);
    }

    // A distributor supplies its former registration. Do not claim other tools or enable new associations.
    internal static bool Migrate(string previousExecutable, string previousChangeTool, string previousFileTool)
    {
        if (!Path.IsPathFullyQualified(previousExecutable) || IsP4VRunning()) return false;
        foreach (var file in new[] { "ApplicationSettings.xml", "customtools.xml" })
        {
            var path = Path.Combine(P4QtDirectory, file);
            if (!File.Exists(path)) continue;
            var original = File.ReadAllBytes(path);
            if (original.Length == 0) continue;
            var doc = XDocument.Load(new MemoryStream(original), LoadOptions.PreserveWhitespace);
            var changed = false;

            bool Replace(XElement? element)
            {
                if (element == null || !PathsEqual(element.Value.Trim().Trim('"'), previousExecutable)) return false;
                element.Value = CurrentExecutablePath;
                return changed = true;
            }

            var root = doc.Root;
            if (root?.Name == "PropertyList" && (string?)root.Attribute("varName") == "ApplicationSettings")
            {
                var diff = root.Elements("Associations").FirstOrDefault(e => (string?)e.Attribute("varName") == "DiffAssociations");
                foreach (var entry in diff?.Elements("Association") ?? [])
                    if (DiffExtensions.Contains((string?)entry.Attribute("varName"), StringComparer.OrdinalIgnoreCase)
                        && entry.Element("Arguments")?.Value.Trim() == DiffArguments)
                        Replace(entry.Element("Application"));
            }
            else if (root?.Name == "CustomToolDefList")
            {
                foreach (var (oldName, name, args) in new[] { (previousChangeTool, CustomToolName, CustomToolArguments),
                             (previousFileTool, FileToolName, FileToolArguments) })
                {
                    var definition = FindTool(root, oldName)?.Element("Definition");
                    if (definition == null || definition.Element("Arguments")?.Value.Trim() != args
                        || FindTool(root, name) != null || !Replace(definition.Element("Command"))) continue;
                    SetOrAddChild(definition, "Name", name);
                }
            }
            if (changed) SaveAtomically(doc, path, original, disableFormatting: true);
        }
        return true;
    }

    internal static P4VIntegrationResult Install(string? executablePath = null, bool? fileShortcut = null)
    {
        if (IsP4VRunning())
            return new(false, "检测到 P4V 正在运行，请先关闭 P4V 再点击接入（否则 P4V 退出时会覆盖配置）。");

        var exe = Path.GetFullPath(executablePath ?? CurrentExecutablePath);
        var dir = P4QtDirectory;
        Directory.CreateDirectory(dir);
        try
        {
            var settingsPath = Path.Combine(dir, "ApplicationSettings.xml");
            var toolsPath = Path.Combine(dir, "customtools.xml");
            // Check both files before changing either. Never take ownership of a different tool's entry.
            UpdateDiffAssociations(settingsPath, exe, install: true, validateOnly: true);
            UpdateCustomTools(toolsPath, exe, install: true, fileShortcut, validateOnly: true);
            UpdateDiffAssociations(settingsPath, exe, install: true);
            UpdateCustomTools(toolsPath, exe, install: true, fileShortcut);
            return new(true, fileShortcut == true
                ? "重启 P4V 后，Ctrl+D 打开 HeronSourceControl 文件对比，Ctrl+Alt+D 使用原生对比。"
                : "已同步文件对比与整单对比右键菜单，重启 P4V 生效。");
        }
        catch (Exception error)
        {
            return new(false, "写入 P4V 配置失败：" + error.GetBaseException().Message);
        }
    }

    internal static P4VIntegrationResult Uninstall()
    {
        if (IsP4VRunning())
            return new(false, "检测到 P4V 正在运行，请先关闭 P4V 再取消接入。");

        var dir = P4QtDirectory;
        try
        {
            var settingsPath = Path.Combine(dir, "ApplicationSettings.xml");
            var toolsPath = Path.Combine(dir, "customtools.xml");
            if (File.Exists(toolsPath)) UpdateCustomTools(toolsPath, "", install: false, fileShortcut: false);
            if (File.Exists(settingsPath)) UpdateDiffAssociations(settingsPath, "", install: false);
            return new(true, "已取消 P4V 接入，重启 P4V 后恢复默认。");
        }
        catch (Exception error)
        {
            return new(false, "移除 P4V 配置失败：" + error.GetBaseException().Message);
        }
    }

    private static bool CheckDiffAssociations(string path, string exe)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var doc = XDocument.Load(path);
            var diff = doc.Root?.Elements("Associations")
                .FirstOrDefault(e => (string?)e.Attribute("varName") == "DiffAssociations");
            if (diff == null || !IsEnabled(diff.Element("RunExternal"))) return false;
            foreach (var ext in DiffExtensions)
            {
                var assoc = diff.Elements("Association")
                    .FirstOrDefault(e => string.Equals((string?)e.Attribute("varName"), ext, StringComparison.OrdinalIgnoreCase));
                var app = assoc?.Element("Application")?.Value.Trim().Trim('"');
                if (string.IsNullOrEmpty(app) || !PathsEqual(app, exe) ||
                    !string.Equals(assoc?.Element("Arguments")?.Value.Trim(), DiffArguments, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static XElement? Tool(XDocument doc, string name) => doc.Root == null ? null : FindTool(doc.Root, name);

    private static XElement? FindTool(XElement root, string name) => root.Elements("CustomToolDef")
        .FirstOrDefault(e => e.Element("Definition")?.Element("Name")?.Value == name);

    private static bool CheckCustomTool(string path, string exe, out bool shortcut)
    {
        shortcut = false;
        if (!File.Exists(path)) return false;
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) return false;
            var doc = XDocument.Parse(text);
            bool Matches(string name, string arguments)
            {
                var def = Tool(doc, name)?.Element("Definition");
                return def?.Element("Command")?.Value.Trim().Trim('"') is { Length: > 0 } cmd &&
                    PathsEqual(cmd, exe) && def.Element("Arguments")?.Value.Trim() == arguments;
            }
            shortcut = Tool(doc, FileToolName)?.Element("Definition")?.Element("Shortcut")?.Value == FileKey;
            return Matches(CustomToolName, CustomToolArguments) && Matches(FileToolName, FileToolArguments);
        }
        catch
        {
            return false;
        }
    }

    private static void UpdateDiffAssociations(string path, string exe, bool install, bool validateOnly = false)
    {
        var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        var doc = original == null
            ? new XDocument(new XDeclaration("1.0", "utf-8", null), new XComment("perforce-xml-version=1"),
                new XElement("PropertyList", new XAttribute("IsManaged", "TRUE"), new XAttribute("varName", "ApplicationSettings")))
            : XDocument.Load(new MemoryStream(original), LoadOptions.PreserveWhitespace);

        var root = doc.Root;
        if (root?.Name != "PropertyList" || (string?)root.Attribute("varName") != "ApplicationSettings")
            throw new InvalidDataException("无法识别 P4V ApplicationSettings.xml 格式。");

        var diff = root.Elements("Associations")
            .FirstOrDefault(e => (string?)e.Attribute("varName") == "DiffAssociations");
        if (diff == null)
        {
            if (!install) return;
            diff = new XElement("Associations", new XAttribute("varName", "DiffAssociations"),
                new XElement("RunExternal", "true"));
            root.Add(diff);
        }

        if (install)
        {
            if (diff.Element("RunExternal") is not { } runExternal)
                diff.AddFirst(new XElement("RunExternal", "true"));
            else if (!IsEnabled(runExternal))
                throw new InvalidOperationException("P4V 已关闭外部 Diff；请在 P4V 设置中先开启，不会自动覆盖全局开关。");

            foreach (var ext in DiffExtensions)
            {
                var existing = diff.Elements("Association")
                    .FirstOrDefault(e => string.Equals((string?)e.Attribute("varName"), ext, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                {
                    diff.Add(new XElement("Association", new XAttribute("varName", ext),
                        new XElement("Application", exe),
                        new XElement("Arguments", DiffArguments)));
                }
                else
                {
                    var current = existing.Element("Application")?.Value.Trim().Trim('"');
                    if (!IsHeronSourceControlExecutable(current))
                        throw new InvalidOperationException($"P4V 中 {ext} 已有对比设置，不会覆盖。请在 P4V 中先调整该条目。");
                    SetOrAddChild(existing, "Application", exe);
                    SetOrAddChild(existing, "Arguments", DiffArguments);
                }
            }
        }
        else
        {
            foreach (var ext in DiffExtensions)
            {
                var existing = diff.Elements("Association")
                    .FirstOrDefault(e => string.Equals((string?)e.Attribute("varName"), ext, StringComparison.OrdinalIgnoreCase));
                var app = existing?.Element("Application")?.Value.Trim().Trim('"');
                if (existing != null && IsHeronSourceControlExecutable(app))
                    existing.Remove();
            }
        }

        if (!validateOnly) SaveAtomically(doc, path, original, disableFormatting: original != null);
    }

    private static void UpdateCustomTools(string path, string exe, bool install, bool? fileShortcut, bool validateOnly = false)
    {
        var original = File.Exists(path) ? File.ReadAllBytes(path) : null;
        XDocument doc;
        var hasContent = original != null && !string.IsNullOrWhiteSpace(Encoding.UTF8.GetString(original));
        if (!hasContent)
        {
            if (!install) return;
            doc = new XDocument(
                new XDeclaration("1.0", "UTF-8", null),
                new XComment("perforce-xml-version=1.0"),
                new XElement("CustomToolDefList", new XAttribute("varName", "customtooldeflist")));
        }
        else
        {
            doc = XDocument.Load(new MemoryStream(original!), LoadOptions.PreserveWhitespace);
        }

        var keysPath = Path.Combine(Path.GetDirectoryName(path)!, "ApplicationShortcuts.xml");
        var fileDef = Tool(doc, FileToolName)?.Element("Definition");
        var owned = IsHeronSourceControlExecutable(fileDef?.Element("Command")?.Value.Trim().Trim('"'));
        var wasEnabled = owned && fileDef?.Element("Shortcut")?.Value == FileKey;
        ConfigureCustomTool(doc, exe, install, CustomToolName, CustomToolArguments);
        ConfigureCustomTool(doc, exe, install, FileToolName, FileToolArguments);
        byte[]? keysBytes = null;
        XDocument? keys = null;
        if (fileShortcut is { } enable && enable != wasEnabled)
        {
            if (!File.Exists(keysPath)) throw new InvalidOperationException("请先运行一次 P4V 并关闭，生成快捷键配置。");
            keysBytes = File.ReadAllBytes(keysPath);
            keys = XDocument.Load(new MemoryStream(keysBytes), LoadOptions.PreserveWhitespace);
            ConfigureShortcut(keys, doc, enable);
        }
        if (validateOnly) return;
        if (keys != null) SaveAtomically(keys, keysPath, keysBytes, disableFormatting: true);
        try { SaveAtomically(doc, path, original, disableFormatting: hasContent); }
        catch
        {
            if (keysBytes != null) File.WriteAllBytes(keysPath, keysBytes);
            throw;
        }
    }

    internal static void ConfigureShortcut(XDocument keys, XDocument tools, bool enable)
    {
        if ((string?)keys.Root?.Attribute("varName") != "ApplicationShortcuts")
            throw new InvalidDataException("无法识别 P4V 快捷键配置。");
        var actions = keys.Root!.Elements("String").ToArray();
        var native = actions.Where(e => (string?)e.Attribute("varName") is "diff" or "diffAgainstFile").ToArray();
        var def = Tool(tools, FileToolName)?.Element("Definition");
        if (enable)
        {
            if (def == null || !string.IsNullOrEmpty(def.Element("Shortcut")?.Value) ||
                native.Length == 0 || native.Any(e => e.Value != FileKey) ||
                actions.Except(native).Concat(tools.Descendants("Shortcut")).Any(e => e.Value is FileKey or NativeKey))
                throw new InvalidOperationException("P4V 快捷键已有自定义设置。请保留现有绑定，使用 HeronSourceControl 的文件对比右键菜单。");
        }
        foreach (var action in native)
            if (enable || action.Value == NativeKey) action.Value = enable ? NativeKey : FileKey;
        if (def != null) SetOrAddChild(def, "Shortcut", enable ? FileKey : "");
    }

    private static void ConfigureCustomTool(XDocument doc, string exe, bool install, string name, string arguments)
    {
        var root = doc.Root;
        if (root?.Name != "CustomToolDefList")
            throw new InvalidDataException("无法识别 P4V customtools.xml 格式。");

        var existing = Tool(doc, name);

        if (install)
        {
            if (existing == null)
            {
                root.Add(new XElement("CustomToolDef",
                    new XElement("Definition",
                        new XElement("Name", name),
                        new XElement("Command", exe),
                        new XElement("Arguments", arguments)),
                    new XElement("AddToContext", "true")));
            }
            else
            {
                var def = existing.Element("Definition")!;
                if (!IsHeronSourceControlExecutable(def.Element("Command")?.Value.Trim().Trim('"')))
                    throw new InvalidOperationException("P4V 已有同名自定义工具，不会覆盖。请在 P4V 中先调整该条目。");
                SetOrAddChild(def, "Name", name);
                SetOrAddChild(def, "Command", exe);
                SetOrAddChild(def, "Arguments", arguments);
                SetOrAddChild(existing, "AddToContext", "true");
            }
        }
        else
        {
            if (existing != null && IsHeronSourceControlExecutable(existing.Element("Definition")?.Element("Command")?.Value.Trim().Trim('"')))
                existing.Remove();
        }

    }

    private static void SaveAtomically(XDocument doc, string path, byte[]? original, bool disableFormatting)
    {
        var temp = path + ".heron.tmp";
        try
        {
            doc.Save(temp, disableFormatting ? SaveOptions.DisableFormatting : SaveOptions.None);
            if (IsP4VRunning())
                throw new InvalidOperationException("P4V 在写入期间启动，已中止写入。");
            if (original != null) File.Replace(temp, path, null);
            else File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static bool IsEnabled(XElement? element) =>
        bool.TryParse(element?.Value.Trim(), out var enabled) && enabled;

    private static void SetOrAddChild(XElement parent, string name, string value)
    {
        var child = parent.Element(name);
        if (child == null) parent.Add(new XElement(name, value));
        else child.Value = value;
    }

    private static bool PathsEqual(string first, string second)
    {
        try { return string.Equals(Path.GetFullPath(first), Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(first, second, StringComparison.OrdinalIgnoreCase); }
    }

    private static bool IsHeronSourceControlExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var file = Path.GetFileName(path);
        return string.Equals(file, "HeronSourceControl.exe", StringComparison.OrdinalIgnoreCase);
    }
}
