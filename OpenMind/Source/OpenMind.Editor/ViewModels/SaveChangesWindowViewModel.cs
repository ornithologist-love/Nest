namespace OpenMind.ViewModels;

public sealed class SaveChangesWindowViewModel(string? documentName)
{
    public string Message { get; } = $"是否保存对“{documentName ?? "未命名"}”的更改？";
}
