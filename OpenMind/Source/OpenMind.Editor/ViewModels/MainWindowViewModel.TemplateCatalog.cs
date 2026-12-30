using OpenMind.MindView;

namespace OpenMind.ViewModels;

internal sealed record StarterTemplate(string Name, string Category, string Description, string Markdown,
    MapArrangement Arrangement, MapPalette Palette, BranchLine Line);

public partial class MainWindowViewModel
{
    internal static IReadOnlyList<StarterTemplate> StarterTemplates =>
    [
        new(Tr("template.productPlan.name"), Tr("template.category.product"), Tr("template.productPlan.desc"), ProductPlanTemplateMarkdown, MapArrangement.BothSides, MapPalette.Ocean, BranchLine.Curve),
        new(Tr("template.roadmap.name"), Tr("template.category.product"), Tr("template.roadmap.desc"), Tr("template.roadmap.md"), MapArrangement.Right, MapPalette.Forest, BranchLine.RoundedElbow),
        new(Tr("template.wbs.name"), Tr("template.category.product"), Tr("template.wbs.desc"), Tr("template.wbs.md"), MapArrangement.Down, MapPalette.Indigo, BranchLine.Elbow),
        new(Tr("template.meeting.name"), Tr("template.category.collab"), Tr("template.meeting.desc"), MeetingNotesTemplateMarkdown, MapArrangement.Right, MapPalette.Rainbow, BranchLine.RoundedFold),
        new(Tr("template.decision.name"), Tr("template.category.collab"), Tr("template.decision.desc"), Tr("template.decision.md"), MapArrangement.BothSides, MapPalette.Clay, BranchLine.RoundedElbow),
        new(Tr("template.retro.name"), Tr("template.category.collab"), Tr("template.retro.desc"), Tr("template.retro.md"), MapArrangement.Right, MapPalette.Sunset, BranchLine.Curve),
        new(Tr("template.study.name"), Tr("template.category.learn"), Tr("template.study.desc"), StudyNotesTemplateMarkdown, MapArrangement.BothSides, MapPalette.Forest, BranchLine.Curve),
        new(Tr("template.reading.name"), Tr("template.category.learn"), Tr("template.reading.desc"), Tr("template.reading.md"), MapArrangement.Right, MapPalette.Pastel, BranchLine.RoundedFold),
        new(Tr("template.brainstorm.name"), Tr("template.category.learn"), Tr("template.brainstorm.desc"), Tr("template.brainstorm.md"), MapArrangement.BothSides, MapPalette.Rainbow, BranchLine.Dashed),
    ];

    internal Task CreateTemplateAsync(StarterTemplate template) =>
        RunFileOperationAsync(() => ApplyStarterTemplateAsync(template.Name, template.Markdown, template));
}
