using Beutl.Media;

namespace Beutl.Models;

/// <summary>
/// Bounds how many rendered frames wait for their consumer: the playback clock, or the encoder during export.
/// </summary>
/// <remarks>
/// A waiting frame is a renderer snapshot in RgbaF16, 8 bytes per pixel, held outside the frame cache budget. A
/// fixed frame count therefore holds gigabytes at 4K, so the count comes from a byte budget instead.
/// </remarks>
internal static class ReadAheadBudget
{
