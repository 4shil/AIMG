using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Graphics.Backend;

namespace Beutl.Graphics3D.Gizmo;

/// <summary>
/// Vertex structure for gizmo rendering with position and color.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct GizmoVertex
{
    public Vector3 Position;
    public Vector3 Color;

    public GizmoVertex(Vector3 position, Vector3 color)
    {
        Position = position;
        Color = color;
    }

    /// <summary>
    /// Gets the vertex input description for <see cref="GizmoVertex"/>.
    /// </summary>
    public static VertexInputDescription GetVertexInputDescription()
    {
        return new VertexInputDescription
        {
            Bindings =
            [
                new VertexBindingDescription
                {
                    Binding = 0,
                    Stride = (uint)Marshal.SizeOf<GizmoVertex>(),
                    InputRate = VertexInputRate.Vertex
                }
            ],
            Attributes =
            [
                new VertexAttributeDescription
                {
                    Binding = 0,
                    Location = 0,
                    Format = VertexFormat.Float3,
                    Offset = 0
                },
                new VertexAttributeDescription
                {
                    Binding = 0,
                    Location = 1,
                    Format = VertexFormat.Float3,
                    Offset = (uint)Marshal.OffsetOf<GizmoVertex>(nameof(Color))
                }
            ]
        };
    }
}

/// <summary>
/// Static class for generating gizmo mesh geometry.
/// </summary>
internal static class GizmoMesh
{
    // Axis colors
    public static readonly Vector3 XAxisColor = new(1f, 0.2f, 0.2f); // Red
    public static readonly Vector3 YAxisColor = new(0.2f, 1f, 0.2f); // Green
    public static readonly Vector3 ZAxisColor = new(0.2f, 0.4f, 1f); // Blue

    // Plane colors: each plane takes the color of the axis normal to it
    public static readonly Vector3 XYPlaneColor = ZAxisColor;
    public static readonly Vector3 YZPlaneColor = XAxisColor;
    public static readonly Vector3 ZXPlaneColor = YAxisColor;
    public static readonly Vector3 CenterColor = new(0.9f, 0.9f, 0.9f); // White/Gray for center
    public static readonly Vector3 SelectionMarkerColor = new(1f, 0.78f, 0.2f); // Warm amber for multi-select markers

    // Gizmo dimensions (the lengths shared with GizmoHitTester are in GizmoDimensions)
    private const float ArrowShaftRadius = 0.02f;
    private const float ArrowHeadRadius = 0.06f;
    private const float ArrowHeadLength = 0.15f;
    private const int CircleSegments = 16;

    private const float RotateRingThickness = 0.02f;
    private const int RotateRingSegments = 48;

    private const float ScaleCubeSize = 0.08f;

    // Center cube for uniform scale
    private const float CenterCubeSize = 0.12f;

    public const float SpotLightMarkerLength = 0.28f;

    /// <summary>
    /// Creates translation gizmo geometry (3 arrows along X, Y, Z axes plus plane indicators).
    /// </summary>
    public static void CreateTranslateGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis arrow (red)
        CreateArrow(Vector3.Zero, Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis arrow (green)
        CreateArrow(Vector3.Zero, Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis arrow (blue)
        CreateArrow(Vector3.Zero, Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        // XY plane indicator (blue)
        CreatePlaneQuad(Vector3.UnitX, Vector3.UnitY, XYPlaneColor, vertexList, indexList);

        // YZ plane indicator (red)
        CreatePlaneQuad(Vector3.UnitY, Vector3.UnitZ, YZPlaneColor, vertexList, indexList);

        // ZX plane indicator (green)
        CreatePlaneQuad(Vector3.UnitZ, Vector3.UnitX, ZXPlaneColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates rotation gizmo geometry (3 rings for X, Y, Z rotation).
    /// </summary>
    public static void CreateRotateGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis ring (red) - rotates around X, so ring is in YZ plane
        CreateRing(Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis ring (green) - rotates around Y, so ring is in XZ plane
        CreateRing(Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis ring (blue) - rotates around Z, so ring is in XY plane
        CreateRing(Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates scale gizmo geometry (3 lines with cubes at the end plus center cube for uniform scale).
    /// </summary>
    public static void CreateScaleGizmo(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();

        // X axis (red)
        CreateScaleAxis(Vector3.UnitX, XAxisColor, vertexList, indexList);

        // Y axis (green)
        CreateScaleAxis(Vector3.UnitY, YAxisColor, vertexList, indexList);

        // Z axis (blue)
        CreateScaleAxis(Vector3.UnitZ, ZAxisColor, vertexList, indexList);

        // Center cube for uniform scale (white/gray)
        CreateCube(Vector3.Zero, CenterCubeSize, CenterColor, vertexList, indexList);

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    /// <summary>
    /// Creates a small diamond marker placed at each selected object's origin during multi-select.
    /// </summary>
    public static void CreateSelectionMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        const float r = 0.085f;
        vertices =
        [
            new(new Vector3(0, r, 0), SelectionMarkerColor),
            new(new Vector3(r, 0, 0), SelectionMarkerColor),
            new(new Vector3(0, 0, r), SelectionMarkerColor),
            new(new Vector3(-r, 0, 0), SelectionMarkerColor),
            new(new Vector3(0, 0, -r), SelectionMarkerColor),
            new(new Vector3(0, -r, 0), SelectionMarkerColor),
        ];

        indices =
        [
            0, 1, 2,  0, 2, 3,  0, 3, 4,  0, 4, 1,
            5, 2, 1,  5, 3, 2,  5, 4, 3,  5, 1, 4,
            // Back faces so the marker renders regardless of cull winding
            0, 2, 1,  0, 3, 2,  0, 4, 3,  0, 1, 4,
            5, 1, 2,  5, 2, 3,  5, 3, 4,  5, 4, 1,
        ];
    }

    public static void CreatePointLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float r = 0.12f;
        Vector3 px = new(r, 0, 0);
        Vector3 nx = new(-r, 0, 0);
        Vector3 py = new(0, r, 0);
        Vector3 ny = new(0, -r, 0);
        Vector3 pz = new(0, 0, r);
        Vector3 nz = new(0, 0, -r);
        AddDoubleSidedTriangle(vertexList, indexList, pz, px, py, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, py, nx, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, nx, ny, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, pz, ny, px, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, py, px, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, nx, py, 1.0f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, ny, nx, 0.5f);
        AddDoubleSidedTriangle(vertexList, indexList, nz, px, ny, 1.0f);
        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    public static void CreateSpotLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float length = SpotLightMarkerLength;
        const float radius = 0.13f;
        const int segments = 24;
        Vector3 tip = Vector3.Zero;
        Vector3 ringCenter = new(0, 0, length);

        for (int i = 0; i < segments; i++)
        {
            float angle = i * MathF.PI * 2f / segments;
            float nextAngle = (i + 1) * MathF.PI * 2f / segments;
            Vector3 p0 = new(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius, length);
            Vector3 p1 = new(MathF.Cos(nextAngle) * radius, MathF.Sin(nextAngle) * radius, length);
            float sideBrightness = (i & 1) == 0 ? 1.0f : 0.5f;
            AddDoubleSidedTriangle(vertexList, indexList, tip, p0, p1, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, ringCenter, p1, p0, 0.75f);
        }

        vertices = vertexList.ToArray();
        indices = indexList.ToArray();
    }

    public static void CreateDirectionalLightMarker(out GizmoVertex[] vertices, out uint[] indices)
    {
        var vertexList = new List<GizmoVertex>();
        var indexList = new List<uint>();
        const float length = 0.36f;
        const float shaftRadius = 0.03f;
        const float headRadius = 0.09f;
        const float headLength = 0.14f;
        const int segments = 24;
        float zStart = -length * 0.5f;
        float zTip = length * 0.5f;
        float zHeadBase = zTip - headLength;
        Vector3 tip = new(0, 0, zTip);
        Vector3 headCenter = new(0, 0, zHeadBase);
        Vector3 shaftStartCenter = new(0, 0, zStart);

        for (int i = 0; i < segments; i++)
        {
            float angle = i * MathF.PI * 2f / segments;
            float nextAngle = (i + 1) * MathF.PI * 2f / segments;
            float cos = MathF.Cos(angle);
            float sin = MathF.Sin(angle);
            float nextCos = MathF.Cos(nextAngle);
            float nextSin = MathF.Sin(nextAngle);

            Vector3 s0 = new(cos * shaftRadius, sin * shaftRadius, zStart);
            Vector3 s1 = new(nextCos * shaftRadius, nextSin * shaftRadius, zStart);
            Vector3 s2 = new(nextCos * shaftRadius, nextSin * shaftRadius, zHeadBase);
            Vector3 s3 = new(cos * shaftRadius, sin * shaftRadius, zHeadBase);
            // Two dark sides keep a white light's arrow readable on a white background from any direction.
            float sideBrightness = 0.2f + 0.8f * cos * cos;
            AddDoubleSidedTriangle(vertexList, indexList, s0, s1, s2, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, s0, s2, s3, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, shaftStartCenter, s1, s0, 0.75f);

            Vector3 h0 = new(cos * headRadius, sin * headRadius, zHeadBase);
            Vector3 h1 = new(nextCos * headRadius, nextSin * headRadius, zHeadBase);
            AddDoubleSidedTriangle(vertexList, indexList, tip, h0, h1, sideBrightness);
            AddDoubleSidedTriangle(vertexList, indexList, headCenter, h1, h0, 0.4f);
        }

