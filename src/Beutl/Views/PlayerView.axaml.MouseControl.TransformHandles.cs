using Avalonia.Controls;
using Avalonia.Input;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Logging;
using Beutl.ProjectSystem;
using Beutl.Utilities;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using AvaPoint = Avalonia.Point;
using BtlMatrix = Beutl.Graphics.Matrix;
using BtlPoint = Beutl.Graphics.Point;
using BtlRect = Beutl.Graphics.Rect;

namespace Beutl.Views;

public partial class PlayerView
{
    private sealed class MouseControlTransformHandles : IEditingInteraction
    {
        // Drag lifecycle: Press → (first OnMoved → Ensure) → Move* → Release.
        // _ensured == null means Press fired but no mouse movement yet — Ensure (which mutates the
        // document) is deferred to the first OnMoved so a bare click leaves the Transform alone.
        // PressTransform anchors detection of undo/redo replacing the Transform before that first move.
        private sealed record PressState(
            Drawable Drawable,
            Element? Element,
            PlayerViewportTransform Viewport,
            BtlRect LocalBounds,
            BtlMatrix StartUserMatrix,
            BtlMatrix InvStartUserMatrix,
            BtlPoint PivotLocal,
            AvaPoint PivotImage,
            AvaPoint StartImagePos,
            Transform? PressTransform,
            // Whether StartUserMatrix is the matrix the drawable was drawn with. A body drag only moves the drawable,
            // so it records no pivot.
            bool HasDrawingMatrix);

        private sealed class EnsuredState
        {
            public required TranslateTransform Translate { get; init; }
            public required ScaleTransform Scale { get; init; }
            public required RotationTransform Rotation { get; init; }
            // What a drag of the axis writes; null when its links end nowhere, then the axis stays.
            public IProperty<float>? EditedTransX { get; init; }
            public IProperty<float>? EditedTransY { get; init; }
            public IProperty<float>? EditedScaleX { get; init; }
            public IProperty<float>? EditedScaleY { get; init; }
            public IProperty<float>? EditedRotation { get; init; }
            // Identifier used to detect undo/redo replacement via reference equality with drawable.Transform.Value.
            public required TransformGroup Group { get; init; }
            // null = non-invertible (HandleTranslate will abort).
            public BtlMatrix? InvPostMatrixOfT { get; init; }
            // Takes the group's output into the frame: the pivot's offset back, the alignment and anything above
            // the drawable. null when the press-time matrix cannot be split there (a singular group). A body drag
            // records no pivot, so only the linear part holds for it, which is all a move goes through.
            public BtlMatrix? AfterGroup { get; init; }
            public required BtlMatrix RotationMatrix { get; init; }
            public required float StartTransX { get; init; }
            public required float StartTransY { get; init; }
            public required float StartScaleX { get; init; }
            public required float StartScaleY { get; init; }
            public required float StartRotation { get; init; }
            public KeyFrameState<float>? KfTransX { get; init; }
            public KeyFrameState<float>? KfTransY { get; init; }
            public KeyFrameState<float>? KfScaleX { get; init; }
            public KeyFrameState<float>? KfScaleY { get; init; }
            public KeyFrameState<float>? KfRotation { get; init; }
            public required (float prev, float next) KfStartTransX { get; init; }
            public required (float prev, float next) KfStartTransY { get; init; }
            public required (float prev, float next) KfStartScaleX { get; init; }
            public required (float prev, float next) KfStartScaleY { get; init; }
            public required (float prev, float next) KfStartRotation { get; init; }
        }

        private readonly ILogger _logger = Log.CreateLogger<MouseControlTransformHandles>();

        private PressState? _press;
        private EnsuredState? _ensured;

        // Avalonia does not auto-release pointer capture on button-up; without ResetSession releasing it
        // explicitly, framePanel would keep stealing pointer events from sibling controls after the drag.
        private IPointer? _capturedPointer;

        private bool _changed;
        private bool _shift;
        private float? _lastRotationSnap;

        public Drawable? Drawable => _press?.Drawable;

        public bool TimedOut { get; private set; }

        public required PlayerView View { get; init; }

        public required PlayerViewModel ViewModel { get; init; }

        public required IEditorClock Clock { get; init; }

        public required IEditorSelection EditorSelection { get; init; }

        public required TransformHandlesOverlay.HandleKind Kind { get; init; }

        public EditViewModel EditViewModel => ViewModel.EditViewModel;

        private Control Image => View.image;

        private KeyFrameState<float>? FindKf(IProperty<float> property)
            => FindKeyFramePair(property, Clock, EditViewModel.Scene);

        private static bool ApplyDelta(KeyFrameState<float>? kf, (float prev, float next) start, float delta)
            => KeyFrameDeltaHelper.ApplyDelta(kf?.Previous, kf?.Next, start.prev, start.next, delta);

        private static (float prev, float next) CaptureStartValues(KeyFrameState<float>? kf, float fallback)
            => KeyFrameDeltaHelper.CaptureStartValues(kf?.Previous, kf?.Next, fallback);

        // Writes to surrounding keyframes when present, otherwise to Value. The two write paths
        // are intentionally mutually exclusive so a single drag does not double-write the same axis.
        private void WriteScalar(
            IProperty<float>? property,
            KeyFrameState<float>? kf,
            (float prev, float next) kfStart,
            float delta,
            float newValue)
        {
            if (property is null) return;
            if (View.RefusesEdit(property.GetOwnerObject() as IHierarchical)) return;
            if (!ApplyDelta(kf, kfStart, delta))
                property.Value = newValue;
        }

        // Axes that follow the same property change it once, by the larger change: the other axis would take it back.
        private void WriteAxes(
            (IProperty<float>? Property, KeyFrameState<float>? Kf, (float prev, float next) KfStart) x, float deltaX, float newX,
            (IProperty<float>? Property, KeyFrameState<float>? Kf, (float prev, float next) KfStart) y, float deltaY, float newY)
        {
            bool shared = ReferenceEquals(x.Property, y.Property);
            bool prefersX = MathF.Abs(deltaX) >= MathF.Abs(deltaY);
            if (!shared || prefersX) WriteScalar(x.Property, x.Kf, x.KfStart, deltaX, newX);
            if (!shared || !prefersX) WriteScalar(y.Property, y.Kf, y.KfStart, deltaY, newY);
        }

        private void WriteTranslate(EnsuredState ensured, float deltaX, float newX, float deltaY, float newY)
            => WriteAxes(
                (ensured.EditedTransX, ensured.KfTransX, ensured.KfStartTransX), deltaX, newX,
                (ensured.EditedTransY, ensured.KfTransY, ensured.KfStartTransY), deltaY, newY);

        public void OnPressed(PointerPressedEventArgs e)
        {
            if (StopForPlayback())
            {
                e.Handled = true;
                return;
            }

            PointerPoint pp = e.GetCurrentPoint(Image);
            if (!pp.Properties.IsLeftButtonPressed) return;

            // If Shift+click happens before framePanel has focus, no KeyDown fires, so initialize
            // _shift from the modifier state on the pointer event.
            _shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

            if (Kind == TransformHandlesOverlay.HandleKind.None)
            {
                OnPressedHitTest(e, pp);
                return;
            }

            // HitTest returns a handle only while the overlay has a shape, so its state is valid here.
            TransformHandlesOverlay overlay = View.transformHandlesOverlay;
            Drawable drawable = overlay.Drawable!;
            Element? element = overlay.Element;
            PlayerViewportTransform viewport = overlay.Viewport!;
            BtlRect localBounds = overlay.LocalBounds;
            BtlMatrix startUserMatrix = overlay.UserMatrix;
            BtlPoint pivotLocal = overlay.PivotLocal;
            startUserMatrix.TryInvert(out BtlMatrix invStartUserMatrix);

            AvaPoint startImagePos = pp.Position;
            AvaPoint pivotImage = overlay.PivotImage;

            _press = new PressState(
                Drawable: drawable,
                Element: element,
                Viewport: viewport,
                LocalBounds: localBounds,
                StartUserMatrix: startUserMatrix,
                InvStartUserMatrix: invStartUserMatrix,
                PivotLocal: pivotLocal,
                PivotImage: pivotImage,
                StartImagePos: startImagePos,
                PressTransform: drawable.Transform.Value,
                HasDrawingMatrix: true);

            _ensured = null;

            EditorSelection.Select(element);
            View.framePanel.Cursor = TransformHandlesOverlay.GetCursorForHandle(Kind);

            // Capture the pointer so handle drags receive Released even when the cursor leaves
            // framePanel. Without this, releasing outside the control would leave _press dangling
            // and subsequent re-entries would mutate the Transform without a held button.
            e.Pointer.Capture(View.framePanel);
            _capturedPointer = e.Pointer;

            e.Handled = true;
        }

        // Kind == None path: resolve the drawable via renderer hit-test instead of consuming a handle.
        private void OnPressedHitTest(PointerPressedEventArgs e, PointerPoint pp)
        {
            Scene scene = EditViewModel.Scene;
            AvaPoint imagePos = pp.Position;
            if (View.ViewportTransform is not { } viewport)
            {
                // Click arrived before framePanel laid out the image (layout race) — swallow it.
                _logger.LogDebug(
                    "OnPressedHitTest: invalid viewport (imageBounds={ImageBounds}, frameSize={FrameSize}), swallowing click.",
                    Image.Bounds.Size, scene.FrameSize.Value);
                _press = null;
                e.Handled = true;
                return;
            }

            AvaPoint scaledStartPosition = viewport.ToFrame(imagePos);

            Drawable? drawable;
            BtlMatrix? drawingMatrix;
            try
            {
                (drawable, drawingMatrix) = RenderThread.Dispatcher.Invoke(() =>
                {
                    SceneRenderer renderer = EditViewModel.Renderer.Value;
                    var compositionFrame = renderer.Compositor.EvaluateGraphics(Clock.CurrentTime.Value);
                    Drawable? hit = renderer.HitTest(compositionFrame,
                        new((float)scaledStartPosition.X, (float)scaledStartPosition.Y));
                    // The hit-test has just put the renderer on this frame, so it draws the drawable as shown.
                    return (hit, hit is null ? null : renderer.GetLocalBoundary(hit)?.Transform);
                }, RenderThreadWait);
            }
            catch (TimeoutException ex)
            {
                // Unlike an empty hit, a press the render thread did not answer must not select or deselect anything.
                _logger.LogWarning(ex, "Skipped a press: the render thread did not answer in time.");
                _press = null;
                TimedOut = true;
                e.Handled = true;
                return;
            }
            catch (Exception ex) when (
                ex is not OutOfMemoryException
                and not StackOverflowException
                and not System.Runtime.InteropServices.SEHException  // propagate GPU driver crashes
                and not AccessViolationException)                    // CSE defense-in-depth
            {
                // Avoid crashing the editor via the pointer-event pipeline, also when shutdown cancels the hit-test.
                _logger.LogError(
                    ex,
                    "OnPressedHitTest: renderer hit-test threw at scaledPos={ScaledPos}.",
                    scaledStartPosition);
                _press = null;
                e.Handled = true;
                return;
            }

            // Empty click: let normal selection logic run instead of swallowing it.
            if (drawable == null)
            {
                _press = null;
                return;
            }

            // Walk hierarchical parents so overlapping ZIndex elements don't alias to each other; fall
            // back to a ZIndex/time-window search only when the drawable's parent is outside this scene
            // (e.g. nested SceneDrawable).
            Element? element = drawable.FindHierarchicalParent<Element>();
            if (element == null || !scene.Children.Contains(element))
            {
                int zindex = drawable.ZIndex.Value;
                MediaTime time = Clock.CurrentTime.Value;
                element = FindEnabledElementAt(scene, zindex, time);
            }

            if (element != null)
            {
                EditorSelection.Select(element);
            }

            // A body drag moves the drawable through the matrix it is drawn with, a transition above it included,
            // whether or not the press is what selects it.
            BtlMatrix invDrawingMatrix = BtlMatrix.Identity;
            bool hasDrawing = drawingMatrix is { } matrix && matrix.TryInvert(out invDrawingMatrix);
            _press = new PressState(
                Drawable: drawable,
                Element: element,
                Viewport: viewport,
                LocalBounds: default,
                StartUserMatrix: hasDrawing ? drawingMatrix!.Value : BtlMatrix.Identity,
                InvStartUserMatrix: invDrawingMatrix,
                PivotLocal: default,
                PivotImage: default,
                StartImagePos: imagePos,
                PressTransform: drawable.Transform.Value,
                HasDrawingMatrix: hasDrawing);
            _ensured = null;

            // Capture the pointer for the same reason as OnPressed.
            e.Pointer.Capture(View.framePanel);
            _capturedPointer = e.Pointer;

            e.Handled = true;

            // Double-click on shape → path editor
            if (e.ClickCount == 2 && drawable is Graphics.Shapes.Shape shape)
            {
                ElementPropertyTabViewModel? tab = EditViewModel.FindToolTab<ElementPropertyTabViewModel>(
                    t => t.Element.Value == element);
                if (tab != null)
                {
                    foreach (EngineObjectPropertyViewModel item in tab.Items)
                    {
                        IPropertyEditorContext? prop = item.Properties.FirstOrDefault(v => v is GeometryEditorViewModel);
                        if (prop is GeometryEditorViewModel geometryEditorViewModel)
                        {
                            EditViewModel.Player.PathEditor.StartEdit(shape, geometryEditorViewModel, scaledStartPosition);
                            break;
                        }
                    }
                }
            }
        }

        private void EnsureOnFirstMove()
        {
            if (_ensured != null || _press == null) return;

            var ctx = new CompositionContext(Clock.CurrentTime.Value);

            // Snapshot before Ensure mutates the document — a non-finite value here aborts the drag so
            // we don't leave a structural mutation that the user can't fix via undo. Fallbacks must match
            // the property defaults of the R/S/T inserted by Ensure (T=0, S=100, R=0).
            var (probeR, probeS, probeT) = CanonicalTransformLayout.FindCanonicalTransforms(_press.Drawable.Transform.Evaluate(ctx));
            float startTransX = probeT?.X.Evaluate(ctx) ?? 0f;
            float startTransY = probeT?.Y.Evaluate(ctx) ?? 0f;
            float startScaleX = probeS?.ScaleX.Evaluate(ctx) ?? 100f;
            float startScaleY = probeS?.ScaleY.Evaluate(ctx) ?? 100f;
            float startRotation = probeR?.Rotation.Evaluate(ctx) ?? 0f;

            if (!float.IsFinite(startTransX) || !float.IsFinite(startTransY)
                || !float.IsFinite(startScaleX) || !float.IsFinite(startScaleY)
                || !float.IsFinite(startRotation))
            {
                AbortDrag(
                    "EnsureOnFirstMove: non-finite snapshot (T=({Tx},{Ty}), S=({Sx},{Sy}), R={Rot}); aborting drag before structural mutation.",
                    startTransX, startTransY, startScaleX, startScaleY, startRotation);
                return;
            }

            // A pending nudge commits now, so the Rollback that cancels this drag cannot revert it.
            EditViewModel.HistoryManager.FlushPendingMutations();
            CanonicalTransformLayoutResult ensured =
                CanonicalTransformLayout.Ensure(_press.Drawable, ctx);

            IProperty<float>? editedTransX = PropertyLinks.FindEdited(ensured.Translate.X) as IProperty<float>;
            IProperty<float>? editedTransY = PropertyLinks.FindEdited(ensured.Translate.Y) as IProperty<float>;
            IProperty<float>? editedScaleX = PropertyLinks.FindEdited(ensured.Scale.ScaleX) as IProperty<float>;
            IProperty<float>? editedScaleY = PropertyLinks.FindEdited(ensured.Scale.ScaleY) as IProperty<float>;
            IProperty<float>? editedRotation = PropertyLinks.FindEdited(ensured.Rotation.Rotation) as IProperty<float>;

            KeyFrameState<float>? kfTransX = editedTransX is null ? null : FindKf(editedTransX);
            KeyFrameState<float>? kfTransY = editedTransY is null ? null : FindKf(editedTransY);
            KeyFrameState<float>? kfScaleX = editedScaleX is null ? null : FindKf(editedScaleX);
            KeyFrameState<float>? kfScaleY = editedScaleY is null ? null : FindKf(editedScaleY);
            KeyFrameState<float>? kfRotation = editedRotation is null ? null : FindKf(editedRotation);

            BtlMatrix rotationMatrix = ensured.Rotation.CreateMatrix(ctx);
            // The press-time box was drawn through (-pivot) · group · AfterGroup.
            BtlMatrix intoGroup = BtlMatrix.CreateTranslation(-_press.PivotLocal.X, -_press.PivotLocal.Y)
                * ensured.Group.CreateMatrix(ctx);
            BtlMatrix? afterGroup = _press.HasDrawingMatrix && intoGroup.TryInvert(out BtlMatrix outOfGroup)
                ? outOfGroup * _press.StartUserMatrix
                : null;
            // A translate moves the drawable through everything applied after it, a transition's zoom included.
            BtlMatrix afterTranslate = afterGroup is { } groupToFrame
                && !(ensured.PostMatrixOfT * groupToFrame).ContainsPerspective()
                    ? ensured.PostMatrixOfT * groupToFrame
                    : ensured.PostMatrixOfT;
            BtlMatrix? invPostMatrixOfT = afterTranslate.TryInvert(out BtlMatrix invPostT) ? invPostT : null;

            _ensured = new EnsuredState
            {
                Translate = ensured.Translate,
                Scale = ensured.Scale,
                Rotation = ensured.Rotation,
                EditedTransX = editedTransX,
                EditedTransY = editedTransY,
                EditedScaleX = editedScaleX,
                EditedScaleY = editedScaleY,
                EditedRotation = editedRotation,
                Group = ensured.Group,
                InvPostMatrixOfT = invPostMatrixOfT,
                AfterGroup = afterGroup,
                RotationMatrix = rotationMatrix,
                StartTransX = startTransX,
                StartTransY = startTransY,
                StartScaleX = startScaleX,
                StartScaleY = startScaleY,
                StartRotation = startRotation,
                KfTransX = kfTransX,
                KfTransY = kfTransY,
                KfScaleX = kfScaleX,
                KfScaleY = kfScaleY,
                KfRotation = kfRotation,
                KfStartTransX = CaptureStartValues(kfTransX, startTransX),
                KfStartTransY = CaptureStartValues(kfTransY, startTransY),
                KfStartScaleX = CaptureStartValues(kfScaleX, startScaleX),
                KfStartScaleY = CaptureStartValues(kfScaleY, startScaleY),
                KfStartRotation = CaptureStartValues(kfRotation, startRotation),
            };
            _lastRotationSnap = startRotation;

            // Commit even on a zero-delta drag so the structural change is undoable on its own.
            if (ensured.StructureChanged)
            {
                _changed = true;
            }
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (StopForPlayback()) return;

            if (_press == null) return;

            if (View.RefusesEdit(_press.Element))
            {
                e.Handled = true;
