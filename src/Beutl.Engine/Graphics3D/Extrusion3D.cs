using System.ComponentModel.DataAnnotations;
using System.Numerics;
using System.Runtime.InteropServices;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Textures;
using Beutl.Language;
using Beutl.Media;
using SkiaSharp;

namespace Beutl.Graphics3D;

/// <summary>
/// Extrudes the outline of 2D shapes, text and, traced from their pixels, other drawables into a solid with depth.
/// </summary>
/// <remarks>
/// <para>
/// It takes the drawables that come before it in the flow, or its own <see cref="Children"/>, lays them out as a 2D
/// scene the size of the 3D scene would, and extrudes the area they paint, fill and stroke, by <see cref="Depth"/>.
/// By default the area is taken before filter effects, and clips, masks, images and video add nothing to it. With
/// <see cref="OutlineSource"/> set to <see cref="ExtrusionOutlineSource.Pixels"/> it is traced from what they draw.
/// </para>
/// <para>
/// With the default camera the front face lies at z = 0 where the drawables are in 2D, and the solid extends away
/// from the viewer. <see cref="Object3D.Rotation"/> and <see cref="Object3D.Scale"/> act about the solid's center.
/// <see cref="Object3D.Material"/> covers the front and back faces, and <see cref="SideMaterial"/> the side walls.
/// With <see cref="ShowPaintOnFaces"/> the faces show the drawables as 2D draws them, in place of the material's
/// color map, and with <see cref="ShowPaintOnSides"/> the side walls show the colors 2D draws along the outline.
/// </para>
/// <para>
/// <see cref="BevelSize"/> and <see cref="BevelDepth"/> bevel the edges of both faces, with a flat chamfer or, by
/// <see cref="BevelProfile"/>, a rounded one. The bevel is cut inward: the silhouette and the solid's placement
/// stay as they are without one, and the flat part of each face shrinks. The bevel belongs to the faces, so it
/// shows what they show.
/// </para>
/// </remarks>
[Display(Name = nameof(GraphicsStrings.Extrusion3D), ResourceType = typeof(GraphicsStrings))]
public sealed partial class Extrusion3D : Object3D, IFlowInputOperator, INestedInputs
{
    public Extrusion3D()
    {
        ScanProperties<Extrusion3D>();
    }

    /// <summary>
    /// Gets how far the solid extends along Z.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Depth), ResourceType = typeof(GraphicsStrings))]
    [Range(0.001f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> Depth { get; } = Property.CreateAnimatable(40f);

    /// <summary>
    /// Gets what the outline the solid is extruded from is taken from.
    /// </summary>
    /// <remarks>
    /// <see cref="ExtrusionOutlineSource.Shapes"/>, the default, takes the outlines of the shapes and text as exact
    /// curves, before filter effects; images, video, masks and clips add nothing.
    /// <see cref="ExtrusionOutlineSource.Pixels"/> traces the opaque part of a 2D render of the drawables at one pixel
    /// per canvas unit, so filter effects, masks, images and video shape the solid too, and its sides follow the edges
    /// of the pixels, also past the canvas's edges. A render longer than 8192 pixels or larger than 4096 by 4096 is
    /// traced scaled down to fit, and specks smaller than four units by four are left out. The render is read back from
    /// the GPU whenever the drawables change, which is slow for video and animated effects.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_OutlineSource), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ExtrusionOutlineSource> OutlineSource { get; } = Property.CreateExpression(ExtrusionOutlineSource.Shapes);

    /// <summary>
    /// Gets how far the bevel of the front and back edges reaches inward from the outline, in canvas units.
    /// </summary>
    /// <remarks>
    /// Zero, the default, gives no bevel, and so does a size below a twentieth of a unit. Where the shape is
    /// narrower than twice the size, the bevels of its two sides meet in a ridge halfway across, below the face,
    /// and slope as steeply as everywhere else, so that part has no flat face left. Changing the size builds the
    /// faces again, which is slow for long text when it is animated.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelSize), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> BevelSize { get; } = Property.CreateAnimatable(0f);

    /// <summary>
    /// Gets how far the bevel of the front and back edges reaches along Z, in canvas units.
    /// </summary>
    /// <remarks>
    /// It takes effect once <see cref="BevelSize"/> is above zero, and zero gives no bevel. Each bevel is at most
    /// half of <see cref="Depth"/> deep, where the front and the back bevel meet and no side wall is left.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelDepth), ResourceType = typeof(GraphicsStrings))]
    [Range(0f, float.MaxValue), NumberStep(1, 0.1)]
    public IExpressionProperty<float> BevelDepth { get; } = Property.CreateAnimatable(4f);

    /// <summary>
    /// Gets the shape of the bevel across its width.
    /// </summary>
    /// <remarks>
    /// <see cref="ExtrusionBevelProfile.Chamfer"/>, the default, is a flat slope.
    /// <see cref="ExtrusionBevelProfile.Round"/> is a quarter of an ellipse whose radii are <see cref="BevelSize"/>
    /// and <see cref="BevelDepth"/>: it leaves the side wall along the wall and arrives on the face along the
    /// face. It is built from a fixed number of flat steps and shaded as the curve, and has several times the
    /// chamfer's triangles.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_BevelProfile), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<ExtrusionBevelProfile> BevelProfile { get; } = Property.CreateExpression(ExtrusionBevelProfile.Chamfer);

    /// <summary>
    /// Gets whether the front and back faces show the drawables as 2D draws them.
    /// </summary>
    /// <remarks>
    /// The drawables' own rendering, fills, gradients and strokes, takes the place of the color map of
    /// <see cref="Object3D.Material"/> on both faces, and the material's color multiplies it. The side walls have
    /// an option of their own, <see cref="ShowPaintOnSides"/>. The paint's opacity is not carried: the solid stays
    /// opaque, and the paint shows at full strength wherever it covers a face.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_ShowPaintOnFaces), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShowPaintOnFaces { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Gets whether the side walls show the colors 2D draws along the outline.
    /// </summary>
    /// <remarks>
    /// The color the drawables have at each point of the outline, a stroke's where there is one and the fill's
    /// otherwise, runs straight along the depth. As on the faces, it takes the place of the color map of the walls'
    /// material, the material's color multiplies it, and its opacity is not carried. The other maps of that
    /// material do not vary along the depth while this is on. A bevel belongs to the faces and follows
    /// <see cref="ShowPaintOnFaces"/>.
    /// </remarks>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_ShowPaintOnSides), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<bool> ShowPaintOnSides { get; } = Property.CreateAnimatable(false);

    /// <summary>
    /// Gets the material of the side walls. When it is null, the walls use <see cref="Object3D.Material"/>.
    /// </summary>
    [Display(Name = nameof(GraphicsStrings.Extrusion3D_SideMaterial), ResourceType = typeof(GraphicsStrings))]
    public IExpressionProperty<Material3D?> SideMaterial { get; } = Property.CreateExpression<Material3D?>();

    [SuppressResourceClassGeneration]
    [Display(Name = nameof(GraphicsStrings.Children), ResourceType = typeof(GraphicsStrings))]
    public IListProperty<Drawable> Children { get; } = Property.CreateList<Drawable>();

    IEnumerable<EngineObject> INestedInputs.NestedInputs => Children;

    FlowInputKind IFlowInputOperator.RequiredInput => FlowInputKind.Drawable;

    bool IFlowInputOperator.HasNestedInput => Children.Count > 0;

    string IFlowInputOperator.MissingInputMessage => MessageStrings.FlowInputMissingDrawable;

    public partial class Resource
    {
        private readonly FlowChildren _children = new(keepsFlowInputs: false);

        // The faces and the walls of the solid at unit depth, in canvas coordinates. They belong to this resource
        // alone, so nothing reconciles them and a rebuild bumps their versions itself.
        private readonly ModelMesh.Resource _faces = new() { Vertices = [], Indices = [] };
        private readonly ModelMesh.Resource _walls = new() { Vertices = [], Indices = [] };

        // What 2D draws of the drawables over _paintBounds of the canvas, which the faces and the walls show as their
        // color map.
        private readonly DrawableContentTexture _paint = new();

        private FontManager? _fonts;

        // Moves whenever reconciliation changes the children, so a layout can tell that the outline may differ.
        private int _childrenRevision;

        // What the last layout read. While it stays as it is, the drawables paint what they painted then and the
        // solid is bevelled as it was.
        private ((int Children, Size Canvas, long Fonts, ExtrusionOutlineSource Source) Collect, PaintedParts Painted, Bevel Bevel)? _laidOutFrom;

        // What the paths in _builtFrom were collected from. The drawables paint the same paths while it stays as it is,
        // so a change to the bevel or to which parts show the paint does not collect them again, which for traced pixels
        // means rendering and reading the drawables back.
        private (int Children, Size Canvas, long Fonts, ExtrusionOutlineSource Source)? _collectedFrom;

        // The paths the outline was built from, or null before the first layout.
        private PaintedPaths? _builtFrom;

        // The outline of _builtFrom, or null when the paths fill nothing.
        private ExtrusionOutline? _outline;

        // The bevel's outlines on _outline for the size in _bevelOutlinesSize, which is null while none were asked
        // for. They are null as well when they could not be built, and the solid is then built without a bevel.
        private ExtrusionBevel? _bevelOutlines;
        private float? _bevelOutlinesSize;

        // What the meshes were built from. They are built from kept outlines, so this is the fast part.
        private (ExtrusionOutline? Outline, ExtrusionBevel? Bevel, float BevelDepth, ExtrusionBevelProfile Profile, PaintedParts Painted)? _meshesBuiltFrom;

        // The parts whose meshes were built to show the paint: their texture coordinates differ.
        private PaintedParts _builtForPaint;

        private bool _hasOutline;
        private Vector2 _center;
        private Rect _paintBounds;
        private Size _canvasSize;

        public List<Drawable.Resource> Children
        {
            get => _children.Items;
            set => _children.Items = value;
        }

        // The mesh is built at unit depth around the outline's center, so Depth only scales Z and never rebuilds it.
        internal override Matrix4x4 ContentMatrix
            => Matrix4x4.CreateTranslation(-_center.X, -_center.Y, 0) * Matrix4x4.CreateScale(1, 1, ClampedDepth);

        // Places the solid's center where the drawables sit on the canvas and half the depth behind z = 0, so the
        // front face lies at z = 0 and Rotation and Scale act about the center.
        internal override Vector3 ContentOffset
            => _hasOutline
