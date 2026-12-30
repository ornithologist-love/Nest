namespace OpenMind.ViewModels;

public sealed class SaveChangesWindowViewModel(string? documentName)
{
    public string Message { get; } = Tr("files.saveChangesAsk", documentName ?? Tr("defaults.untitled"));
}
