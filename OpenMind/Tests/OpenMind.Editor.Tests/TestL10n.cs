using System.Runtime.CompilerServices;

namespace OpenMind.Editor.Tests;

internal static class TestL10n
{
    [ModuleInitializer]
    internal static void PinChinese() => L10n.UseSettingForTests("zh-Hans");
}
