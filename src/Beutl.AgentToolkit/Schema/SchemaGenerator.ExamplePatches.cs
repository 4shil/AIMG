using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Media;
using Beutl.ProjectSystem;
using static Beutl.AgentToolkit.Schema.SamplePatchBuilder;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    private static readonly TimeSpan s_exampleElementLength = TimeSpan.FromSeconds(8);

    private static DeclarativeExample CreateNewElementSkeletonExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string textType = IdentityHelper.WriteDiscriminator(typeof(TextBlock));

        return new DeclarativeExample(
            "insert-new-element-skeleton",
            "Minimal structure-only patch for inserting one new timeline Element with one new TextBlock object. Use this to copy the required Element/Object $type shape without cloning a full-scene starter. Omit Id for genuinely new Elements and Objects; keep Id only when modifying an existing parent.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "new-text-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 10,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = textType,
                        [nameof(CoreObject.Name)] = "new-text",
                        [nameof(TextBlock.Text)] = "Title"
                    })
                })
            });
    }

    private static DeclarativeExample CreateScriptDrawableExample()
    {
        var drawable = new CSharpScriptDrawable
        {
            Name = { Value = "Animated line" },
            Script =
            {
                Value = """
                    Canvas.LineWidth = GetNumber("lineWidth");
                    Canvas.StrokeStyle = GetColor("lineColor");
                    Canvas.LineCap = StrokeCap.Round;
                    float start = Width / 8;
                    float end = Lerp(start, Width - start, Clamp(Progress, 0f, 1f));
                    Canvas.BeginPath();
                    Canvas.MoveTo(start, Height / 2);
                    Canvas.LineTo(end, Height / 2);
                    Canvas.Stroke();
                    """
            },
            Parameters =
            {
                new NumberScriptParameter { Name = { Value = "lineWidth" }, Value = { Value = 8 } },
                new ColorScriptParameter { Name = { Value = "lineColor" }, Value = { Value = Colors.CornflowerBlue } }
            }
        };
        Element element = CreateElement("Line draw-on", zIndex: 10, TimeSpan.FromSeconds(2), drawable);

        return new DeclarativeExample(
            "insert-script-drawable",
            "Draws a line across the scene as Progress increases. Change lineWidth and lineColor in Parameters to customize the stroke.",
            new JsonObject { ["Elements"] = new JsonArray(SerializeWithoutIds(element)) });
    }

    // The page of the example below, which its description holds and the tests write to a file.
    private const string PageSketch = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Launch day"},
          {"id":"titleSize","type":"number","label":"Title size","default":96},
          {"id":"accent","type":"color","label":"Accent color","default":"#3f34f0"},
          {"id":"showBar","type":"boolean","label":"Show the accent bar","default":true}
        ]'>
        <head>
        <style>
          body { margin: 0; padding: 120px; font-family: sans-serif; color: #fff; }
          #bar { width: 160px; height: 12px; background: var(--accent); }
          #title { font-size: calc(var(--titleSize) * 1px); }
        </style>
        </head>
        <body>
        <div id="bar"></div>
        <h1 id="title" data-var-text="title">Launch day</h1>
        <script>
          const v = window.__hyperframes.getVariables();
          document.getElementById("bar").style.display = v.showBar ? "" : "none";
          window.__hf = { duration: 4, seek(t) { document.getElementById("title").style.opacity = Math.min(1, t * 2); } };
        </script>
        </body>
        </html>
        """;

    private static DeclarativeExample CreateHtmlClipExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string htmlClipType = IdentityHelper.WriteDiscriminator(typeof(HtmlClip));

        return new DeclarativeExample(
            "insert-html-clip",
            "Minimal patch for one Element that draws an HTML page you wrote. Save the file below as card.html and set Source to its absolute path (a folder that holds index.html works too); the page follows the HyperFrames contract, window.__hf = { duration, seek(t) }, where t is in seconds from the Element's start. The page declares variables in data-composition-variables and uses them with data-var-text, data-var-src, var(--id) or getVariables(), and the clip gets one for each. Set the Element's Length to the time the page should show: the page's own duration does not set it. What the page leaves empty is transparent, so Elements below it show through. New Elements and Objects omit Id.\n\n" + PageSketch,
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "html-clip",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(4).ToString("c"),
                    [nameof(Element.ZIndex)] = 10,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = htmlClipType,
                        [nameof(CoreObject.Name)] = "page",
                        [nameof(HtmlClip.Source)] = "<absolute path of card.html, such as /path/to/card.html>"
                    })
                })
            });
    }

    // The composition of the example below, which its description holds and the tests write to a file.
    private const string CompositionSketch = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Title"},
          {"id":"titleSize","type":"number","label":"Title size","default":96},
          {"id":"caption","type":"string","label":"Caption","default":"Caption"},
          {"id":"background","type":"color","label":"Background color","default":"#101820"},
          {"id":"logoColor","type":"color","label":"Logo color","default":"#3f34f0"},
          {"id":"showLogo","type":"boolean","label":"Show the logo","default":true}
        ]'>
        <head>
        <style>
          #root { position: relative; width: 1280px; height: 720px; font-family: sans-serif; color: #fff; }
          .clip { position: absolute; margin: 0; }
          #backdrop { inset: 0; background: var(--background); }
          #title { left: 120px; top: 260px; font-size: calc(var(--titleSize) * 1px); }
          #logo { right: 80px; top: 60px; width: 120px; height: 120px; border-radius: 24px; background: var(--logoColor); }
          #caption { left: 120px; bottom: 80px; font-size: 36px; color: #cbd5e1; }
        </style>
        </head>
        <body>
        <div id="root" data-composition-id="main" data-start="0" data-duration="8" data-width="1280" data-height="720">
          <div id="backdrop" class="clip" data-start="0" data-duration="8" data-track-index="1"></div>
          <h1 id="title" class="clip" data-start="0.5" data-duration="4" data-track-index="2" data-var-text="title">Title</h1>
          <div id="logo" class="clip" data-start="1" data-duration="6.5" data-track-index="3"></div>
          <p id="caption" class="clip" data-start="2" data-duration="5" data-track-index="4" data-var-text="caption">Caption</p>
        </div>
        <script>
          const v = window.__hyperframes.getVariables();
          document.getElementById("logo").style.display = v.showLogo ? "" : "none";
          window.__hf = { duration: 8, seek(t) { document.getElementById("title").style.opacity = Math.min(1, Math.max(0, (t - 0.5) * 2)); } };
        </script>
        </body>
        </html>
        """;

    private static DeclarativeExample CreateHtmlCompositionExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string htmlClipType = IdentityHelper.WriteDiscriminator(typeof(HtmlClip));

        return new DeclarativeExample(
            "insert-html-composition",
            "Minimal patch for a composition: one HTML file whose top-level elements carry data-start, data-duration and data-track-index, written as HyperFrames compositions are. Save the file below as film.html and add one Element whose HtmlClip has it as Source, as this patch does. When apply_edit returns, the scene holds your Element as the page without its clips, on row 10 (its background and whatever is outside the clips), and an Element for each of the four clips, at the start and length the file gives and on the row its data-track-index asks for, counted up from the row of the page: backdrop on row 12, title on row 13, logo on row 14 and caption on row 15. createdIds names them. The page declares variables in data-composition-variables and uses them with data-var-text, data-var-src, var(--id) or getVariables(), and the page and each clip get one for each. The markup and styles show which clip uses which variable: data-var-text and var(--id). A person can then move, trim and restack each clip on the timeline and change a variable, and Beutl writes that back to data-start, data-duration, data-track-index and the variable's default. The Element's Length is the page's: set it to the composition's duration. Source is the absolute path of the file. New Elements and Objects omit Id.\n\n" + CompositionSketch,
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "film",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(8).ToString("c"),
                    [nameof(Element.ZIndex)] = 10,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = htmlClipType,
                        [nameof(CoreObject.Name)] = "page",
                        [nameof(HtmlClip.Source)] = "<absolute path of film.html, such as /path/to/film.html>"
                    })
                })
            });
    }

    private static DeclarativeExample CreateGeometryShapePathExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string geometryShapeType = IdentityHelper.WriteDiscriminator(typeof(GeometryShape));
        string pathGeometryType = IdentityHelper.WriteDiscriminator(typeof(PathGeometry));
        string pathFigureType = IdentityHelper.WriteDiscriminator(typeof(PathFigure));
        string lineSegmentType = IdentityHelper.WriteDiscriminator(typeof(LineSegment));
        string solidBrushType = IdentityHelper.WriteDiscriminator(typeof(SolidColorBrush));

        return new DeclarativeExample(
            "insert-new-geometry-shape-path",
            "Minimal patch for a bespoke vector GeometryShape built from a typed PathGeometry. Reach for GeometryShape instead of RectShape/EllipseShape when you need arrows, chevrons, brackets, crop marks, icons, or letter fragments. Paths are authored as typed segment objects, NOT an SVG path string: a PathGeometry holds Figures, each PathFigure has a StartPoint plus Segments of LineSegment/CubicBezierSegment/QuadraticBezierSegment/ConicSegment/ArcSegment; Point values serialize as 'x, y'. GeometryShape sizes to its geometry bounds (no Width/Height), and the drawn center lands at the alignment-resolved center plus the path bounds origin — author coordinates with the artwork's top-left at (0, 0) as this example does, never centered on (0, 0). This example draws a closed right-pointing play/arrow triangle; add more Figures, set IsClosed=false for open strokes with a Pen, or swap LineSegment for CubicBezierSegment (ControlPoint1/ControlPoint2/EndPoint) to get curves. New Elements and Objects omit Id.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "geometry-arrow-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 15,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = geometryShapeType,
                        [nameof(CoreObject.Name)] = "geometry-arrow",
                        [nameof(Shape.Fill)] = new JsonObject
                        {
                            ["$type"] = solidBrushType,
                            [nameof(SolidColorBrush.Color)] = "#ff3f34f0"
                        },
                        [nameof(GeometryShape.Data)] = new JsonObject
                        {
                            ["$type"] = pathGeometryType,
                            [nameof(PathGeometry.Figures)] = new JsonArray(new JsonObject
                            {
                                ["$type"] = pathFigureType,
                                [nameof(PathFigure.StartPoint)] = "0, 0",
                                [nameof(PathFigure.IsClosed)] = true,
                                [nameof(PathFigure.Segments)] = new JsonArray(
                                    new JsonObject
                                    {
                                        ["$type"] = lineSegmentType,
                                        [nameof(LineSegment.Point)] = "100, 55"
                                    },
                                    new JsonObject
                                    {
                                        ["$type"] = lineSegmentType,
                                        [nameof(LineSegment.Point)] = "0, 110"
                                    })
                            })
                        }
                    })
                })
            });
    }

    private static DeclarativeExample CreateNewAnimatedTextElementExample()
    {
        string elementType = IdentityHelper.WriteDiscriminator(typeof(Element));
        string textType = IdentityHelper.WriteDiscriminator(typeof(TextBlock));
        JsonObject opacityAnimation = CreateFloatAnimationWithLocalClock(
            (0, 0, typeof(LinearEasing)),
            (0.35, 100, typeof(SineEaseOut)),
            (1.65, 100, typeof(LinearEasing)),
            (2, 0, typeof(LinearEasing)));

        return new DeclarativeExample(
            "insert-new-animated-text-keyframes",
            "Minimal patch for inserting one new TextBlock object with a valid KeyFrameAnimation<float> on Opacity. New Elements and Objects omit Id; use schema-returned discriminators and keep UseGlobalClock=false key times inside Element.Length.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    ["$type"] = elementType,
                    [nameof(CoreObject.Name)] = "animated-text-element",
                    [nameof(Element.Start)] = TimeSpan.Zero.ToString("c"),
                    [nameof(Element.Length)] = TimeSpan.FromSeconds(2).ToString("c"),
                    [nameof(Element.ZIndex)] = 20,
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = textType,
                        [nameof(CoreObject.Name)] = "animated-text",
                        [nameof(TextBlock.Text)] = "Animated",
                        ["Animations"] = new JsonObject
                        {
                            ["Opacity"] = opacityAnimation
                        }
                    })
                })
            });
    }

    private static DrawableGroup CreateCameraRigGroup(string name)
    {
        return new DrawableGroup
        {
            Name = { Value = name },
            Transform =
            {
                Value = new TransformGroup
                {
                    Children =
                    {
                        new TranslateTransform(0, 0),
                        new ScaleTransform()
                    }
                }
            }
        };
    }

    private static JsonObject GetFlowGroupJson(JsonObject elementJson)
    {
        string groupDiscriminator = IdentityHelper.WriteDiscriminator(typeof(DrawableGroup));
        return ((JsonArray)elementJson[nameof(Element.Objects)]!)
            .OfType<JsonObject>()
            .Single(obj => string.Equals(obj["$type"]?.GetValue<string>(), groupDiscriminator, StringComparison.Ordinal));
    }

    private static void AddCameraRigPushInAnimations(JsonObject rigJson)
    {
        JsonObject scaleJson = GetTransformChildJson(rigJson, typeof(ScaleTransform));
        AddFloatAnimation(scaleJson, nameof(ScaleTransform.Scale), (0, 100, typeof(SineEaseInOut)), (8, 106, typeof(SineEaseInOut)));
        JsonObject translateJson = GetTransformChildJson(rigJson, typeof(TranslateTransform));
        AddFloatAnimation(translateJson, nameof(TranslateTransform.X), (0, 0, typeof(SineEaseInOut)), (8, -48, typeof(SineEaseInOut)));
    }

    private static DeclarativeExample CreateCameraRigPushInExample()
    {
        DrawableGroup rig = CreateCameraRigGroup("[role:camera-rig] Shot 1 camera");
        var title = new TextBlock
        {
            Name = { Value = "Shot 1 hero title" },
            Text = { Value = "Camera move" },
            Size = { Value = 96 },
            Fill = { Value = new SolidColorBrush(Colors.White) }
        };

        Element element = CreateElement("[role:camera-rig] Shot 1 rig", zIndex: 10, s_exampleElementLength, title);
        element.AddObject(rig);
        JsonObject elementJson = SerializeWithoutIds(element);
        AddCameraRigPushInAnimations(GetFlowGroupJson(elementJson));

        return new DeclarativeExample(
            "insert-camera-rig-push-in",
            "Camera move for a 2D shot with a single input, using same-Element flow; with more than one object use insert-camera-rig-portal so each keeps its own timeline row. Element.Objects contains the title, PortalObject(Count=0, Clear=false), then the [role:camera-rig] DrawableGroup with empty Children. The group consumes the earlier drawable; author the input in Element.Objects rather than in the group's Children. Keep the portal immediately before the group. Count=0 pulls no timeline rows and Clear=false retains the earlier object. Animate the rig's TransformGroup for a slow eased push-in (ScaleTransform.Scale 100 -> 106, in percent) and slight pan (TranslateTransform.X; camera-left = rig-right). The input shares the Element's Start/Length. Keep locked background plates outside the rig in their own Elements.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(elementJson)
            });
    }

    private static DeclarativeExample CreateCameraRigPortalExample()
    {
        DrawableGroup rig = CreateCameraRigGroup("[role:camera-rig] Shot 2 camera");
        Element rigElement = CreateElement("[role:camera-rig] Shot 2 rig", zIndex: 10, s_exampleElementLength, rig);
        ((PortalObject)rigElement.Objects[0]).Count.Value = 2;

        Element plateElement = CreateElement(
            "[role:text-backing] Shot 2 title plate",
            zIndex: 11,
            s_exampleElementLength,
            new RectShape
            {
                Name = { Value = "[role:text-backing] Shot 2 title plate" },
                Width = { Value = 760 },
                Height = { Value = 240 },
                Fill = { Value = CreateLinearGradient("#ff1c2a4a", "#ff2f4a7a") }
            });

        Element titleElement = CreateElement(
            "Shot 2 hero title",
            zIndex: 12,
            s_exampleElementLength,
            new TextBlock
            {
                Name = { Value = "Shot 2 hero title" },
                Text = { Value = "Camera move" },
                Size = { Value = 96 },
                Fill = { Value = new SolidColorBrush(Colors.White) }
            });

        JsonObject rigJson = SerializeWithoutIds(rigElement);
        AddCameraRigPushInAnimations(GetFlowGroupJson(rigJson));

        return new DeclarativeExample(
            "insert-camera-rig-portal",
            "Camera move for a 2D shot using timeline flow, preferred so each input keeps its own timing and timeline row. The rig Element at ZIndex 10 holds PortalObject(Count=2) followed by a DrawableGroup with empty Children. Put the source drawables in Elements on the two rows below it (ZIndex 11 and 12), rather than in the group's Children. The portal pulls active Elements in the inclusive span rigZIndex+1..rigZIndex+Count out of normal composition, and the group consumes their output while each source keeps its own Start/Length. Count is a layer span, not an object count. Keep the rig active while its sources need grouping; sources render ungrouped outside that time. The same input arrangement applies to other IFlowOperators such as DrawableDecorator, SoundGroup, DrawableObject3D, and Scene3D, using their compatible input types. See insert-camera-rig-push-in for same-Element inputs and insert-scene3d-camera-rig for a 3D camera rig.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(
                    rigJson,
                    SerializeWithoutIds(plateElement),
                    SerializeWithoutIds(titleElement))
            });
    }

    private static DeclarativeExample CreateBrushAndEffectExample()
    {
        var brush = new LinearGradientBrush
        {
            GradientStops =
            {
                new GradientStop(Color.FromRgb(0x1a, 0xd8, 0xff), 0),
                new GradientStop(Color.FromRgb(0xff, 0x45, 0xb5), 1)
            }
        };

        var effects = new FilterEffectGroup
        {
            Children =
            {
                CreateBlur(8),
                CreateBrightness(115)
            }
        };

        return new DeclarativeExample(
            "apply-gradient-fill-and-effect-chain",
            "Patch snippet for applying a gradient brush and a filter effect chain to a drawable such as RectShape. Omit Id on new nested objects to insert them; include Ids from read_document to update or delete existing GradientStops and effect Children.",
            new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = "<element-id>",
                    [nameof(Element.Objects)] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = "<drawable-id>",
                        [nameof(Shape.Fill)] = SerializeWithoutIds(brush),
                        [nameof(Drawable.FilterEffect)] = SerializeWithoutIds(effects)
                    })
                })
            });
    }

    private static DeclarativeExample CreateScene3DCubeAndLightsExample()
    {
        var scene3D = new Scene3D
        {
            Name = { Value = "3D scene" },
            AmbientIntensity = { Value = 0.25f },
            Camera =
            {
                Value = new PerspectiveCamera
                {
                    Position = { Value = new Vector3(0, -140, -820) },
                    Target = { Value = Vector3.Zero },
                    Up = { Value = -Vector3.UnitY },
                    FieldOfView = { Value = 55f }
                }
            }
        };
        Element sceneElement = CreateElement("3D scene", zIndex: 10, s_exampleElementLength, scene3D);
        ((PortalObject)sceneElement.Objects[0]).Count.Value = 3;

        var cube = new Cube3D
        {
            Name = { Value = "Hero cube" },
            Width = { Value = 200f },
            Height = { Value = 200f },
            Depth = { Value = 200f },
            Rotation = { Value = new Vector3(18f, 32f, 0f) },
            Material =
            {
                Value = new PBRMaterial
                {
                    Albedo = { Value = Color.Parse("#ff4a90e2") },
                    Metallic = { Value = 0.2f },
                    Roughness = { Value = 0.4f }
                }
            }
        };
        Element cubeElement = CreateElement("Hero cube", zIndex: 11, s_exampleElementLength, cube);

