using System.Numerics;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Gizmo;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Meshes;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Utilities;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels;

public enum Viewport3DViewPreset
{
    Front,
    Back,
    Right,
    Left,
    Top,
    Bottom,
}

public partial class PlayerViewModel
{
    private Scene3D? _active3DScene;
    private readonly List<Object3D> _selected3DObjects = [];
    private Object3D? _primarySelected3DObject;
    private Light3D? _selected3DLight;
    private Viewport3DViewPreset? _activeOrthoPreset;
    private GizmoHudEditSession? _gizmoHudSession;
    private bool _gizmoHudSessionMutated;

    public ReactivePropertySlim<GizmoSpace> SelectedGizmoSpace { get; } = new(GizmoSpace.World);

    public ReactivePropertySlim<bool> IsLocalGizmoSpace { get; } = new(false);

    public ReactivePropertySlim<string> GizmoSpaceLabel { get; } = new(Strings.Gizmo_SpaceWorld);

    public ReactivePropertySlim<bool> ShowGizmoTransformHud { get; } = new(false);

    public ReactivePropertySlim<bool> ShowViewport3DProjectionBadge { get; } = new(false);

    public ReactiveProperty<bool> IsViewport3DSnapEnabled { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DTranslateSnapStep { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DRotateSnapStep { get; private set; } = null!;

    public ReactiveProperty<float> Viewport3DScaleSnapStep { get; private set; } = null!;

    public ReactivePropertySlim<bool> IsOrthographicPreview { get; } = new(false);

    public ReactivePropertySlim<string> Viewport3DProjectionLabel { get; } = new(Strings.Viewport3D_Perspective);

    public ReactivePropertySlim<bool> HasSelected3DObject { get; } = new(false);

    public ReactivePropertySlim<int> Selected3DObjectCount { get; } = new(0);

    public ReactivePropertySlim<string> Selected3DObjectLabel { get; } = new("");

    public ReactivePropertySlim<float> GizmoHudX { get; } = new(0f);

    public ReactivePropertySlim<float> GizmoHudY { get; } = new(0f);

    public ReactivePropertySlim<float> GizmoHudZ { get; } = new(0f);

    public ReactivePropertySlim<bool> IsGizmoHudRelative { get; } = new(false);

    public ReactivePropertySlim<string> GizmoHudUnit { get; } = new("");

    internal ReactivePropertySlim<(float Small, float Large)> GizmoHudSteps { get; } = new((1f, 10f));

    internal Scene3D? Active3DScene => _active3DScene;

    internal IReadOnlyList<Object3D> Selected3DObjects => _selected3DObjects;

    internal Object3D? PrimarySelected3DObject => _primarySelected3DObject;

    internal Light3D? Selected3DLight => _selected3DLight;

    internal GizmoMode ActiveGizmoMode
    {
        get
        {
            if (_selected3DLight is { } light && GetLightShape(light) is { } shape)
                return LightGizmo.GetEffectiveMode(shape, SelectedGizmoMode.Value);

            return SelectedGizmoMode.Value;
        }
    }

    internal bool IsDragging3DGizmo { get; set; }

    private void InitializeCamera3D(EditorConfig editorConfig)
    {
        IsViewport3DSnapEnabled = SettingBinding.Bind(editorConfig.IsViewport3DSnapEnabled, _disposables);
        Viewport3DTranslateSnapStep = SettingBinding.Bind(editorConfig.Viewport3DTranslateSnapStep, _disposables);
        Viewport3DRotateSnapStep = SettingBinding.Bind(editorConfig.Viewport3DRotateSnapStep, _disposables);
        Viewport3DScaleSnapStep = SettingBinding.Bind(editorConfig.Viewport3DScaleSnapStep, _disposables);

        SelectedGizmoSpace.Subscribe(space =>
            {
                ResetGizmoHudSession();
                IsLocalGizmoSpace.Value = space == GizmoSpace.Local;
                GizmoSpaceLabel.Value = space == GizmoSpace.Local
                    ? Strings.Gizmo_SpaceLocal
                    : Strings.Gizmo_SpaceWorld;
                if (IsCameraMode.Value)
                {
                    UpdateAllGizmoSpaces(space);
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);

        IsCameraMode.CombineLatest(HasSelected3DObject, static (camera, hasSel) => camera && hasSel)
            .Subscribe(show => ShowGizmoTransformHud.Value = show)
            .DisposeWith(_disposables);

        IsCameraMode.CombineLatest(IsOrthographicPreview, static (camera, ortho) => camera && ortho)
            .Subscribe(show => ShowViewport3DProjectionBadge.Value = show)
            .DisposeWith(_disposables);

        SelectedGizmoMode.Subscribe(_ =>
            {
                ResetGizmoHudSession();
                if (IsCameraMode.Value)
                {
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);

        CurrentFrame.Subscribe(_ =>
            {
                ResetGizmoHudSession();
                if (IsCameraMode.Value && (_selected3DObjects.Count > 0 || _selected3DLight is not null))
                {
                    RefreshGizmoHud();
                }
            })
            .DisposeWith(_disposables);
    }

    public void SelectGizmoMode(GizmoMode mode)
    {
        if (mode is GizmoMode.Translate or GizmoMode.Rotate or GizmoMode.Scale)
        {
            SelectedGizmoMode.Value = mode;
        }
    }

    public void ToggleGizmoSpace()
    {
        SelectedGizmoSpace.Value = SelectedGizmoSpace.Value == GizmoSpace.World
            ? GizmoSpace.Local
            : GizmoSpace.World;
    }

    public void ToggleViewport3DSnap()
    {
        IsViewport3DSnapEnabled.Value = !IsViewport3DSnapEnabled.Value;
    }

    internal static Camera3D? GetActiveCamera3D(Scene3D? scene)
        => scene?.PreviewCameraOverride.Value ?? scene?.Camera.Value;

    internal static bool IsPreviewCameraOverrideActive(Scene3D? scene)
        => scene?.PreviewCameraOverride.Value is not null;

    internal void SetActive3DScene(Scene3D? scene)
    {
        if (ReferenceEquals(_active3DScene, scene))
            return;

        if (_active3DScene is not null)
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
            SetPreviewState(_active3DScene.PreviewCameraOverride, null);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _primarySelected3DObject = null;
        _selected3DLight = null;
        _activeOrthoPreset = null;
        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    internal void Set3DSelection(Scene3D? scene, IReadOnlyList<Object3D> objects, Object3D? primary = null)
    {
        if (_active3DScene is not null && !ReferenceEquals(_active3DScene, scene))
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _selected3DLight = null;
        if (scene is not null)
        {
            SetPreviewState(scene.GizmoLight, null);
        }

        foreach (Object3D obj in objects)
        {
            if (!_selected3DObjects.Contains(obj))
                _selected3DObjects.Add(obj);
        }

        _primarySelected3DObject = primary is not null && _selected3DObjects.Contains(primary)
            ? primary
            : _selected3DObjects.Count > 0 ? _selected3DObjects[^1] : null;

        if (scene is not null)
        {
            if (_selected3DObjects.Count > 0 && _primarySelected3DObject is not null)
            {
                SetPreviewState(scene.GizmoTarget, _primarySelected3DObject.Id.Value);
                SetPreviewState(scene.GizmoTargets, _selected3DObjects.Count > 1
                    ? _selected3DObjects.Select(static o => o.Id.Value).ToArray()
                    : null);
                SetPreviewState(scene.GizmoMode, SelectedGizmoMode.Value);
                SetPreviewState(scene.GizmoSpace, SelectedGizmoSpace.Value);
            }
            else
            {
                SetPreviewState(scene.GizmoTarget, null);
                SetPreviewState(scene.GizmoTargets, null);
                SetPreviewState(scene.GizmoMode, GizmoMode.None);
            }
        }

        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    internal void Set3DLightSelection(Scene3D scene, Light3D light)
    {
        if (_active3DScene is not null && !ReferenceEquals(_active3DScene, scene))
        {
            SetPreviewState(_active3DScene.GizmoTarget, null);
            SetPreviewState(_active3DScene.GizmoTargets, null);
            SetPreviewState(_active3DScene.GizmoLight, null);
            SetPreviewState(_active3DScene.GizmoMode, GizmoMode.None);
        }

        _active3DScene = scene;
        _selected3DObjects.Clear();
        _primarySelected3DObject = null;
        _selected3DLight = light;

        SetPreviewState(scene.GizmoTarget, null);
        SetPreviewState(scene.GizmoTargets, null);
        SetPreviewState(scene.GizmoLight, light.Id.Value);
        SetPreviewState(scene.GizmoMode, ActiveGizmoMode);
        SetPreviewState(scene.GizmoSpace, SelectedGizmoSpace.Value);
        UpdateProjectionState(scene);
        UpdateSelectionState();
    }

    public void Clear3DSelection()
    {
        Set3DSelection(_active3DScene, []);
    }

    // Runs after each history change, not while an edit is made: moving an item takes it out and puts it back in one edit.
    internal void DropDeleted3DSelection()
    {
        if (Scene is null)
            return;

        if (_active3DScene is not null && !IsInProject(_active3DScene))
        {
            SetActive3DScene(null);
            return;
        }

        if (_selected3DLight is not null && !IsInProject(_selected3DLight))
        {
            Clear3DSelection();
            return;
        }

        if (_selected3DObjects.Count == 0)
            return;

        var remaining = new List<Object3D>(_selected3DObjects.Count);
        foreach (Object3D obj in _selected3DObjects)
        {
            if (IsInProject(obj))
                remaining.Add(obj);
        }

        if (remaining.Count != _selected3DObjects.Count)
            Set3DSelection(_active3DScene, remaining, _primarySelected3DObject);
    }

    private static bool IsInProject(IHierarchical item)
        => item.FindHierarchicalParent<Scene>() is not null;

    private void UpdateSelectionState()
    {
        ResetGizmoHudSession();
        Light3D? light = _selected3DLight;
        int count = _selected3DObjects.Count + (light is not null ? 1 : 0);
        Selected3DObjectCount.Value = count;
        HasSelected3DObject.Value = count > 0;
        if (count == 0)
        {
            Selected3DObjectLabel.Value = "";
        }
        else if (count == 1 && light is not null)
        {
            Selected3DObjectLabel.Value = string.IsNullOrWhiteSpace(light.Name.Value)
                ? light.GetType().Name
                : light.Name.Value;
        }
        else if (count == 1)
        {
            Object3D obj = _selected3DObjects[0];
            Selected3DObjectLabel.Value = string.IsNullOrWhiteSpace(obj.Name.Value)
                ? obj.GetType().Name
                : obj.Name.Value;
        }
        else
        {
            Selected3DObjectLabel.Value = string.Format(Strings.Viewport3D_SelectedObjectsCount, count);
        }

        RefreshGizmoHud();
        _editViewModel.On3DSelectionChanged(this);
    }

    private void UpdateProjectionState(Scene3D? scene)
    {
        bool isOverride = scene?.PreviewCameraOverride.Value is not null;
        bool isOrtho = isOverride || scene?.Camera.Value is OrthographicCamera;
        IsOrthographicPreview.Value = isOverride;
        if (isOverride && _activeOrthoPreset is { } preset)
        {
            Viewport3DProjectionLabel.Value = GetPresetLabel(preset);
        }
        else
        {
            Viewport3DProjectionLabel.Value = isOrtho
                ? Strings.Viewport3D_Orthographic
                : Strings.Viewport3D_Perspective;
        }
    }

    private static string GetPresetLabel(Viewport3DViewPreset preset) => preset switch
    {
        Viewport3DViewPreset.Front => Strings.Viewport3D_ViewFront,
        Viewport3DViewPreset.Back => Strings.Viewport3D_ViewBack,
        Viewport3DViewPreset.Right => Strings.Viewport3D_ViewRight,
        Viewport3DViewPreset.Left => Strings.Viewport3D_ViewLeft,
        Viewport3DViewPreset.Top => Strings.Viewport3D_ViewTop,
        Viewport3DViewPreset.Bottom => Strings.Viewport3D_ViewBottom,
        _ => Strings.Viewport3D_Orthographic,
    };

    internal void RefreshGizmoHud(Vector3? overrideValues = null)
    {
        GizmoMode mode = ActiveGizmoMode;
        Light3D? light = _selected3DLight;
        GizmoHudUnit.Value = light is not null
            ? ""
            : mode switch
            {
                GizmoMode.Rotate => "°",
                GizmoMode.Scale => "×",
                _ => "",
            };
        GizmoHudSteps.Value = mode switch
        {
            GizmoMode.Scale => (0.01f, 0.1f),
            GizmoMode.Rotate when light is not null => (0.01f, 0.1f),
            GizmoMode.Rotate => (1f, 15f),
            _ => (1f, 10f),
        };

        int count = _selected3DObjects.Count + (light is not null ? 1 : 0);
        if (count == 0)
        {
            IsGizmoHudRelative.Value = false;
            GizmoHudX.Value = 0f;
            GizmoHudY.Value = 0f;
            GizmoHudZ.Value = 0f;
            return;
        }

        if (overrideValues is { } live)
        {
            IsGizmoHudRelative.Value = count > 1 && mode is GizmoMode.Rotate or GizmoMode.Scale;
            GizmoHudX.Value = live.X;
            GizmoHudY.Value = live.Y;
            GizmoHudZ.Value = live.Z;
            return;
        }

        var context = new CompositionContext(CurrentFrame.Value);
        if (light is not null)
        {
            IsGizmoHudRelative.Value = false;
            Vector3 value = light switch
            {
                PointLight3D point => point.Position.Evaluate(context),
                SpotLight3D spot => mode == GizmoMode.Rotate
                    ? spot.Direction.Evaluate(context)
                    : spot.Position.Evaluate(context),
                DirectionalLight3D directional => directional.Direction.Evaluate(context),
                _ => Vector3.Zero,
            };
            GizmoHudX.Value = value.X;
            GizmoHudY.Value = value.Y;
            GizmoHudZ.Value = value.Z;
            return;
        }

        if (count == 1)
        {
            IsGizmoHudRelative.Value = false;
            Object3D obj = _selected3DObjects[0];
            Vector3 value = mode switch
            {
                GizmoMode.Rotate => obj.Rotation.Evaluate(context),
                GizmoMode.Scale => obj.Scale.Evaluate(context),
                _ => obj.Position.Evaluate(context),
            };
            GizmoHudX.Value = value.X;
            GizmoHudY.Value = value.Y;
            GizmoHudZ.Value = value.Z;
        }
        else
        {
            if (mode == GizmoMode.Translate)
            {
                IsGizmoHudRelative.Value = false;
                Vector3 pivot = ComputeCurrentPivotFallback(context);
                GizmoHudX.Value = pivot.X;
                GizmoHudY.Value = pivot.Y;
                GizmoHudZ.Value = pivot.Z;
            }
            else if (mode == GizmoMode.Rotate)
            {
                IsGizmoHudRelative.Value = true;
                GizmoHudX.Value = 0f;
                GizmoHudY.Value = 0f;
                GizmoHudZ.Value = 0f;
            }
            else
            {
                IsGizmoHudRelative.Value = true;
                GizmoHudX.Value = 1f;
                GizmoHudY.Value = 1f;
                GizmoHudZ.Value = 1f;
            }
        }
    }

    private Vector3 ComputeCurrentPivotFallback(CompositionContext context)
    {
        if (_active3DScene is not null)
        {
            if (TryGetRenderSelectionContext(_active3DScene, _selected3DObjects, context, out RenderSelectionSnapshot snapshot))
            {
                return snapshot.Pivot;
            }

            return BuildFallbackSelectionSnapshot(_active3DScene, context).Pivot;
        }

        Vector3 sum = Vector3.Zero;
        foreach (Object3D obj in _selected3DObjects)
            sum += obj.Position.Evaluate(context);
        return _selected3DObjects.Count > 0 ? sum / _selected3DObjects.Count : Vector3.Zero;
    }

    private void ResetGizmoHudSession()
    {
        _gizmoHudSession = null;
        _gizmoHudSessionMutated = false;
    }

    public bool PreviewGizmoHudValues(float x, float y, float z, Func<IHierarchical, bool>? refusesEdit = null)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            return false;

        if (_active3DScene is not { } scene || Scene is null)
            return false;

        GizmoMode mode = ActiveGizmoMode;
        GizmoSpace space = SelectedGizmoSpace.Value;
        var input = new Vector3(x, y, z);
        if (_selected3DLight is { } light)
        {
            if (refusesEdit?.Invoke(scene) == true
                || refusesEdit?.Invoke(light) == true
                || !IsScene3DEditable(scene)
                || !IsEditable(light))
            {
                return false;
            }

            if (_gizmoHudSession is null
                || !ReferenceEquals(_gizmoHudSession.Scene, scene)
                || _gizmoHudSession.Mode != mode
                || _gizmoHudSession.Space != space
                || !_gizmoHudSession.IsSingleObject)
            {
                _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, null, [], IsSingleObject: true);
                _gizmoHudSessionMutated = false;
            }

            IExpressionProperty<Vector3>? property = light switch
            {
                PointLight3D point => point.Position,
                SpotLight3D spot => mode == GizmoMode.Rotate ? spot.Direction : spot.Position,
                DirectionalLight3D directional => directional.Direction,
                _ => null,
            };
            if (property is null)
                return false;
            if (PropertyLinks.FindEdited(property) is not IProperty<Vector3> editedProperty
                || RefusesFollowedEdit(editedProperty, refusesEdit))
            {
                return false;
            }

            if (mode == GizmoMode.Rotate && input.LengthSquared() < 1e-12f)
            {
                RefreshGizmoHud();
                return false;
            }

            var lightContext = new CompositionContext(CurrentFrame.Value);
            Vector3 current = property.Evaluate(lightContext);
            Vector3 delta = input - current;
            if (delta.LengthSquared() < 1e-10f)
                return false;

            bool applied = ApplyVector3Delta(property, delta, current);
            if (applied)
                _gizmoHudSessionMutated = true;
            return applied;
        }

        if (_selected3DObjects.Count == 0)
            return false;

        if (refusesEdit?.Invoke(scene) == true || !IsScene3DEditable(scene))
            return false;

        var context = new CompositionContext(CurrentFrame.Value);
        if (_selected3DObjects.Count == 1)
        {
            Object3D obj = _selected3DObjects[0];
            if (_gizmoHudSession is null
                || !ReferenceEquals(_gizmoHudSession.Scene, scene)
                || _gizmoHudSession.Mode != mode
                || _gizmoHudSession.Space != space
                || !_gizmoHudSession.IsSingleObject)
            {
                _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, null, [], IsSingleObject: true);
                _gizmoHudSessionMutated = false;
            }

            IExpressionProperty<Vector3> prop = mode switch
            {
                GizmoMode.Rotate => obj.Rotation,
                GizmoMode.Scale => obj.Scale,
                _ => obj.Position,
            };
            if (PropertyLinks.FindEdited(prop) is not IProperty<Vector3> editedProp
                || RefusesFollowedEdit(editedProp, refusesEdit))
            {
                return false;
            }

            if (mode == GizmoMode.Scale)
            {
                input = new Vector3(
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.X),
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Y),
                    MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Z));
            }

            Vector3 current = prop.Evaluate(context);
            Vector3 delta = input - current;
            if (delta.LengthSquared() < 1e-10f)
                return false;

            bool applied = ApplyVector3Delta(prop, delta, current);
            if (applied)
                _gizmoHudSessionMutated = true;
            return applied;
        }

        // Multi-select batch transform around shared pivot, evaluated cumulatively from the session start snapshot.
        if (_gizmoHudSession is null
            || !ReferenceEquals(_gizmoHudSession.Scene, scene)
            || _gizmoHudSession.Mode != mode
            || _gizmoHudSession.Space != space
            || _gizmoHudSession.IsSingleObject
            || _gizmoHudSession.MultiSnapshot is null)
        {
            if (!TryGetRenderSelectionContext(scene, _selected3DObjects, context, out RenderSelectionSnapshot snapshot))
            {
                snapshot = BuildFallbackSelectionSnapshot(scene, context);
            }

            if (snapshot.Items.Count == 0)
                return false;

            var starts = new List<(SelectionTransformItem Item, Vector3 StartPos, Vector3 StartRot, Vector3 StartScale)>(snapshot.Items.Count);
            foreach (SelectionTransformItem item in snapshot.Items)
            {
                starts.Add((
                    item,
                    item.Object.Position.Evaluate(context),
                    item.Object.Rotation.Evaluate(context),
                    item.Object.Scale.Evaluate(context)));
            }

            _gizmoHudSession = new GizmoHudEditSession(scene, mode, space, snapshot, starts, IsSingleObject: false);
            _gizmoHudSessionMutated = false;
        }

        RenderSelectionSnapshot sessionSnapshot = _gizmoHudSession.MultiSnapshot!;
        var written = new HashSet<IProperty>(ReferenceEqualityComparer.Instance);
        bool changed = false;
        if (mode == GizmoMode.Translate)
        {
            Vector3 worldDelta = input - sessionSnapshot.Pivot;
            foreach ((SelectionTransformItem item, Vector3 startPos, _, _) in _gizmoHudSession.Targets)
            {
                Vector3 desiredPos = startPos + Vector3.TransformNormal(worldDelta, item.InvParentWorldMatrix);
                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;
            }
        }
        else if (mode == GizmoMode.Rotate)
        {
            Quaternion deltaLocal = Viewport3DTransformMath.EulerDegreesToQuaternion(input);
            Quaternion worldDelta = space == GizmoSpace.Local
                ? Quaternion.Normalize(
                    Quaternion.Concatenate(
                        Quaternion.Concatenate(Quaternion.Inverse(sessionSnapshot.GizmoOrientation), deltaLocal),
                        sessionSnapshot.GizmoOrientation))
                : deltaLocal;

            foreach ((SelectionTransformItem item, Vector3 startPos, Vector3 startRot, _) in _gizmoHudSession.Targets)
            {
                Vector3 currentRot = item.Object.Rotation.Evaluate(context);
                (Vector3 desiredPos, Vector3 desiredRot) = Viewport3DTransformMath.ApplyWorldRotationAroundPivot(
                    startPos,
                    currentRot,
                    item.WorldPosition,
                    item.WorldOrientation,
                    item.InvParentWorldMatrix,
                    item.InvParentWorldRotation,
                    sessionSnapshot.Pivot,
                    worldDelta);

                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;

                Vector3 rotDelta = desiredRot - currentRot;
                if (ApplyEditedVector3Delta(item.Object.Rotation, rotDelta, currentRot, written, refusesEdit))
                    changed = true;
            }
        }
        else if (mode == GizmoMode.Scale)
        {
            Vector3 multiplier = new(
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.X),
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Y),
                MathF.Max(Viewport3DTransformMath.MinScaleComponent, input.Z));

            foreach ((SelectionTransformItem item, Vector3 startPos, _, Vector3 startScale) in _gizmoHudSession.Targets)
            {
                (Vector3 desiredPos, Vector3 desiredScale) = Viewport3DTransformMath.ApplyScaleAroundPivot(
                    startPos,
                    startScale,
                    item.WorldPosition,
                    item.InvParentWorldMatrix,
                    sessionSnapshot.Pivot,
                    sessionSnapshot.GizmoOrientation,
                    multiplier,
                    scalePivotOffset: true);

                Vector3 currentPos = item.Object.Position.Evaluate(context);
                Vector3 posDelta = desiredPos - currentPos;
                if (ApplyEditedVector3Delta(item.Object.Position, posDelta, currentPos, written, refusesEdit))
                    changed = true;

                Vector3 currentScale = item.Object.Scale.Evaluate(context);
                Vector3 scaleDelta = desiredScale - currentScale;
                if (ApplyEditedVector3Delta(item.Object.Scale, scaleDelta, currentScale, written, refusesEdit))
                    changed = true;
            }
        }

        if (changed)
            _gizmoHudSessionMutated = true;

        return changed;
    }

    public bool ConfirmGizmoHudValues(float x, float y, float z, Func<IHierarchical, bool>? refusesEdit = null)
    {
        PreviewGizmoHudValues(x, y, z, refusesEdit);
        bool committed = _gizmoHudSessionMutated;
        ResetGizmoHudSession();
        if (committed)
        {
            EditViewModel.HistoryManager.Commit(CommandNames.TransformElement);
        }
