using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Rendering.Cache;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Threading;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Services.LibraryThumbnails;

/// <summary>
/// How a thumbnail's frames are laid out in the sheet they are drawn into and kept as, and how fast they play.
/// </summary>
/// <param name="FrameCount">How many frames the thumbnail plays before it starts over.</param>
/// <param name="StillIndex">The frame shown while the thumbnail is not playing.</param>
internal sealed record LibraryThumbnailLayout(int FrameCount, int StillIndex)
{
    // A tile shows a frame at half this size on a display of twice the density, and at its full size on others.
    public static readonly PixelSize FrameSize = new(320, 180);

    public static readonly Rational FrameRate = new(24, 1);

    // Eight columns keep a sheet within 2560 pixels a side, which any GPU draws as one texture.
    public const int Columns = 8;

    public int Rows => (FrameCount + Columns - 1) / Columns;

    public PixelSize SheetSize => new(FrameSize.Width * Columns, FrameSize.Height * Rows);

    public TimeSpan FrameDuration => TimeSpan.FromSeconds(FrameRate.Denominator / (double)FrameRate.Numerator);

    public PixelRect GetFrameRect(int index)
    {
        return new PixelRect(
            index % Columns * FrameSize.Width,
            index / Columns * FrameSize.Height,
            FrameSize.Width,
            FrameSize.Height);
    }
}

/// <summary>A drawn thumbnail: its frames in one sheet, and how they are laid out and play.</summary>
/// <param name="Bitmap">
/// Every frame, laid out as <see cref="Layout"/> says, or only the frame shown at rest when that alone was drawn.
/// </param>
internal sealed record LibraryThumbnailSheet(Bitmap Bitmap, LibraryThumbnailLayout Layout) : IDisposable
{
    public void Dispose() => Bitmap.Dispose();
}

/// <summary>
/// Draws the moving thumbnails of filter effects and transitions: an effect, with its
/// <see cref="LibraryThumbnailRecipes">recipe</see>, over the project's content or the sample picture the recipe picks,
/// and a transition between the project's content or the sample clips.
/// </summary>
/// <remarks>
/// Content keeps the size it has in the project: an effect applies to it at that size, in the units a project
/// gives its values in, and only the result is scaled down to the thumbnail.
/// </remarks>
internal static class LibraryThumbnailRenderer
{
    // An effect's thumbnail lasts this long. A transition's goes out and comes back in, each side showing for a hold
    // in between, so it loops without a jump.
    internal static readonly MediaTime EffectLength = MediaTime.FromSeconds(2);
    internal static readonly MediaTime TransitionHold = MediaTime.FromSeconds(0.25);
    internal static readonly MediaTime TransitionLength = MediaTime.FromSeconds(1);

    // The lengths above in frames at the thumbnail's frame rate, each a whole number of them.
    private static readonly int s_effectLengthFrames =
        (int)EffectLength.ToFrame(LibraryThumbnailLayout.FrameRate, MidpointRounding.ToEven);
    private static readonly int s_transitionHoldFrames =
        (int)TransitionHold.ToFrame(LibraryThumbnailLayout.FrameRate, MidpointRounding.ToEven);
    private static readonly int s_transitionLengthFrames =
        (int)TransitionLength.ToFrame(LibraryThumbnailLayout.FrameRate, MidpointRounding.ToEven);

    private static readonly ILogger s_logger = Log.CreateLogger(typeof(LibraryThumbnailRenderer));

    public static bool CanRender(Type type)
        => CanRender(type, hasInstanceFactory: false);

    public static bool CanRender(Type type, bool hasInstanceFactory)
    {
        return type is { IsAbstract: false, ContainsGenericParameters: false }
               && (type.IsAssignableTo(typeof(FilterEffect)) || type.IsAssignableTo(typeof(ClipTransition)))
               && (hasInstanceFactory || type.GetConstructor(Type.EmptyTypes) != null);
    }

    // Whether the types a picker lists under baseType have thumbnails.
    public static bool HasThumbnails(Type baseType)
    {
        return baseType.IsAssignableTo(typeof(FilterEffect)) || baseType.IsAssignableTo(typeof(ClipTransition));
    }

    // A transition rests a third of the way through going out, where a dip or a fade still shows the side it hides by
    // half way.
    public static LibraryThumbnailLayout? GetLayout(Type type)
        => GetLayout(type, hasInstanceFactory: false);

    public static LibraryThumbnailLayout? GetLayout(Type type, bool hasInstanceFactory)
    {
        if (!CanRender(type, hasInstanceFactory))
            return null;

        if (type.IsAssignableTo(typeof(ClipTransition)))
        {
            int hold = s_transitionHoldFrames;
            int length = s_transitionLengthFrames;
            return new LibraryThumbnailLayout(2 * (hold + length), hold + (int)Math.Round(length * 0.35));
        }

        int count = s_effectLengthFrames;
        return new LibraryThumbnailLayout(count, count / 2);
    }

    /// <summary>
    /// The smallest frame of 16:9, in whole steps of 16 by 9 units, that holds <paramref name="area"/>: content shows
    /// in it at its own size, centred.
    /// </summary>
    internal static PixelSize FrameAround(Size area)
    {
        double step = Math.Max(area.Width / 16, area.Height / 9);
        int units = Math.Max(1, (int)Math.Ceiling(step - 1e-4));
        return new PixelSize(16 * units, 9 * units);
    }

    /// <summary>
    /// Draws every frame of <paramref name="type"/>'s thumbnail into one sheet, on <paramref name="subject"/> or on the
    /// samples where it has nothing to show, or returns <see langword="null"/> when the type cannot be drawn. With
    /// <paramref name="stillOnly"/>, only the frame shown at rest is drawn; <paramref name="configureEffect"/> sets up
    /// the filter effect after its recipe, as a LUT picker's tile gives the effect its own file.
    /// </summary>
    /// <remarks>
    /// Each frame is drawn on its own at low priority on the render thread, so the preview's frames go first.
    /// </remarks>
    public static async Task<LibraryThumbnailSheet?> RenderAsync(
        SceneRenderServices services,
        Type type,
        LibraryThumbnailSubject? subject = null,
        bool stillOnly = false,
        Action<FilterEffect>? configureEffect = null,
        CancellationToken cancellationToken = default,
        Func<object>? createInstance = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        if (GetLayout(type, hasInstanceFactory: createInstance != null) is not { } layout)
            return null;

        Session? session = await RenderThread.Dispatcher.InvokeAsync(
            () => Session.TryCreate(services, type, layout, subject, stillOnly, configureEffect, createInstance),
            DispatchPriority.Low,
            cancellationToken);
        if (session == null)
            return null;

        try
        {
            if (stillOnly)
            {
                bool drawn = await RenderThread.Dispatcher.InvokeAsync(
                    () => session.TryRenderFrame(layout.StillIndex, new PixelRect(LibraryThumbnailLayout.FrameSize)),
                    DispatchPriority.Low,
                    cancellationToken);
                return drawn && session.TakeSheet() is { } still ? new LibraryThumbnailSheet(still, layout) : null;
            }

            for (int i = 0; i < layout.FrameCount; i++)
            {
                int index = i;
                bool drawn = await RenderThread.Dispatcher.InvokeAsync(
                    () => session.TryRenderFrame(index, layout.GetFrameRect(index)), DispatchPriority.Low, cancellationToken);
                if (!drawn)
                    return null;
            }

            return session.TakeSheet() is { } sheet ? new LibraryThumbnailSheet(sheet, layout) : null;
        }
        finally
        {
            RenderThread.Dispatcher.Dispatch(session.Dispose, DispatchPriority.Low);
        }
    }

    private static Scene CreateEffectScene(
        Type type,
        LibraryThumbnailSubject? subject,
        Action<FilterEffect>? configure,
        Func<object>? createInstance)
    {
        object created = createInstance?.Invoke()
                         ?? Activator.CreateInstance(type)
                         ?? throw new InvalidOperationException($"Could not create an instance of {type}.");
        var effect = (FilterEffect)created;
        LibraryThumbnailRecipes.Recipe? recipe = LibraryThumbnailRecipes.Find(type);
        // The effect goes on a group around the picture, so a recipe can move the picture as a whole.
        DrawableGroup target;
        PixelSize frame;
        Size content;
        if (subject?.EffectPicture is { } picture)
        {
            frame = FrameAround(subject.EffectArea);
            content = picture.Size;
            target = new DrawableGroup();
            target.Children.Add(CreateImage(picture));
        }
        else
        {
            frame = LibraryThumbnailSamples.FrameSize;
            content = frame.ToSize(1);
            target = LibraryThumbnailSamples.CreateEffectSubject(recipe?.Sample ?? LibraryThumbnailSample.Landscape);
        }

        target.FilterEffect.Value = effect;
        if (createInstance == null)
            recipe?.Apply(effect, new LibraryThumbnailContext(target, EffectLength, content));
        configure?.Invoke(effect);

        return CreateScene(
            frame,
            EffectLength,
            CreateElement(LibraryThumbnailSamples.CreateBackdrop(frame), MediaTime.Zero, EffectLength, 0),
            CreateElement(target, MediaTime.Zero, EffectLength, 1));
    }

    // Out, in and out again. Two sides go back and forth: the first goes out to the other by the transition, which
    // shows and goes out the same way back to the first. The way out is the first side's exit transition and the way
    // back the returning side's enter transition, so no element transitions at both ends, which would halve both
    // transitions. Returns the time of the scene each frame of the thumbnail shows, or null for frame by frame.
    private static (Scene Scene, Func<int, MediaTime>? TimeOf) CreateTransitionScene(
        Type type, LibraryThumbnailSubject? subject, Func<object>? createInstance)
    {
        MediaTime loop = TransitionHold + TransitionLength + TransitionHold + TransitionLength;
        if (subject is { HasTransitionSides: true } && (subject.TransitionFrom == null || subject.TransitionTo == null))
            return CreateOneSideScene(type, subject, loop, createInstance);

        Func<Drawable> createFirst, createOther;
        PixelSize frame;
        if (subject is { TransitionFrom: { } from, TransitionTo: { } to })
        {
            frame = FrameAround(from.Size);
            createFirst = () => CreateImage(from);
            createOther = () => CreateImage(to);
