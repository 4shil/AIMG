using Beutl.Graphics;
using Beutl.Media;

namespace Beutl.Models;

/// <summary>
/// Preview render-quality selector. Resolves to the renderer output scale, clamped to (0, 1].
/// </summary>
public enum RenderScale
{
    /// <summary>Full resolution: output scale 1.0.</summary>
    Full,

    /// <summary>Half resolution: <c>s_out = 0.5</c>.</summary>
    Half,

    /// <summary>Quarter resolution: <c>s_out = 0.25</c>.</summary>
    Quarter,

    /// <summary>Fit the frame into the on-screen previewer (capped at full).</summary>
