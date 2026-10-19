using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Audio;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Html;

// Following the elements of the scene, and the placements of the compositions they belong to.
internal sealed partial class HtmlCompositionSync
{
    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            FollowChildren(e);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // What an element holds can be anything a file says; it must never break an edit of the scene.
            s_logger.LogError(ex, "Following the elements of scene {Scene} failed.", _scene.Id.Value);
        }
    }

    private void FollowChildren(NotifyCollectionChangedEventArgs e)
    {
        var left = new HashSet<string>(PathComparer);
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            foreach (Element element in _watched.Keys.ToArray())
            {
                if (_tiedPaths.TryGetValue(element, out string? path))
                {
                    left.Add(path);
                }

                Untrack(element);
            }

            foreach (Element element in _scene.Children.ToArray())
            {
                Track(element);
            }

            RetireUnused(left);
            return;
        }

        if (e.OldItems is not null)
        {
            foreach (Element element in e.OldItems.OfType<Element>())
            {
                if (_tiedPaths.TryGetValue(element, out string? path))
                {
                    left.Add(path);
                }

                Untrack(element);
            }
        }

        if (e.NewItems is not null)
        {
            foreach (Element element in e.NewItems.OfType<Element>())
            {
                Track(element);
            }
        }

        RetireUnused(left);
    }

    // A composition that has no element left in the scene (they were deleted, or adding it was undone) is not followed any longer: its file
    // is not watched, and a change of it does not add the composition to the scene again.
    private void RetireUnused(HashSet<string> paths)
    {
        foreach (string path in paths)
        {
            if (_tieCounts.GetValueOrDefault(path) > 0)
            {
                continue;
            }

            Placement? retired;
            lock (_gate)
            {
                _placements.Remove(path, out retired);
                _reloadPaths.Remove(path);
                // What the scene remembers of the composition goes with its last element, so that adding it again gives all of its
                // clips. It is set aside for the elements that undo or redo may bring back.
                JsonNode? reading = _scene.SourceParts.ReadingOf(path);
                if (_scene.SourceParts.Remove(path) is { } parts && retired is not null)
                {
                    _retired.Add(new RetiredComposition(retired, parts, reading));
                }
            }

            retired?.Watcher?.Dispose();
        }
    }

    private void Track(Element element)
    {
        if (_watched.ContainsKey(element))
        {
            return;
        }

        var subscriptions = new List<IDisposable>();
        _watched[element] = subscriptions;

        // What an element holds can change after it is in the scene, and it may come to hold the clip that ties it to a file.
        void OnObjects(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (!_disposed)
            {
                Untrack(element);
                Track(element);
            }
        }

        element.Objects.CollectionChanged += OnObjects;
        subscriptions.Add(new Unsubscribe(() => element.Objects.CollectionChanged -= OnObjects));

        if (HtmlCompositionElements.FindTie(element) is not { } tie || HtmlCompositionElements.GetPath(tie) is not { } path)
        {
            return;
        }

        Placement placement = EnsurePlacement(path, element);
        _tiedPaths[element] = path;
        _tieCounts[path] = _tieCounts.GetValueOrDefault(path) + 1;
        // Until the file is read, the elements of the scene are all that says which of its parts the scene has had.
        if (placement.LastText is null)
        {
            _scene.SourceParts.Add(path, PartOf(tie.ClipId.Value!, HtmlCompositionElements.GetContent(element, tie) == HtmlElementContent.Sound));
        }

        NoteChangedElements(path, element, isGone: false);

        void Start(object? sender, EventArgs e) => Mark(element, DirtyKinds.Start);
        void Length(object? sender, EventArgs e) => Mark(element, DirtyKinds.Length);
        void Layer(object? sender, EventArgs e) => Mark(element, DirtyKinds.Layer);
        void Media(object? sender, EventArgs e) => Mark(element, DirtyKinds.Media);
        Subscribe(subscriptions, element.Start, Start);
        Subscribe(subscriptions, element.Length, Length);
        Subscribe(subscriptions, element.ZIndex, Layer);
        foreach (EngineObject obj in element.Objects)
        {
            switch (obj)
            {
                case SourceVideo video:
                    Subscribe(subscriptions, video.OffsetPosition, Media);
                    Subscribe(subscriptions, video.Speed, Media);
                    break;
                case Sound sound:
                    Subscribe(subscriptions, sound.OffsetPosition, Media);
                    Subscribe(subscriptions, sound.Speed, Media);
                    Subscribe(subscriptions, sound.Gain, Media);
                    break;
                case HtmlClip clip when clip.IsEnabled.Value:
                    TrackVariables(element, clip, placement, subscriptions);
                    break;
            }
        }
    }

    private static void Subscribe<T>(List<IDisposable> subscriptions, IProperty<T> property, EventHandler handler)
    {
        void OnChanged(object? sender, PropertyValueChangedEventArgs<T> e) => handler(sender, EventArgs.Empty);
        property.ValueChanged += OnChanged;
        subscriptions.Add(new Unsubscribe(() => property.ValueChanged -= OnChanged));
    }

    private void TrackVariables(Element element, HtmlClip clip, Placement placement, List<IDisposable> subscriptions)
    {
        void Watch(HtmlVariable variable)
        {
            void Changed(object? sender, EventArgs e) => MarkVariable(placement, variable, element);
            switch (variable)
            {
                case HtmlTextVariable text:
                    Subscribe(subscriptions, text.Value, Changed);
                    break;
                case HtmlNumberVariable number:
                    Subscribe(subscriptions, number.Value, Changed);
                    break;
                case HtmlColorVariable color:
                    Subscribe(subscriptions, color.Value, Changed);
                    break;
                case HtmlBooleanVariable boolean:
                    Subscribe(subscriptions, boolean.Value, Changed);
                    break;
            }
        }

        foreach (HtmlVariable variable in clip.Variables)
        {
            Watch(variable);
        }

        void OnVariables(object? sender, NotifyCollectionChangedEventArgs e)
        {
            HtmlVariable[] added = [.. e.NewItems?.OfType<HtmlVariable>() ?? []];
            foreach (HtmlVariable variable in added)
            {
                Watch(variable);
            }

            if (HistoryReplay.IsReplaying)
            {
                MarkSwapped(placement, element, [.. e.OldItems?.OfType<HtmlVariable>() ?? []], added);
            }
        }

        clip.Variables.CollectionChanged += OnVariables;
        subscriptions.Add(new Unsubscribe(() => clip.Variables.CollectionChanged -= OnVariables));
    }

    private void Untrack(Element element)
    {
        if (_tiedPaths.Remove(element, out string? path))
        {
            NoteChangedElements(path, element, isGone: true);
            int count = _tieCounts.GetValueOrDefault(path) - 1;
            if (count > 0)
            {
                _tieCounts[path] = count;
            }
            else
            {
                _tieCounts.Remove(path);
            }
        }

        if (_watched.Remove(element, out List<IDisposable>? subscriptions))
        {
            foreach (IDisposable subscription in subscriptions)
            {
                subscription.Dispose();
            }
        }
    }

    private sealed class Unsubscribe(Action action) : IDisposable
    {
        private Action? _action = action;
