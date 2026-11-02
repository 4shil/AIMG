using System.Numerics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Beutl.Composition;
using Beutl.Controls;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.ProjectSystem;
using Beutl.Utilities;
using Beutl.ViewModels;
using Microsoft.Extensions.Logging;
using AvaPoint = Avalonia.Point;

namespace Beutl.Views;

public partial class PlayerView
{
    private sealed class MouseControl3DCamera : IEditingInteraction
    {
        private sealed class DragTargetState
        {
            public required Object3D Object { get; init; }
            public IProperty<Vector3>? PositionProperty { get; init; }
            public IProperty<Vector3>? RotationProperty { get; init; }
            public IProperty<Vector3>? ScaleProperty { get; init; }
            public required Vector3 StartLocalPosition { get; init; }
            public required Vector3 StartLocalRotation { get; init; }
            public required Vector3 StartLocalScale { get; init; }
            public required Vector3 StartWorldPosition { get; init; }
            public required Quaternion StartWorldOrientation { get; init; }
            public required Matrix4x4 InvParentWorldMatrix { get; init; }
            public required Quaternion InvParentWorldRotation { get; init; }
            public required KeyFrameState<Vector3>? PositionKeyFrame { get; init; }
            public required KeyFrameState<Vector3>? RotationKeyFrame { get; init; }
            public required KeyFrameState<Vector3>? ScaleKeyFrame { get; init; }
            public Vector3 AppliedPosDelta { get; set; }
            public Vector3 AppliedRotDelta { get; set; }
            public Vector3 AppliedScaleDelta { get; set; }
        }

        private sealed class LightDragState
        {
            public required Light3D Light { get; init; }
            public required IProperty<Vector3>? PositionProperty { get; init; }
            public required IProperty<Vector3>? DirectionProperty { get; init; }
            public required Vector3 StartPosition { get; init; }
            public required Vector3 StartDirection { get; init; }
            // Differs from StartDirection only when the direction is zero, which cannot be turned.
            public required Vector3 StoredDirection { get; init; }
            public required KeyFrameState<Vector3>? PositionKeyFrame { get; init; }
            public required KeyFrameState<Vector3>? DirectionKeyFrame { get; init; }
            public Vector3 AppliedPositionDelta { get; set; }
            public Vector3 AppliedDirectionDelta { get; set; }
        }

        private bool _rightPressed;
        private bool _leftPressed;
        // Holds the history from the first write of a drag, so Escape and Undo can give the drag up.
        private DragSession? _drag;
        // Where the preview-only camera was when the drag began, which the history does not put back.
        private (Vector3 Position, Vector3 Target)? _overrideStart;
        private AvaPoint _lastPosition;
        private AvaPoint _dragStartPosition;
        private Scene3D? _scene3D;
        private Camera3D? _camera;
        private bool _isCameraOverride;
        private float _yaw;
        private float _pitch;
        private readonly HashSet<Key> _pressedKeys = [];
        private DispatcherTimer? _movementTimer;
        private KeyFrameState<Vector3>? _positionKeyFrame;
        private KeyFrameState<Vector3>? _targetKeyFrame;
        private IProperty<Vector3>? _editedCameraPosition;
        private IProperty<Vector3>? _editedCameraTarget;
        // Properties this gesture edits through a link; their elements' cached frames go stale too.
        private readonly HashSet<IProperty> _followers = new(ReferenceEqualityComparer.Instance);

        // Left button object manipulation (single or multi-select batch)
        private readonly List<Object3D> _pendingDragSelection = [];
        private Guid? _pendingDragPrimaryId;
        private readonly List<DragTargetState> _dragTargets = [];
        private Light3D? _pendingDragLight;
        private LightDragState? _lightDrag;
        private Vector3 _dragStartPivot;
        private Quaternion _dragGizmoOrientation = Quaternion.Identity;
        private GizmoMode _currentGizmoMode;
        private GizmoSpace _currentGizmoSpace;
        private GizmoAxis _selectedGizmoAxis;
        private float _dragWorldUnitsPerRenderPixel = 1f;
        // Frame to render pixels for the drag in progress, found at its first move.
        private Matrix? _frameToScene;

        private const float RotationSpeed = 0.005f;
        // World units are pixels: 10 px per movement tick, 30 px per wheel notch.
        private const float MoveSpeed = 10f;
        private const float ObjectRotateSpeed = 0.5f;
        private const float ObjectScaleSpeed = 0.01f;

        public bool IsRightMouseFlying => _rightPressed;

        public required PlayerView View { get; init; }

        public required PlayerViewModel ViewModel { get; init; }

        public required IEditorClock Clock { get; init; }

        public required IEditorSelection EditorSelection { get; init; }

        public EditViewModel EditViewModel => ViewModel.EditViewModel;

        private CompositionContext CompositionContext => field ??= new(Clock.CurrentTime.Value);

        private Control Image => View.image;

        private KeyFrameState<Vector3>? FindKeyFramePairOrNull(IProperty<Vector3> property)
        {
            return FindKeyFramePair(property, Clock, EditViewModel.Scene);
        }

        private IProperty<T>? ResolveEdited<T>(IProperty<T> property, HashSet<IProperty>? claimed = null)
        {
            if (PropertyLinks.FindEdited(property) is not IProperty<T> edited)
                return null;
            if (!ReferenceEquals(edited, property))
                _followers.Add(property);
            if (claimed is not null && !claimed.Add(edited))
                return null;
            return edited;
        }

        private bool WriteVector3(
            IProperty<Vector3>? property,
            KeyFrameState<Vector3>? keyFrames,
            Vector3 delta,
            Vector3 newValue)
        {
            if (property is null)
                return false;
            if (View.RefusesEdit(property.GetOwnerObject() as IHierarchical))
                return false;
            if (!SetKeyFrameValue(keyFrames, delta))
                property.Value = newValue;
            InvalidateUncommittedFrames(property);
            return true;
        }

        private bool WriteScalar(
            IProperty<float>? property,
            KeyFrameState<float>? keyFrames,
            float delta,
            float newValue)
        {
            if (property is null)
                return false;
            if (View.RefusesEdit(property.GetOwnerObject() as IHierarchical))
                return false;
            if (!SetScalarKeyFrameValue(keyFrames, delta))
                property.Value = newValue;
            InvalidateUncommittedFrames(property);
            return true;
        }

        // キーフレームがない場合はfalseを返す
        private static bool SetKeyFrameValue(KeyFrameState<Vector3>? keyframes, Vector3 delta)
        {
            if (keyframes?.Components is { } components)
            {
                components.TransformValues(value => value + delta, keyframes.Time);
                return true;
            }
            switch ((keyframes?.Previous, keyframes?.Next))
            {
                case (null, null):
                    return false;

                case ({ } prev, { } next):
                    prev.Value.Value += delta;
                    next.Value.Value += delta;
                    break;

                case ({ } prev, null):
                    prev.Value.Value += delta;
                    break;

                case (null, { } next):
                    next.Value.Value += delta;
                    break;
            }

            return true;
        }

        private static bool SetScalarKeyFrameValue(KeyFrameState<float>? keyframes, float delta)
        {
            if (keyframes?.Components is { } components)
            {
                components.TransformValues(value => value + delta, keyframes.Time);
                return true;
            }
            switch ((keyframes?.Previous, keyframes?.Next))
            {
                case (null, null):
                    return false;

                case ({ } prev, { } next):
                    prev.Value.Value += delta;
                    next.Value.Value += delta;
                    break;

                case ({ } prev, null):
                    prev.Value.Value += delta;
                    break;

                case (null, { } next):
                    next.Value.Value += delta;
                    break;
            }

            return true;
        }

        public void OnPressed(PointerPressedEventArgs e)
        {
            if (StopForPlayback())
            {
                e.Handled = true;
                return;
            }

            PointerPoint pointerPoint = e.GetCurrentPoint(Image);
            _lastPosition = pointerPoint.Position;
            _dragStartPosition = pointerPoint.Position;

            FindScene3DAndCamera();

            if (pointerPoint.Properties.IsLeftButtonPressed)
            {
                try
                {
                    OnLeftPressed(e);
                }
                catch (TimeoutException ex)
                {
                    // An answer the render thread did not give must not select or deselect anything.
                    s_logger.LogWarning(ex, "Skipped a 3D press: the render thread did not answer in time.");
                    ViewModel.IsDragging3DGizmo = false;
                    _leftPressed = false;
                    e.Handled = true;
                }
            }
            else if (pointerPoint.Properties.IsRightButtonPressed)
            {
                OnRightPressed(e);
            }
        }

        private void OnLeftPressed(PointerPressedEventArgs e)
        {
            _leftPressed = true;
            _selectedGizmoAxis = GizmoAxis.None;
            _pendingDragSelection.Clear();
            _pendingDragPrimaryId = null;
            _dragTargets.Clear();
            _pendingDragLight = null;
            _lightDrag = null;
            _frameToScene = null;

            if (_scene3D == null || View.ViewportTransform is not { } viewport)
                return;

            var sceneResource = RenderThread.Dispatcher.Invoke(PrepareScene3DForPick, RenderThreadWait);
            if (sceneResource?.Renderer == null)
                return;

            // Renderer3D hit-tests in RenderWidth x RenderHeight space, which the scene's 2D transform places in the frame.
            Scene3D scene3D = _scene3D;
            Matrix frameToScene = RenderThread.Dispatcher.Invoke(() => GetFrameToScene(scene3D), RenderThreadWait);
            _frameToScene = frameToScene;
            Point screenPoint = frameToScene.Transform(viewport.ToFrame(_lastPosition).ToBtlPoint());

            var currentGizmoTarget = _scene3D.GizmoTarget.Value;
            var currentGizmoMode = _scene3D.GizmoMode.Value;
            var currentGizmoSpace = ViewModel.SelectedGizmoSpace.Value;
            bool isMultiSelectToggle = e.KeyModifiers.HasFlag(KeyModifiers.Shift)
                || e.KeyModifiers.HasFlag(KeyModifiers.Control)
                || e.KeyModifiers.HasFlag(KeyModifiers.Meta);

            // Sync active selection from scene state when this is a fresh press.
            IReadOnlyList<Object3D> existingSelection = ResolveCurrentSelection(_scene3D);
            Light3D? selectedLight = ResolveCurrentLight(_scene3D);

            // Allow Ctrl+Drag directly on a gizmo handle for temporary snap inversion; Shift+Click skips gizmo to toggle selection.
            if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                if (selectedLight is not null && ViewModel.ActiveGizmoMode != GizmoMode.None)
                {
                    LightMarker? marker = RenderThread.Dispatcher.Invoke(() =>
                        sceneResource.Renderer.FindLightMarker(selectedLight.Id.Value), RenderThreadWait);
                    if (marker is { } lightMarker)
                    {
                        GizmoMode lightMode = ViewModel.ActiveGizmoMode;
                        GizmoAxis gizmoAxis = RenderThread.Dispatcher.Invoke(() =>
                            sceneResource.Renderer.GizmoHitTest(screenPoint, lightMarker, lightMode, currentGizmoSpace),
                            RenderThreadWait);

                        if (gizmoAxis != GizmoAxis.None)
                        {
                            _selectedGizmoAxis = gizmoAxis;
                            _currentGizmoMode = lightMode;
                            _currentGizmoSpace = currentGizmoSpace;
                            _pendingDragLight = selectedLight;
                            e.Handled = true;
                            return;
                        }
                    }
                }
                else if (existingSelection.Count > 0 && currentGizmoMode != GizmoMode.None)
                {
                    (Vector3 pivot, Quaternion orientation, bool hasTarget) = RenderThread.Dispatcher.Invoke(() =>
                        ResolveGizmoPivotAndOrientation(sceneResource, existingSelection, currentGizmoTarget), RenderThreadWait);

                    if (hasTarget)
                    {
                        GizmoAxis gizmoAxis = RenderThread.Dispatcher.Invoke(() =>
                            sceneResource.Renderer.GizmoHitTest(screenPoint, pivot, orientation, currentGizmoMode, currentGizmoSpace),
                            RenderThreadWait);

                        if (gizmoAxis != GizmoAxis.None)
                        {
                            _selectedGizmoAxis = gizmoAxis;
                            _currentGizmoMode = ViewModel.ActiveGizmoMode;
                            _currentGizmoSpace = currentGizmoSpace;
                            _pendingDragSelection.AddRange(existingSelection);
                            _pendingDragPrimaryId = currentGizmoTarget;
                            e.Handled = true;
                            return;
                        }
                    }
                }
            }

            if (_scene3D.ShowLightMarkers.Value)
            {
                LightMarker? marker = RenderThread.Dispatcher.Invoke(() =>
                    sceneResource.Renderer.LightMarkerHitTest(screenPoint), RenderThreadWait);
                if (marker is { } hitMarker && hitMarker.Light.GetOriginal() is { } hitLight)
                {
                    ViewModel.Set3DLightSelection(_scene3D, hitLight);
                    _currentGizmoMode = ViewModel.ActiveGizmoMode;
                    _currentGizmoSpace = ViewModel.SelectedGizmoSpace.Value;
                    _pendingDragLight = hitLight;
                    e.Handled = true;
                    return;
                }
            }

            IReadOnlyList<Object3D.Resource> hitPath = RenderThread.Dispatcher.Invoke(() =>
                sceneResource.Renderer.HitTestWithPath(screenPoint), RenderThreadWait);

            if (hitPath.Count > 0)
            {
                bool isDoubleClick = e.ClickCount >= 2;
                Object3D.Resource? targetResource = SelectFromHitPath(hitPath, currentGizmoTarget, isDoubleClick);
                Object3D? hitObject = targetResource?.GetOriginal();

                if (hitObject != null)
                {
                    if (isMultiSelectToggle)
                    {
                        var updated = new List<Object3D>(existingSelection);
                        if (updated.Contains(hitObject))
                        {
                            updated.Remove(hitObject);
                            ViewModel.Set3DSelection(_scene3D, updated);
                            // Removing an object from selection should not begin a drag.
                            ViewModel.IsDragging3DGizmo = false;
                            _leftPressed = false;
                            e.Handled = true;
                            return;
                        }
                        else
                        {
                            updated.Add(hitObject);
                            ViewModel.Set3DSelection(_scene3D, updated, primary: hitObject);
                            _currentGizmoMode = ViewModel.ActiveGizmoMode;
                            _currentGizmoSpace = ViewModel.SelectedGizmoSpace.Value;
                            _pendingDragSelection.AddRange(updated);
                            _pendingDragPrimaryId = hitObject.Id.Value;
                        }
                    }
                    else
                    {
                        // Plain click on an already multi-selected object keeps single selection consistent with 2D/3D editors.
                        ViewModel.Set3DSelection(_scene3D, [hitObject], primary: hitObject);
                        _currentGizmoMode = ViewModel.ActiveGizmoMode;
                        _currentGizmoSpace = ViewModel.SelectedGizmoSpace.Value;
                        _pendingDragSelection.Add(hitObject);
                        _pendingDragPrimaryId = hitObject.Id.Value;
                    }
                }
            }
            else if (!isMultiSelectToggle)
            {
                ViewModel.Set3DSelection(_scene3D, []);
            }

            e.Handled = true;
        }

        private Light3D? ResolveCurrentLight(Scene3D scene)
        {
            if (ViewModel.Selected3DLight is { } selected && scene.GizmoLight.Value == selected.Id.Value)
                return selected;

            return null;
        }

        private IReadOnlyList<Object3D> ResolveCurrentSelection(Scene3D scene)
        {
            if (ReferenceEquals(ViewModel.Active3DScene, scene) && ViewModel.Selected3DObjects.Count > 0)
            {
                return ViewModel.Selected3DObjects;
            }

            var result = new List<Object3D>();
            if (scene.GizmoTargets.Value is { Length: > 0 } ids)
            {
                foreach (Guid id in ids)
                {
                    if (FindObject3DById(scene.Objects, id) is { } obj && !result.Contains(obj))
                        result.Add(obj);
                }
            }

            if (result.Count == 0 && scene.GizmoTarget.Value is { } singleId
                && FindObject3DById(scene.Objects, singleId) is { } single)
            {
                result.Add(single);
            }

            return result;
        }

        private static Object3D? FindObject3DById(IEnumerable<Object3D> objects, Guid id)
        {
            foreach (Object3D obj in objects)
            {
                if (obj.Id.Value == id)
                    return obj;

                if (obj is Group3D group && FindObject3DById(group.Children, id) is { } child)
                    return child;
            }

            return null;
        }

        private static (Vector3 Pivot, Quaternion Orientation, bool HasTarget) ResolveGizmoPivotAndOrientation(
            Scene3D.Resource sceneResource,
            IReadOnlyList<Object3D> selection,
            Guid? primaryId)
        {
            var resources = new List<Object3D.Resource>(selection.Count);
            Object3D.Resource? primaryRes = null;
            foreach (Object3D obj in selection)
            {
                if (FindObjectResource(sceneResource.Objects, obj.Id.Value) is { } res)
                {
                    resources.Add(res);
                    if (primaryId.HasValue && obj.Id.Value == primaryId.Value)
                        primaryRes = res;
                }
            }

            if (resources.Count == 0)
                return (Vector3.Zero, Quaternion.Identity, false);

            List<Object3D.Resource> topmost = Renderer3D.FilterTopmostSelected(sceneResource.Objects, resources);
            if (topmost.Count == 0)
                topmost = resources;

            primaryRes ??= topmost[^1];
            Vector3 pivot = topmost.Count > 1
                ? Renderer3D.ComputeSelectionPivot(sceneResource.Objects, topmost)
                : Renderer3D.GetWorldPosition(sceneResource.Objects, topmost[0]);
            Quaternion orientation = Renderer3D.GetWorldOrientation(
                sceneResource.Objects,
                topmost.Count == 1 ? topmost[0] : primaryRes);
            return (pivot, orientation, true);
        }

        private void CaptureDragTargets(
            Scene3D.Resource sceneResource,
            IReadOnlyList<Object3D> selection,
            Guid? primaryId)
        {
            _dragTargets.Clear();
            if (selection.Count == 0)
                return;

            var captured = RenderThread.Dispatcher.Invoke(() =>
            {
                var matched = new List<Object3D.Resource>(selection.Count);
                Object3D.Resource? primaryRes = null;
                foreach (Object3D obj in selection)
                {
                    if (FindObjectResource(sceneResource.Objects, obj.Id.Value) is { } res)
                    {
                        matched.Add(res);
                        if (primaryId.HasValue && obj.Id.Value == primaryId.Value)
                            primaryRes = res;
                    }
                }

                if (matched.Count == 0)
                    return (Pivot: Vector3.Zero, Orientation: Quaternion.Identity, Items: new List<(Object3D Obj, Vector3 WorldPos, Quaternion WorldRot, Matrix4x4 InvParent, Quaternion InvParentRot)>());

                List<Object3D.Resource> topmost = Renderer3D.FilterTopmostSelected(sceneResource.Objects, matched);
                if (topmost.Count == 0)
                    topmost = matched;

                primaryRes ??= topmost[^1];
                Vector3 pivot = topmost.Count > 1
                    ? Renderer3D.ComputeSelectionPivot(sceneResource.Objects, topmost)
                    : Renderer3D.GetWorldPosition(sceneResource.Objects, topmost[0]);
                Quaternion orientation = Renderer3D.GetWorldOrientation(
                    sceneResource.Objects,
                    topmost.Count == 1 ? topmost[0] : primaryRes);

                var items = new List<(Object3D Obj, Vector3 WorldPos, Quaternion WorldRot, Matrix4x4 InvParent, Quaternion InvParentRot)>(topmost.Count);
                foreach (Object3D.Resource res in topmost)
                {
                    if (res.GetOriginal() is not Object3D original)
                        continue;

                    Vector3 worldPos = Renderer3D.GetWorldPosition(sceneResource.Objects, res);
                    Quaternion worldRot = Renderer3D.GetWorldOrientation(sceneResource.Objects, res);
                    Matrix4x4 parentMat = Renderer3D.GetParentWorldMatrix(sceneResource.Objects, res);
                    if (!Matrix4x4.Invert(parentMat, out Matrix4x4 invParent))
                        invParent = Matrix4x4.Identity;
                    Quaternion invParentRot = Quaternion.Inverse(Renderer3D.GetRotation(parentMat));
                    items.Add((original, worldPos, worldRot, invParent, invParentRot));
                }

                return (Pivot: pivot, Orientation: orientation, Items: items);
            }, RenderThreadWait);

            _dragStartPivot = captured.Pivot;
            _dragGizmoOrientation = captured.Orientation;
            _dragWorldUnitsPerRenderPixel = GetWorldUnitsPerRenderPixelAt(_dragStartPivot);

            var claimed = new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
            foreach (var item in captured.Items)
            {
                IProperty<Vector3>? positionProperty = ResolveEdited(item.Obj.Position, claimed);
                IProperty<Vector3>? rotationProperty = ResolveEdited(item.Obj.Rotation, claimed);
                IProperty<Vector3>? scaleProperty = ResolveEdited(item.Obj.Scale, claimed);
                _dragTargets.Add(new DragTargetState
                {
                    Object = item.Obj,
                    PositionProperty = positionProperty,
                    RotationProperty = rotationProperty,
                    ScaleProperty = scaleProperty,
                    StartLocalPosition = item.Obj.Position.Evaluate(CompositionContext),
                    StartLocalRotation = item.Obj.Rotation.Evaluate(CompositionContext),
                    StartLocalScale = item.Obj.Scale.Evaluate(CompositionContext),
                    StartWorldPosition = item.WorldPos,
                    StartWorldOrientation = item.WorldRot,
                    InvParentWorldMatrix = item.InvParent,
                    InvParentWorldRotation = item.InvParentRot,
                    PositionKeyFrame = positionProperty is null ? null : FindKeyFramePairOrNull(positionProperty),
                    RotationKeyFrame = rotationProperty is null ? null : FindKeyFramePairOrNull(rotationProperty),
                    ScaleKeyFrame = scaleProperty is null ? null : FindKeyFramePairOrNull(scaleProperty),
                });
            }
        }

        private static Object3D.Resource? SelectFromHitPath(
            IReadOnlyList<Object3D.Resource> hitPath, Guid? currentGizmoTarget, bool isDoubleClick)
        {
            Object3D.Resource? targetResource = null;

            int currentIndex = -1;
            if (currentGizmoTarget.HasValue)
            {
                for (int i = 0; i < hitPath.Count; i++)
                {
                    if (hitPath[i].GetOriginal()?.Id.Value == currentGizmoTarget.Value)
                    {
                        currentIndex = i;
                        break;
                    }
                }
            }

            if (isDoubleClick && currentIndex >= 0)
            {
                targetResource = currentIndex < hitPath.Count - 1
                    ? hitPath[currentIndex + 1]
                    : hitPath[currentIndex];
            }
            else if (currentIndex >= 0)
            {
                targetResource = hitPath[currentIndex];
            }
            else
            {
                targetResource = hitPath[0];
            }

            return targetResource;
        }

        private void OnRightPressed(PointerPressedEventArgs e)
        {
            _rightPressed = true;

            if (_camera != null)
            {
                // カメラの方向からYawとPitchを計算する（+Yが下向きなので、Pitchが増えると下を向く）
                var position = _camera.Position.Evaluate(CompositionContext);
                var target = _camera.Target.Evaluate(CompositionContext);
                var forward = Vector3.Normalize(target - position);

                _yaw = MathF.Atan2(forward.X, forward.Z);
                _pitch = MathF.Asin(Math.Clamp(forward.Y, -1f, 1f));

                if (!_isCameraOverride)
                {
                    _editedCameraPosition = ResolveEdited(_camera.Position);
                    _editedCameraTarget = ResolveEdited(_camera.Target);
                    _positionKeyFrame = _editedCameraPosition is null ? null : FindKeyFramePairOrNull(_editedCameraPosition);
                    _targetKeyFrame = _editedCameraTarget is null ? null : FindKeyFramePairOrNull(_editedCameraTarget);
                }
                else
                {
                    _editedCameraPosition = null;
                    _editedCameraTarget = null;
                    _positionKeyFrame = null;
                    _targetKeyFrame = null;
                }
            }

            e.Handled = true;
        }

        public void OnMoved(PointerEventArgs e)
        {
            if (StopForPlayback()) return;

            AvaPoint position = e.GetPosition(Image);
            AvaPoint delta = position - _lastPosition;

            if (_leftPressed
                && (_dragTargets.Count > 0
                    || _pendingDragSelection.Count > 0
                    || _lightDrag is not null
                    || _pendingDragLight is not null)
                && _camera != null)
            {
                Light3D? dragLight = _lightDrag?.Light ?? _pendingDragLight;
                if (View.RefusesEdit(_scene3D) || (dragLight is not null && View.RefusesEdit(dragLight)))
                {
                    e.Handled = true;
                    return;
                }

                if (_lightDrag is null && _pendingDragLight is not null)
                {
                    CaptureLightDragState(_pendingDragLight);
                    _pendingDragLight = null;
                    if (_lightDrag is null)
                    {
                        e.Handled = true;
                        return;
                    }

                    ViewModel.IsDragging3DGizmo = true;
                }
                else if (_lightDrag is null && _dragTargets.Count == 0)
                {
                    try
                    {
                        Scene3D.Resource? sceneResource = RenderThread.Dispatcher.Invoke(FindScene3DResource, RenderThreadWait);
                        if (sceneResource is null)
                        {
                            e.Handled = true;
                            return;
                        }

                        CaptureDragTargets(sceneResource, _pendingDragSelection, _pendingDragPrimaryId);
                    }
                    catch (TimeoutException ex)
                    {
                        // Without the render thread's world coordinates the move would go the wrong way.
                        s_logger.LogWarning(ex, "Skipped a 3D move: the render thread did not answer in time.");
                        e.Handled = true;
                        return;
                    }

                    if (_dragTargets.Count == 0)
                    {
                        e.Handled = true;
                        return;
                    }

                    ViewModel.IsDragging3DGizmo = true;
                }

                if (!BeginDrag())
                {
                    e.Handled = true;
                    return;
                }

                using IDisposable write = _drag!.Enter();

                // Ctrl temporarily inverts the 3D snap toggle during a drag.
                bool snapActive = ViewModel.IsViewport3DSnapEnabled.Value
                    ^ e.KeyModifiers.HasFlag(KeyModifiers.Control);

                var cameraPosition = _camera.Position.Evaluate(CompositionContext);
                var cameraTarget = _camera.Target.Evaluate(CompositionContext);
                var forward = Vector3.Normalize(cameraTarget - cameraPosition);
                var up = _camera.Up.Evaluate(CompositionContext);
                var right = Vector3.Normalize(Vector3.Cross(forward, up));
                var cameraUp = Vector3.Normalize(Vector3.Cross(right, forward));

                AvaPoint totalDelta = position - _dragStartPosition;

                if (_lightDrag is { } lightDrag)
                {
                    switch (_currentGizmoMode)
                    {
                        case GizmoMode.Translate:
                            try
                            {
                                TranslateLightDrag(
                                    lightDrag,
                                    ToRenderDelta(_dragStartPosition, position),
                                    right,
                                    cameraUp,
                                    snapActive);
                            }
                            catch (TimeoutException ex)
                            {
                                // Without the render thread's world coordinates the move would go the wrong way.
                                s_logger.LogWarning(ex, "Skipped a 3D move: the render thread did not answer in time.");
                            }

                            break;

                        case GizmoMode.Rotate:
                            RotateLightDrag(lightDrag, totalDelta, snapActive);
                            break;
                    }
                }
                else
                {
                    switch (_currentGizmoMode)
                    {
                        case GizmoMode.Translate:
                            try
                            {
                                TranslateDragTargets(ToRenderDelta(_dragStartPosition, position), right, cameraUp, snapActive);
                            }
                            catch (TimeoutException ex)
                            {
                                // Without the render thread's world coordinates the move would go the wrong way.
                                s_logger.LogWarning(ex, "Skipped a 3D move: the render thread did not answer in time.");
                            }

                            break;

                        case GizmoMode.Rotate:
                            RotateDragTargets(totalDelta, snapActive);
                            break;

                        case GizmoMode.Scale:
                            ScaleDragTargets(totalDelta, snapActive);
                            break;
                    }
                }

                _lastPosition = position;
                e.Handled = true;
            }
            else if (_rightPressed && _camera != null)
            {
                if (!_isCameraOverride && View.RefusesEdit(_scene3D))
                {
                    e.Handled = true;
                    return;
                }

                if (BeginDrag())
                {
                    using (_drag!.Enter())
                        OrbitCamera(_camera, delta);
                }

                _lastPosition = position;
                e.Handled = true;
            }
        }

        private void TranslateDragTargets(AvaPoint totalRenderDelta, Vector3 right, Vector3 cameraUp, bool snapActive)
        {
            Vector3 rawScreenMovement = (right * (float)totalRenderDelta.X + cameraUp * -(float)totalRenderDelta.Y)
                * _dragWorldUnitsPerRenderPixel;
            float snapStep = ViewModel.Viewport3DTranslateSnapStep.Value;

            Vector3 worldDelta = Viewport3DTransformMath.ComputeTranslationDelta(
                _dragStartPivot,
                rawScreenMovement,
                _selectedGizmoAxis,
                _currentGizmoSpace,
                _dragGizmoOrientation,
                snapActive,
                snapStep);

            foreach (DragTargetState item in _dragTargets)
            {
                Vector3 desiredLocalDelta = Vector3.TransformNormal(worldDelta, item.InvParentWorldMatrix);
                Vector3 incremental = desiredLocalDelta - item.AppliedPosDelta;
                if (incremental.LengthSquared() < 1e-10f)
                    continue;

                if (WriteVector3(
                    item.PositionProperty,
                    item.PositionKeyFrame,
                    incremental,
