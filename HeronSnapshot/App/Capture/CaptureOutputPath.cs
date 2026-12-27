using System;
using System.IO;

namespace Snap.Capture;

internal static class CaptureOutputPath
{
    internal static string GetDirectory(bool video)
    {
        string root = Environment.GetFolderPath(video ? Environment.SpecialFolder.MyVideos : Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(root))
            root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), video ? "Videos" : "Pictures");
        string directory = Path.Combine(root, "HeronSnapshot");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
