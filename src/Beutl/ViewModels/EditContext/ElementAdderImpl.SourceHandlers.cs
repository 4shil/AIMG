using System.Collections.Immutable;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor.Html;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.RuntimeComponents;
using Beutl.Services;
using Beutl.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

internal sealed partial class ElementAdderImpl
{
    private DecoderRegistry Decoders => _context.GetRequiredService<DecoderRegistry>();

    private static Element CreateElementFor<TValue>(
        ElementDescription description,
        string fileName,
        out TValue value)
        where TValue : EngineObject, new()
    {
        value = new TValue();
        return ElementDescriptionMaterializer.CreateElementFor(
            description,
            value,
            string.IsNullOrWhiteSpace(description.Name)
                ? Path.GetFileName(fileName)
                : description.Name);
    }

    private static T? TrySetDuration<T>(Element element, Func<T> initialize, Func<T, MediaTime?> getDuration)
    {
        T? state = default;
        try
        {
            state = initialize();
            // A missing or temporarily unreadable source reports no duration. Keep the
            // requested length so the clip stays visible and can be resized once it is readable.
            if (getDuration(state) is { } duration)
            {
                element.Length.Value = duration;
            }

            return state;
        }
        catch
        {
            if (state is IDisposable disposable)
                RenderThread.Dispatcher.Dispatch(disposable.Dispose, DispatchPriority.Low);
            return default;
        }
    }

    private static IDisposable? DisposeResourceOnRenderThread(IDisposable? resource)
    {
        return resource is null
            ? null
            : Disposable.Create(() =>
                RenderThread.Dispatcher.Dispatch(resource.Dispose, DispatchPriority.Low));
    }

    // Sets the element's length from the resource and keeps the resource until the batch is released.
    private static void TrackDurationResource<TResource>(
        Element element,
        Func<TResource> initialize,
        Func<TResource, MediaTime?> getDuration,
        List<ElementMaterializationResource> resources)
        where TResource : class, IDisposable
    {
        TResource? resource = TrySetDuration(element, initialize, getDuration);
        if (DisposeResourceOnRenderThread(resource) is { } disposal)
        {
            resources.Add(ElementMaterializationResource.Temporary(disposal));
        }
    }

    private MediaProbe ProbeMediaFile(string filePath)
    {
        try
        {
            // Both streams, so a video without audio still opens and reports no audio.
            using var reader = MediaReader.Open(filePath, new MediaOptions(MediaMode.AudioVideo), Decoders);
            return new MediaProbe(MediaProbeState.Opened, reader.HasVideo, reader.HasAudio);
        }
        catch (UnsupportedMediaException ex)
        {
            // A decoder reports "unsupported" when it cannot open a file that exists,
            // but that also covers transient failures such as an exclusive lock. Verify
            // the file is readable before treating the failure as permanent.
            if (!CanReadFile(filePath))
            {
                _logger.LogWarning(
                    ex,
                    "The file '{File}' is temporarily unreadable; importing it as offline media.",
                    filePath);
                return new MediaProbe(MediaProbeState.Unavailable, false, false);
            }

            _logger.LogWarning(ex, "The file '{File}' exists but could not be decoded.", filePath);
            return new MediaProbe(MediaProbeState.Unsupported, false, false);
        }
        catch (Exception ex)
        {
            // Missing or temporarily unreachable media is imported as an offline
            // placeholder; the requested length is kept until it becomes readable.
            _logger.LogWarning(ex, "Failed to open '{File}'; importing it as offline media.", filePath);
            return new MediaProbe(MediaProbeState.Unavailable, false, false);
        }
    }

    // The software that opens media and is being installed now.
    private RuntimeComponentInstaller[] FindMediaComponentsBeingInstalled()
        => _context.GetService<RuntimeComponentManager>() is { } components
            ? [.. components.Installers.Where(installer => installer
                is { Component.Refresh: RuntimeComponentRefresh.Media, Status.State: RuntimeComponentState.Installing })]
            : [];

    // Whether one of them is there in the end, so that a file that nothing could open is worth another try.
    private async Task<bool> WaitForMediaComponentsAsync(RuntimeComponentInstaller[] installers, CancellationToken cancellationToken)
    {
        bool isInstalled = false;
        foreach (RuntimeComponentInstaller installer in installers)
        {
            if (installer.Status.IsBusy)
                _context.GetRequiredService<INotificationService>().ShowInformation(installer.Component.DisplayName, ComponentStrings.ImportWaits);
            isInstalled |= (await installer.EnsureInstalledAsync(cancellationToken)).IsInstalled;
        }

        return isInstalled;
    }

    private static bool CanReadFile(string filePath)
    {
        try
        {
            using var stream = new FileStream(
                filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private sealed class EngineObjectSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.EngineObject);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (context.Description.Length is null)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure(
                        "An engine-object element source requires a requested length.")));
            }

            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                StatelessPreflight.Instance,
                [context.Description.Layer]));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = (ElementSource.EngineObject)context.Description.Source;
            EngineObject engineObject;
            try
            {
                engineObject = source.Factory()
                    ?? throw new InvalidOperationException("The engine-object factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new ElementMaterializationFailure("The engine-object factory failed.", ex)));
            }

            Element element = ElementDescriptionMaterializer.CreateElementFor(
                context.Description,
                engineObject,
                context.Description.ResolveName(engineObject.GetType()));
            return ValueTask.FromResult(ElementSourceMaterializationResult.Materialized(
                new ElementMaterialization(element)));
        }
    }

    private sealed class ElementTemplateSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.ElementTemplate);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                StatelessPreflight.Instance,
                [context.Description.Layer]));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = (ElementSource.ElementTemplate)context.Description.Source;
            Element element;
            try
            {
                element = source.Factory()
                    ?? throw new InvalidOperationException("The element-template factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new ElementMaterializationFailure("The element-template factory failed.", ex)));
            }

            ElementDescriptionMaterializer.ApplyTemplatePlacement(element, context.Description);
            return ValueTask.FromResult(ElementSourceMaterializationResult.Materialized(
                new ElementMaterialization(element)));
        }
    }

    // Places a set the way pasting several elements does: together, at the free place nearest the request.
    private sealed class ElementSetTemplateSourceHandler : IElementSourceHandler
    {
        public Type SourceType => typeof(ElementSource.ElementSetTemplate);

        public ValueTask<ElementSourcePreflightResult> PreflightAsync(
            ElementSourcePreflightContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementDescription description = context.Description;
            if (description.Length is not null
                || description.Position is not null
                || !string.IsNullOrWhiteSpace(description.Name))
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure(
                        "An element-set template keeps the names, lengths and positions of its elements.")));
            }

            // Refused as a paste onto a locked layer is, rather than moved off it by the search.
            if (FindLockedTargetLayer(context.Scene, description, [description.Layer]) is { } lockedLayer)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new LockedElementLayerFailure(lockedLayer)));
            }

            ElementSet set;
            try
            {
                set = ((ElementSource.ElementSetTemplate)description.Source).Factory()
                    ?? throw new InvalidOperationException("The element-set template factory returned null.");
            }
            catch (Exception ex)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("The element-set template factory failed.", ex)));
            }

            if (set.Elements.Count == 0)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("The element-set template holds no elements.")));
            }

            // A request that stacks above the scene has nothing to avoid, and its layers are final only once it goes in.
            GroupPlacement? found = description.StacksAboveScene
                ? ElementPlacementHelper.PlaceAt([.. set.Elements], description.Start, description.Layer)
                : ElementPlacementHelper.FindFreePlacement(
                    context.Scene, [.. set.Elements], description.Start, description.Layer);
            if (found is not { } placement)
            {
                return ValueTask.FromResult(ElementSourcePreflightResult.Rejected(
                    new ElementSourcePreflightFailure("No free place was found for the element-set template.")));
            }

            return ValueTask.FromResult(ElementSourcePreflightResult.Ready(
                new ElementSetPreflight(set, placement.StartDelta, placement.LayerDelta),
                placement.RowOffsets.Select(offset => placement.ZIndex + offset)));
        }

        public ValueTask<ElementSourceMaterializationResult> MaterializeAsync(
            ElementSourceMaterializationContext context,
            IElementSourcePreflight preflight,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (preflight is not ElementSetPreflight setPreflight)
            {
                return ValueTask.FromResult(ElementSourceMaterializationResult.Rejected(
                    new InvalidElementMaterializationFailure(
                        "The element-set template handler received preflight state from another handler.")));
            }

