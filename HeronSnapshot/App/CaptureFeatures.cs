namespace Snap;

internal static class CaptureFeatures
{
    internal static CaptureSettings Current { get; set; } = new();
    internal static bool Screenshots => Current.Screenshots;
    internal static bool Recording => Current.Recording;
}
