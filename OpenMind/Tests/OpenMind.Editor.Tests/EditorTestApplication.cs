using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using OpenMind.Views;

namespace OpenMind.Editor.Tests;

public sealed class EditorTestApplication : Application
{
    // Avalonia caches resources and typefaces across tests; reuse a dispatcher instead of switching owner threads.
    internal static HeadlessUnitTestSession Session { get; } = HeadlessUnitTestSession.StartNew(typeof(EditorTestApplication));

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<EditorTestApplication>()
        .UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        var heron = new Uri("avares://Heron.ClientControls/");
        Resources.MergedDictionaries.Add(new ResourceInclude(heron) { Source = new Uri(heron, "Themes/Controls.axaml") });
        Styles.Add(new StyleInclude(heron) { Source = new Uri(heron, "Themes/HeronTheme.axaml") });
        OpenMindWorkspace.InstallEditorStyles(Styles);
    }
}
