using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// The part of a scene that an export renders: from the frame of the scene's rate nearest its start, where the preview
/// begins (<see cref="PlaybackRange"/>), to the end of the scene.
/// </summary>
/// <remarks>
/// A start can lie between two frames, as shuttle playback leaves the playhead, and frames counted from there would show
/// each cut one frame late.
/// </remarks>
internal static class ExportRange
{
    public static TimeRange From(Scene scene)
    {
