using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Services.LibraryThumbnails;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Particles;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Language;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.Editor.Services;

// The built-in items registered in each host's library.
internal static class LibraryRegistrar
{
    public static void RegisterAll(LibraryService library)
    {
        library
            .AddMultiple(GraphicsStrings.EllipseShape, GraphicsStrings.EllipseShape_LibraryDescription, m => m
                .BindDrawable<Graphics.Shapes.EllipseShape>()
                .BindGeometry<EllipseGeometry>()
            );

        library
            .AddMultiple(GraphicsStrings.RectShape, GraphicsStrings.RectShape_LibraryDescription, m => m
                .BindDrawable<Graphics.Shapes.RectShape>()
                .BindGeometry<RectGeometry>()
            );

        library
            .AddMultiple(GraphicsStrings.RoundedRectShape, GraphicsStrings.RoundedRectShape_LibraryDescription, m => m
                .BindDrawable<Graphics.Shapes.RoundedRectShape>()
                .BindGeometry<RoundedRectGeometry>()
            );

        library
            .AddMultiple(GraphicsStrings.GeometryShape, GraphicsStrings.GeometryShape_LibraryDescription, m => m
                .BindDrawable<Graphics.Shapes.GeometryShape>()
            );

        library
            .AddMultiple(GraphicsStrings.TextBlock, GraphicsStrings.TextBlock_LibraryDescription, m => m
                .BindDrawable<Graphics.Shapes.TextBlock>()
            );

        library
            .AddMultiple(GraphicsStrings.SourceVideo, GraphicsStrings.SourceVideo_LibraryDescription, m => m
                .BindDrawable<SourceVideo>()
            );

        library
            .AddMultiple(GraphicsStrings.SourceImage, GraphicsStrings.SourceImage_LibraryDescription, m => m
                .BindDrawable<SourceImage>()
            );

        library
            .AddMultiple(GraphicsStrings.SourceBackdrop, GraphicsStrings.SourceBackdrop_LibraryDescription, m => m
                .BindDrawable<SourceBackdrop>()
            );

        library
            .AddMultiple(AudioStrings.SourceSound, AudioStrings.SourceSound_LibraryDescription, m => m
                .BindSound<SourceSound>()
            );

        library.RegisterGroup(GraphicsStrings.LibraryGroup3D, null, KnownLibraryGroupIds.ThreeD, g => g
            .AddMultiple(GraphicsStrings.Scene3D, GraphicsStrings.Scene3D_LibraryDescription, m => m
                .BindDrawable<Scene3D>()
            )
            .AddMultiple(GraphicsStrings.Cube3D, GraphicsStrings.Cube3D_LibraryDescription, m => m
                .BindEngineObject<Cube3D>()
            )
            .AddMultiple(GraphicsStrings.Sphere3D, GraphicsStrings.Sphere3D_LibraryDescription, m => m
                .BindEngineObject<Sphere3D>()
            )
            .AddMultiple(GraphicsStrings.Plane3D, GraphicsStrings.Plane3D_LibraryDescription, m => m
                .BindEngineObject<Plane3D>()
            )
            .AddMultiple(GraphicsStrings.Cylinder3D, GraphicsStrings.Cylinder3D_LibraryDescription, m => m
                .BindEngineObject<Cylinder3D>()
            )
            .AddMultiple(GraphicsStrings.Cone3D, GraphicsStrings.Cone3D_LibraryDescription, m => m
                .BindEngineObject<Cone3D>()
            )
            .AddMultiple(GraphicsStrings.Torus3D, GraphicsStrings.Torus3D_LibraryDescription, m => m
                .BindEngineObject<Torus3D>()
            )
            .AddMultiple(GraphicsStrings.Capsule3D, GraphicsStrings.Capsule3D_LibraryDescription, m => m
                .BindEngineObject<Capsule3D>()
            )
            .AddMultiple(GraphicsStrings.Model3D, GraphicsStrings.Model3D_LibraryDescription, m => m
                .BindEngineObject<Model3D>()
            )
            .AddMultiple(GraphicsStrings.DrawableObject3D, GraphicsStrings.DrawableObject3D_LibraryDescription, m => m
                .BindEngineObject<DrawableObject3D>()
            )
            .AddMultiple(GraphicsStrings.Extrusion3D, GraphicsStrings.Extrusion3D_LibraryDescription, m => m
                .BindEngineObject<Extrusion3D>()
            )
            // Lights
            .AddMultiple(GraphicsStrings.DirectionalLight3D,
                GraphicsStrings.DirectionalLight3D_LibraryDescription, m => m
                .BindEngineObject<DirectionalLight3D>()
            )
            .AddMultiple(GraphicsStrings.PointLight3D, GraphicsStrings.PointLight3D_LibraryDescription, m => m
                .BindEngineObject<PointLight3D>()
            )
            .AddMultiple(GraphicsStrings.SpotLight3D, GraphicsStrings.SpotLight3D_LibraryDescription, m => m
                .BindEngineObject<SpotLight3D>()
            )
        );

        library
            .AddMultiple(GraphicsStrings.ParticleEmitter, GraphicsStrings.ParticleEmitter_LibraryDescription, m => m
                .BindDrawable<ParticleEmitter>()
            );

        library
            .AddMultiple(GraphicsStrings.NodeGraphDrawable, GraphicsStrings.NodeGraphDrawable_LibraryDescription, m => m
                .BindDrawable<NodeGraphDrawable>()
            );

        library
            .AddMultiple(GraphicsStrings.CSharpScriptDrawable, GraphicsStrings.CSharpScriptDrawable_LibraryDescription, m => m
                .BindDrawable<CSharpScriptDrawable>()
            );

        library
            .AddMultiple(GraphicsStrings.HtmlClip, GraphicsStrings.HtmlClip_LibraryDescription, m => m
                .BindDrawable<HtmlClip>()
            );

        library
            .AddMultiple(Strings.Portal, Strings.Portal_LibraryDescription, m => m
                .BindEngineObject<PortalObject>()
            );

        library
            .AddMultiple(GraphicsStrings.SceneDrawable, GraphicsStrings.SceneDrawable_LibraryDescription, m => m
                .BindDrawable<SceneDrawable>()
            );

        library
            .AddMultiple(AudioStrings.SceneSound, AudioStrings.SceneSound_LibraryDescription, m => m
                .BindSound<SceneSound>()
            );

        library
            .AddMultiple(GraphicsStrings.DrawableDecorator, GraphicsStrings.DrawableDecorator_LibraryDescription, m => m
                .BindDrawable<DrawableDecorator>()
            );

        library
            .AddMultiple(GraphicsStrings.Group, GraphicsStrings.DrawableGroup_LibraryDescription, m => m
                .BindDrawable<DrawableGroup>()
            );

        library
            .AddMultiple(AudioStrings.SoundGroup, AudioStrings.SoundGroup_LibraryDescription, m => m
                .BindSound<SoundGroup>()
            );

        library
            .AddMultiple(GraphicsStrings.DrawableTimeController,
                GraphicsStrings.DrawableTimeController_LibraryDescription, m => m
                .BindDrawable<DrawableTimeController>()
            );

        library.RegisterGroup(GraphicsStrings.AudioVisualizer, null, KnownLibraryGroupIds.AudioVisualizer, g => g
            .AddMultiple(GraphicsStrings.AudioWaveform, GraphicsStrings.AudioWaveformDrawable_LibraryDescription, m => m
                .BindDrawable<AudioWaveformDrawable>()
            )
            .AddMultiple(GraphicsStrings.AudioSpectrum, GraphicsStrings.AudioSpectrumDrawable_LibraryDescription, m => m
                .BindDrawable<AudioSpectrumDrawable>()
            )
            .AddMultiple(GraphicsStrings.AudioSpectrogram,
                GraphicsStrings.AudioSpectrogramDrawable_LibraryDescription, m => m
                .BindDrawable<AudioSpectrogramDrawable>()
            )
        );

        library
            .RegisterGroup(GraphicsStrings.Transform, null, KnownLibraryGroupIds.Transform, g => g
                .AddTransform<TranslateTransform>(GraphicsStrings.TranslateTransform,
                    GraphicsStrings.TranslateTransform_LibraryDescription)
                .AddTransform<SkewTransform>(GraphicsStrings.SkewTransform,
                    GraphicsStrings.SkewTransform_LibraryDescription)
                .AddTransform<ScaleTransform>(GraphicsStrings.Scale, GraphicsStrings.ScaleTransform_LibraryDescription)
                .AddTransform<RotationTransform>(GraphicsStrings.Rotation,
                    GraphicsStrings.RotationTransform_LibraryDescription)
                .AddTransform<Rotation3DTransform>(GraphicsStrings.Rotation3DTransform,
                    GraphicsStrings.Rotation3DTransform_LibraryDescription)
            );

        library
            .RegisterGroup(GraphicsStrings.FilterEffect, null, KnownLibraryGroupIds.FilterEffect, g => g
                .AddGroup(GraphicsStrings.FilterEffectCategory_BlurAndSharpen, null,
                    KnownLibraryGroupIds.FilterEffectBlurAndSharpen, group => group
                    .AddFilterEffect<Blur>(GraphicsStrings.Blur, GraphicsStrings.Blur_LibraryDescription)
                    .AddFilterEffect<Sharpen>(GraphicsStrings.Sharpen, GraphicsStrings.Sharpen_LibraryDescription)
                    .AddFilterEffect<RadialBlur>(GraphicsStrings.RadialBlur,
