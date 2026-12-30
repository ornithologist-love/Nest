using System;
using System.Collections.Generic;
using System.Linq;

namespace Snap;

public enum SnapshotHotkeyAction
{
    Capture,
    Window,
    Desktop,
    ToggleCapture,
    ToggleRecording
}

[Flags]
public enum SnapshotHotkeyModifiers
{
    None = 0,
    Alt = 1,
    Control = 2,
    Shift = 4,
    Win = 8
}

public enum SnapshotHotkeyKey : uint
{
    Backspace = 0x08,
    Tab = 0x09,
    Enter = 0x0D,
    Escape = 0x1B,
    Space = 0x20,
    PageUp = 0x21,
    PageDown = 0x22,
    End = 0x23,
    Home = 0x24,
    Left = 0x25,
    Up = 0x26,
    Right = 0x27,
    Down = 0x28,
    PrintScreen = 0x2C,
    Insert = 0x2D,
    Delete = 0x2E,
    D0 = 0x30, D1 = 0x31, D2 = 0x32, D3 = 0x33, D4 = 0x34, D5 = 0x35, D6 = 0x36, D7 = 0x37, D8 = 0x38, D9 = 0x39,
    A = 0x41, B = 0x42, C = 0x43, D = 0x44, E = 0x45, F = 0x46, G = 0x47, H = 0x48, I = 0x49, J = 0x4A,
    K = 0x4B, L = 0x4C, M = 0x4D, N = 0x4E, O = 0x4F, P = 0x50, Q = 0x51, R = 0x52, S = 0x53, T = 0x54,
    U = 0x55, V = 0x56, W = 0x57, X = 0x58, Y = 0x59, Z = 0x5A,
    NumPad0 = 0x60, NumPad1 = 0x61, NumPad2 = 0x62, NumPad3 = 0x63, NumPad4 = 0x64,
    NumPad5 = 0x65, NumPad6 = 0x66, NumPad7 = 0x67, NumPad8 = 0x68, NumPad9 = 0x69,
    Multiply = 0x6A, Add = 0x6B, Separator = 0x6C, Subtract = 0x6D, Decimal = 0x6E, Divide = 0x6F,
    F1 = 0x70, F2 = 0x71, F3 = 0x72, F4 = 0x73, F5 = 0x74, F6 = 0x75, F7 = 0x76, F8 = 0x77,
    F9 = 0x78, F10 = 0x79, F11 = 0x7A, F12 = 0x7B, F13 = 0x7C, F14 = 0x7D, F15 = 0x7E, F16 = 0x7F,
    F17 = 0x80, F18 = 0x81, F19 = 0x82, F20 = 0x83, F21 = 0x84, F22 = 0x85, F23 = 0x86, F24 = 0x87,
    NumLock = 0x90, ScrollLock = 0x91,
    OemSemicolon = 0xBA, OemPlus = 0xBB, OemComma = 0xBC, OemMinus = 0xBD, OemPeriod = 0xBE,
    OemQuestion = 0xBF, OemTilde = 0xC0, OemOpenBrackets = 0xDB, OemPipe = 0xDC,
    OemCloseBrackets = 0xDD, OemQuotes = 0xDE, OemBackslash = 0xE2
}

public readonly record struct SnapshotHotkey(SnapshotHotkeyModifiers Modifiers, SnapshotHotkeyKey Key)
{
    public uint VirtualKey => (uint)Key;
    public uint RegisterModifiers => (uint)Modifiers | 0x4000u;
    public override string ToString() => SnapshotHotkeys.Format(this);
}

public readonly record struct SnapshotHotkeyBinding(SnapshotHotkeyAction Action, SnapshotHotkey Hotkey);

public static class SnapshotHotkeys
{
    private const SnapshotHotkeyModifiers KnownModifiers =
        SnapshotHotkeyModifiers.Alt | SnapshotHotkeyModifiers.Control | SnapshotHotkeyModifiers.Shift | SnapshotHotkeyModifiers.Win;

    private static readonly Dictionary<string, SnapshotHotkeyKey> KeyAliases = CreateKeyAliases();
    private static readonly Dictionary<SnapshotHotkeyKey, string> KeyDisplayNames = CreateKeyDisplayNames();
    private static readonly Dictionary<SnapshotHotkeyAction, string> ActionIds = new()
    {
        [SnapshotHotkeyAction.Capture] = "capture",
        [SnapshotHotkeyAction.Window] = "window",
        [SnapshotHotkeyAction.Desktop] = "desktop",
        [SnapshotHotkeyAction.ToggleCapture] = "toggleCapture",
        [SnapshotHotkeyAction.ToggleRecording] = "toggleRecording"
    };
    private static readonly Dictionary<SnapshotHotkeyAction, string> ActionCommands = new()
    {
        [SnapshotHotkeyAction.Capture] = "capture",
        [SnapshotHotkeyAction.Window] = "window",
        [SnapshotHotkeyAction.Desktop] = "desktop",
        [SnapshotHotkeyAction.ToggleCapture] = "toggleCapture",
        [SnapshotHotkeyAction.ToggleRecording] = "toggleRecording"
    };
    private static readonly IReadOnlyDictionary<string, SnapshotHotkeyAction> ActionsById =
        ActionIds.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<SnapshotHotkeyAction> Actions { get; } =
        [SnapshotHotkeyAction.Capture, SnapshotHotkeyAction.Window, SnapshotHotkeyAction.Desktop,
         SnapshotHotkeyAction.ToggleCapture, SnapshotHotkeyAction.ToggleRecording];

    public static string ActionId(SnapshotHotkeyAction action) => ActionIds[action];
    public static string ActionTitle(SnapshotHotkeyAction action) => action switch
    {
        SnapshotHotkeyAction.Capture => Tr("hotkeys.action.capture"),
        SnapshotHotkeyAction.Window => Tr("hotkeys.action.window"),
        SnapshotHotkeyAction.Desktop => Tr("hotkeys.action.desktop"),
        SnapshotHotkeyAction.ToggleCapture => Tr("hotkeys.action.toggleCapture"),
        SnapshotHotkeyAction.ToggleRecording => Tr("hotkeys.action.toggleRecording"),
        _ => ""
    };
    public static string ActionDescription(SnapshotHotkeyAction action) => action switch
    {
        SnapshotHotkeyAction.Capture => Tr("hotkeys.desc.capture"),
        SnapshotHotkeyAction.Window => Tr("hotkeys.desc.window"),
        SnapshotHotkeyAction.Desktop => Tr("hotkeys.desc.desktop"),
        SnapshotHotkeyAction.ToggleCapture => Tr("hotkeys.desc.toggleCapture"),
        SnapshotHotkeyAction.ToggleRecording => Tr("hotkeys.desc.toggleRecording"),
        _ => ""
    };
    public static string ActionCommand(SnapshotHotkeyAction action) => ActionCommands[action];
    public static bool TryParseAction(string? id, out SnapshotHotkeyAction action) =>
        ActionsById.TryGetValue(id ?? "", out action);

    public static bool TryParseKey(string? name, out SnapshotHotkeyKey key)
    {
        key = default;
        return name != null && KeyAliases.TryGetValue(name.Trim(), out key);
    }

    public static bool TryParse(string? text, out SnapshotHotkey hotkey, out string? error)
    {
        hotkey = default;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = Tr("hotkeys.empty");
            return false;
        }

        var modifiers = SnapshotHotkeyModifiers.None;
        SnapshotHotkeyKey? key = null;
        foreach (var raw in text.Split('+', StringSplitOptions.TrimEntries))
        {
            if (raw.Length == 0)
            {
                error = Tr("hotkeys.badFormat");
                return false;
            }
            if (TryParseModifier(raw, out var modifier))
            {
                if ((modifiers & modifier) != 0)
                {
                    error = Tr("hotkeys.duplicateModifier");
                    return false;
                }
                modifiers |= modifier;
                continue;
            }
            if (!TryParseKey(raw, out var parsedKey))
            {
                error = Tr("hotkeys.unsupportedKey", raw);
                return false;
            }
            if (key != null)
            {
                error = Tr("hotkeys.onePrimary");
                return false;
            }
            key = parsedKey;
        }

        if (key is not { } actualKey)
        {
            error = Tr("hotkeys.missingPrimary");
            return false;
        }
        return TryCreate(actualKey, modifiers, out hotkey, out error);
    }

    public static bool TryCreate(SnapshotHotkeyKey key, SnapshotHotkeyModifiers modifiers,
        out SnapshotHotkey hotkey, out string? error)
    {
        hotkey = default;
        error = null;
        if ((modifiers & ~KnownModifiers) != 0)
        {
            error = Tr("hotkeys.unsupportedModifier");
            return false;
        }
        if (!KeyDisplayNames.ContainsKey(key))
        {
            error = Tr("hotkeys.unsupportedHotkeyKey");
            return false;
        }
        bool functionKey = key is >= SnapshotHotkeyKey.F1 and <= SnapshotHotkeyKey.F24;
        if (modifiers == SnapshotHotkeyModifiers.None && key != SnapshotHotkeyKey.PrintScreen && !functionKey)
        {
            error = Tr("hotkeys.needModifier");
            return false;
        }
        hotkey = new SnapshotHotkey(modifiers, key);
        return true;
    }

    public static string Format(SnapshotHotkey hotkey)
    {
        var parts = new List<string>(5);
        if (hotkey.Modifiers.HasFlag(SnapshotHotkeyModifiers.Control)) parts.Add("Ctrl");
        if (hotkey.Modifiers.HasFlag(SnapshotHotkeyModifiers.Shift)) parts.Add("Shift");
        if (hotkey.Modifiers.HasFlag(SnapshotHotkeyModifiers.Alt)) parts.Add("Alt");
        if (hotkey.Modifiers.HasFlag(SnapshotHotkeyModifiers.Win)) parts.Add("Win");
        if (!KeyDisplayNames.TryGetValue(hotkey.Key, out var key))
            throw new ArgumentOutOfRangeException(nameof(hotkey), "Unsupported hotkey key.");
        parts.Add(key);
        return string.Join("+", parts);
    }

    public static bool IsLowLevelCaptureHotkey(SnapshotHotkey hotkey) =>
        hotkey == new SnapshotHotkey(SnapshotHotkeyModifiers.Shift | SnapshotHotkeyModifiers.Alt, SnapshotHotkeyKey.A);

    public static Dictionary<string, List<string>> DefaultConfiguration() => new(StringComparer.OrdinalIgnoreCase)
    {
        [ActionId(SnapshotHotkeyAction.Capture)] = ["Shift+Alt+A"],
        [ActionId(SnapshotHotkeyAction.Window)] = ["Alt+,"],
        [ActionId(SnapshotHotkeyAction.Desktop)] = ["Shift+,"],
        [ActionId(SnapshotHotkeyAction.ToggleCapture)] = ["Ctrl+Shift+4"],
        [ActionId(SnapshotHotkeyAction.ToggleRecording)] = ["Shift+Alt+R"]
    };

    public static Dictionary<string, List<string>> ResolveConfiguration(
        IReadOnlyDictionary<string, List<string>>? configured)
    {
        if (configured == null) return DefaultConfiguration();
        var result = Actions.ToDictionary(ActionId, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var byAction = new Dictionary<SnapshotHotkeyAction, List<string>>();
        foreach (var pair in configured)
        {
            if (!TryParseAction(pair.Key, out var action) || pair.Value == null) continue;
            if (!byAction.TryGetValue(action, out var gestures))
                byAction[action] = gestures = new List<string>();
            gestures.AddRange(pair.Value);
        }
        var seen = new HashSet<SnapshotHotkey>();
        foreach (var action in Actions)
        {
            if (!byAction.TryGetValue(action, out var gestures)) continue;
            foreach (var gesture in gestures)
            {
                if (!TryParse(gesture, out var hotkey, out _) || !seen.Add(hotkey)) continue;
                result[ActionId(action)].Add(Format(hotkey));
            }
        }
        return result;
    }

    public static Dictionary<string, List<string>> CloneConfiguration(
        IReadOnlyDictionary<string, List<string>>? configuration)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (configuration == null) return result;
        foreach (var pair in configuration)
            result[pair.Key] = pair.Value == null ? [] : [.. pair.Value];
        return result;
    }

    public static IReadOnlyList<SnapshotHotkeyBinding> ResolveBindings(
        IReadOnlyDictionary<string, List<string>>? configured)
    {
        var resolved = ResolveConfiguration(configured);
        var result = new List<SnapshotHotkeyBinding>();
        foreach (var action in Actions)
        foreach (var gesture in resolved[ActionId(action)])
            if (TryParse(gesture, out var hotkey, out _))
                result.Add(new SnapshotHotkeyBinding(action, hotkey));
        return result;
    }

    public static bool TryValidate(IReadOnlyDictionary<string, List<string>> configuration, out string? error)
    {
        var seen = new Dictionary<SnapshotHotkey, SnapshotHotkeyAction>();
        foreach (var pair in configuration)
        {
            if (!TryParseAction(pair.Key, out var action))
            {
                error = Tr("hotkeys.unknownAction", pair.Key);
                return false;
            }
            if (pair.Value == null) continue;
            foreach (var text in pair.Value)
            {
                if (!TryParse(text, out var hotkey, out error)) return false;
                if (seen.TryGetValue(hotkey, out var existing))
                {
                    error = Tr("hotkeys.conflict", Format(hotkey), ActionTitle(existing));
                    return false;
                }
                seen[hotkey] = action;
            }
        }
        error = null;
        return true;
    }

    private static bool TryParseModifier(string value, out SnapshotHotkeyModifiers modifier)
    {
        switch (value.ToUpperInvariant())
        {
            case "CTRL":
            case "CONTROL":
                modifier = SnapshotHotkeyModifiers.Control;
                return true;
            case "SHIFT":
                modifier = SnapshotHotkeyModifiers.Shift;
                return true;
            case "ALT":
                modifier = SnapshotHotkeyModifiers.Alt;
                return true;
            case "WIN":
            case "WINDOWS":
            case "META":
                modifier = SnapshotHotkeyModifiers.Win;
                return true;
            default:
                modifier = SnapshotHotkeyModifiers.None;
                return false;
        }
    }

    private static Dictionary<string, SnapshotHotkeyKey> CreateKeyAliases()
    {
        var aliases = new Dictionary<string, SnapshotHotkeyKey>(StringComparer.OrdinalIgnoreCase);
        void Add(SnapshotHotkeyKey key, params string[] names)
        {
            foreach (var name in names) aliases[name] = key;
        }

        for (var code = 'A'; code <= 'Z'; code++) Add((SnapshotHotkeyKey)code, code.ToString());
        for (var digit = 0; digit <= 9; digit++)
        {
            Add((SnapshotHotkeyKey)(0x30 + digit), $"D{digit}", digit.ToString());
            Add((SnapshotHotkeyKey)(0x60 + digit), $"NumPad{digit}", $"Num{digit}");
        }
        for (var number = 1; number <= 24; number++) Add((SnapshotHotkeyKey)(0x70 + number - 1), $"F{number}");
        Add(SnapshotHotkeyKey.Backspace, "Backspace", "Back");
        Add(SnapshotHotkeyKey.Tab, "Tab");
        Add(SnapshotHotkeyKey.Enter, "Enter", "Return");
        Add(SnapshotHotkeyKey.Escape, "Escape", "Esc");
        Add(SnapshotHotkeyKey.Space, "Space", "Spacebar");
        Add(SnapshotHotkeyKey.PageUp, "PageUp", "Page Up");
        Add(SnapshotHotkeyKey.PageDown, "PageDown", "Page Down");
        Add(SnapshotHotkeyKey.End, "End");
        Add(SnapshotHotkeyKey.Home, "Home");
        Add(SnapshotHotkeyKey.Left, "Left", "LeftArrow");
        Add(SnapshotHotkeyKey.Up, "Up", "UpArrow");
        Add(SnapshotHotkeyKey.Right, "Right", "RightArrow");
        Add(SnapshotHotkeyKey.Down, "Down", "DownArrow");
        Add(SnapshotHotkeyKey.PrintScreen, "PrintScreen", "Snapshot", "PrtSc");
        Add(SnapshotHotkeyKey.Insert, "Insert");
        Add(SnapshotHotkeyKey.Delete, "Delete", "Del");
        Add(SnapshotHotkeyKey.Multiply, "Multiply", "NumMultiply");
        Add(SnapshotHotkeyKey.Add, "Add", "NumAdd");
        Add(SnapshotHotkeyKey.Separator, "Separator");
        Add(SnapshotHotkeyKey.Subtract, "Subtract", "NumSubtract");
        Add(SnapshotHotkeyKey.Decimal, "Decimal", "NumDecimal");
        Add(SnapshotHotkeyKey.Divide, "Divide", "NumDivide");
        Add(SnapshotHotkeyKey.NumLock, "NumLock", "NumberLock");
        Add(SnapshotHotkeyKey.ScrollLock, "ScrollLock", "Scroll");
        Add(SnapshotHotkeyKey.OemSemicolon, "OemSemicolon", "Oem1", "Semicolon", ";");
        Add(SnapshotHotkeyKey.OemPlus, "OemPlus", "OemPlusKey", "Plus", "=");
        Add(SnapshotHotkeyKey.OemComma, "OemComma", "Comma", ",");
        Add(SnapshotHotkeyKey.OemMinus, "OemMinus", "Minus", "-");
        Add(SnapshotHotkeyKey.OemPeriod, "OemPeriod", "Period", ".");
        Add(SnapshotHotkeyKey.OemQuestion, "OemQuestion", "Oem2", "Slash", "/", "Question");
        Add(SnapshotHotkeyKey.OemTilde, "OemTilde", "Oem3", "Tilde", "`");
        Add(SnapshotHotkeyKey.OemOpenBrackets, "OemOpenBrackets", "Oem4", "OpenBracket", "[");
        Add(SnapshotHotkeyKey.OemPipe, "OemPipe", "Oem5", "Pipe", "Backslash", "\\");
        Add(SnapshotHotkeyKey.OemCloseBrackets, "OemCloseBrackets", "Oem6", "CloseBracket", "]");
        Add(SnapshotHotkeyKey.OemQuotes, "OemQuotes", "Oem7", "Quote", "'");
        Add(SnapshotHotkeyKey.OemBackslash, "OemBackslash", "Oem102");
        return aliases;
    }

    private static Dictionary<SnapshotHotkeyKey, string> CreateKeyDisplayNames()
    {
        var names = new Dictionary<SnapshotHotkeyKey, string>();
        for (var code = 'A'; code <= 'Z'; code++) names[(SnapshotHotkeyKey)code] = code.ToString();
        for (var digit = 0; digit <= 9; digit++)
        {
            names[(SnapshotHotkeyKey)(0x30 + digit)] = digit.ToString();
            names[(SnapshotHotkeyKey)(0x60 + digit)] = $"Num{digit}";
        }
        for (var number = 1; number <= 24; number++) names[(SnapshotHotkeyKey)(0x70 + number - 1)] = $"F{number}";
        names[SnapshotHotkeyKey.Backspace] = "Backspace";
        names[SnapshotHotkeyKey.Tab] = "Tab";
        names[SnapshotHotkeyKey.Enter] = "Enter";
        names[SnapshotHotkeyKey.Escape] = "Esc";
        names[SnapshotHotkeyKey.Space] = "Space";
        names[SnapshotHotkeyKey.PageUp] = "PageUp";
        names[SnapshotHotkeyKey.PageDown] = "PageDown";
        names[SnapshotHotkeyKey.End] = "End";
        names[SnapshotHotkeyKey.Home] = "Home";
        names[SnapshotHotkeyKey.Left] = "Left";
        names[SnapshotHotkeyKey.Up] = "Up";
        names[SnapshotHotkeyKey.Right] = "Right";
        names[SnapshotHotkeyKey.Down] = "Down";
        names[SnapshotHotkeyKey.PrintScreen] = "PrintScreen";
        names[SnapshotHotkeyKey.Insert] = "Insert";
        names[SnapshotHotkeyKey.Delete] = "Delete";
        names[SnapshotHotkeyKey.Multiply] = "Multiply";
        names[SnapshotHotkeyKey.Add] = "Add";
        names[SnapshotHotkeyKey.Separator] = "Separator";
        names[SnapshotHotkeyKey.Subtract] = "Subtract";
        names[SnapshotHotkeyKey.Decimal] = "Decimal";
        names[SnapshotHotkeyKey.Divide] = "Divide";
        names[SnapshotHotkeyKey.NumLock] = "NumLock";
        names[SnapshotHotkeyKey.ScrollLock] = "ScrollLock";
        names[SnapshotHotkeyKey.OemSemicolon] = ";";
        names[SnapshotHotkeyKey.OemPlus] = "=";
        names[SnapshotHotkeyKey.OemComma] = ",";
        names[SnapshotHotkeyKey.OemMinus] = "-";
        names[SnapshotHotkeyKey.OemPeriod] = ".";
        names[SnapshotHotkeyKey.OemQuestion] = "/";
        names[SnapshotHotkeyKey.OemTilde] = "`";
        names[SnapshotHotkeyKey.OemOpenBrackets] = "[";
        names[SnapshotHotkeyKey.OemPipe] = "\\";
        names[SnapshotHotkeyKey.OemCloseBrackets] = "]";
        names[SnapshotHotkeyKey.OemQuotes] = "'";
        names[SnapshotHotkeyKey.OemBackslash] = "OemBackslash";
        return names;
    }
}
