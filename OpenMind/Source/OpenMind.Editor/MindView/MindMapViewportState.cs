using Avalonia;

namespace OpenMind.MindView;

// Relative to the root so a different layout origin or viewport size does not move the user's view.
internal readonly record struct MindMapViewportState(double Zoom, Vector CenterFromRoot);
