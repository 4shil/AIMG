using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.HtmlClipProperties.ViewModels;
using Beutl.Editor.Components.PropertyEditors.LutLibrary;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.ViewModels;
using Beutl.Editor.Components.SceneSettingsTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.PropertyEditors.Views;

public sealed partial class PropertyEditorMenu : UserControl
{
    private IDisposable? _componentSubscription;
    private IDisposable? _linkFailureSubscription;
    private IDisposable? _fieldSubscription;
    private ExpressionEditorFlyout? _expressionFlyout;
    private int _deinterlaceProbeVersion;
    private bool _menuInitialized;
    private readonly string _sceneInputGroupName = $"sceneInput-{Guid.NewGuid():N}";

    // Menu items constructed lazily on first Menu_Opening so creating property rows does not build 35+ flyout items.
    private FAMenuFlyoutItem? resetItem;
    // These four are only in the menu of a field.
    private FAMenuFlyoutItem? startMovementItem;
    private FAMenuFlyoutItem? hostCommandItem;
    private FAMenuFlyoutSeparator? allPropertiesSeparator;
    private FAMenuFlyoutItem? allPropertiesItem;
    private FAMenuFlyoutItem? matchOtherElementsItem;
    private FAMenuFlyoutItem? separateComponentsItem;
    private FAMenuFlyoutItem? unseparateComponentsItem;
    private FAMenuFlyoutItem? editAnimationItem;
    private FAMenuFlyoutItem? editInlineAnimationItem;
    private FAMenuFlyoutItem? removeAnimationItem;
    private FAMenuFlyoutSeparator? lutFoldersSeparator;
    private FAMenuFlyoutSubItem? lutFoldersMenu;
    private FAToggleMenuFlyoutItem? toggleLivePreview;
    private FAToggleMenuFlyoutItem? uniformEditorToggle;
    private FAMenuFlyoutSubItem? transferInterpretationMenu;
    private FAMenuFlyoutSubItem? deinterlaceMenu;
    private FAMenuFlyoutItem? deinterlaceStatusItem;
    private FAMenuFlyoutSubItem? deinterlaceFieldOrderMenu;
    private FAMenuFlyoutSubItem? deinterlaceMethodMenu;
    private FAMenuFlyoutSubItem? deinterlaceFrameRateMenu;
    private FAMenuFlyoutSeparator? expressionSeparator;
    private FAMenuFlyoutItem? editExpressionItem;
    private FAMenuFlyoutItem? removeExpressionItem;
    private FAMenuFlyoutItem? linkToAnotherPropertyItem;
    private FAMenuFlyoutSubItem? linkToSceneInputMenu;
    private FAMenuFlyoutItem? unlinkSceneInputItem;
    private FAMenuFlyoutSeparator? sceneInputSeparator;
    private FAMenuFlyoutItem? showConnectedPropertiesItem;
    private FAMenuFlyoutItem? renameSceneInputItem;
    private FAMenuFlyoutItem? deleteSceneInputItem;
    private FAMenuFlyoutSeparator? htmlVariableSeparator;
    private FAMenuFlyoutItem? renameHtmlVariableItem;
    private FAMenuFlyoutItem? deleteHtmlVariableItem;
    private FAMenuFlyoutSeparator? markerSeparator;
    private FAMenuFlyoutItem? addMarkerItem;
    private FAMenuFlyoutSeparator? copyPropertyPathSeparator;
    private FAMenuFlyoutItem? copyPropertyPathItem;
    private FAMenuFlyoutItem? copyGetPropertyCodeItem;
    private FAMenuFlyoutSubItem? copyPropertyPathSubItem;
    private FAMenuFlyoutSubItem? copyGetPropertyCodeSubItem;

    internal bool EditComponentsInFlyout { get; init; }

    // In a field of the element panel. The button is a diamond that adds and removes keyframes, there while it has
    // something to say or can start a movement, and the menu opens with a right click anywhere on the field.
    internal bool IsField
    {
        get;
        init
        {
            field = value;
            // Tab goes from value to value.
            menuButton.IsTabStop = !value;
            symbolIcon.Classes.Set("field", value);
            Margin = value ? new Avalonia.Thickness(-7, 0, 5, 0) : new Avalonia.Thickness(0, 0, 4, 0);
            // The field itself says that the elements it stands for hold different values.
            valueDifferenceBadge.Opacity = value ? 0 : 1;
        }
    }

    // Whether a field shows the diamond while its value does not move, as those of numbers do.
    internal bool ShowsAtRest { get; init; }

    // Opens the menu with a right click anywhere on field, which holds this menu's button. A text being edited keeps the
    // menu of its text box, which a right press on any other field must not start to edit.
    internal void OpenFrom(Control field)
    {
        field.ContextFlyout = MenuFlyout;
        field.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (e.GetCurrentPoint(field).Properties.IsRightButtonPressed && !field.IsKeyboardFocusWithin)
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    public PropertyEditorMenu()
    {
        InitializeComponent();
        Bind(ToolTip.TipProperty, this.GetObservable(DataContextProperty)
            .Select(v => v is PropertyEditorViewModel viewModel
                ? ObserveTipState(viewModel)
                : Observable.ReturnThenNever<string?>(null))
            .Switch()
            .CombineLatest(_markerTip, JoinTips));
    }

    // The editor of the row's own property: the one the menu's DataContext belongs to, or the row's own when the row
    // shows another property's editor.
    private static PropertyEditorViewModel RowEditor(PropertyEditorViewModel model) => model.LinkedFrom ?? model;

    private IObservable<string?> ObserveTipState(PropertyEditorViewModel viewModel)
        => IsField ? ObserveFieldTip(viewModel) : ObserveRowTip(viewModel);

    // Says what a click does: the menu is a right click away on every field, so the tip leaves that out.
    private static IObservable<string?> ObserveFieldTip(PropertyEditorViewModel viewModel)
        => viewModel.IsAtKeyFrame.CombineLatest(viewModel.HasAnimation, ObserveExpressionState(viewModel),
            (atKeyFrame, hasAnimation, expression) => hasAnimation || expression is null
                ? atKeyFrame ? CommandNames.RemoveKeyFrame : CommandNames.InsertKeyFrame
                : expression);

    private static IObservable<string?> ObserveRowTip(PropertyEditorViewModel viewModel)
        => viewModel.HasAnimation.CombineLatest(ObserveExpressionState(viewModel), (hasAnimation, expression) =>
        {
            if (!hasAnimation && expression is null) return null;

            string tip = $"- {MessageStrings.RightClickToShowMenu}";
            if (hasAnimation) tip += $"\n- {MessageStrings.AnimationIsEnabled}";
            if (expression is not null) tip += $"\n- {expression}";
            return tip;
        });

    // What the property's expression does: it follows another property, or it is any other expression. An editor that takes
    // the place of the property's own edits the followed property itself; the own one asks where the links end.
    private static IObservable<string?> ObserveExpressionState(PropertyEditorViewModel viewModel)
    {
        if (viewModel.LinkedFrom is not null)
            return DescribeLink(viewModel.EngineProperties.FirstOrDefault());

        return viewModel.HasExpression
            .CombineLatest(viewModel.HasLink, (hasExpression, hasLink) => (hasExpression, hasLink))
            .Select(state => state.hasLink && viewModel.EngineProperties.FirstOrDefault() is { } property
                ? PropertyLinks.ObserveEdited(property).Select(DescribeLink).Switch()
                : Observable.ReturnThenNever(state.hasExpression ? MessageStrings.ExpressionIsSet : null))
            .Switch();
    }

    // The properties that a row joins follow those of one object, so the first says what they follow.
    private static IObservable<string?> DescribeLink(IProperty? followed)
    {
        if (followed is null) return Observable.ReturnThenNever<string?>(MessageStrings.LinkedPropertyNotInScene);

        if (SceneInput.Find(followed) is { } input)
        {
            return input.Name.GetObservable()
                .Select(name => string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToSceneInput, name));
        }

        string property = Property.GetLocalizedName(followed);
        return ToolTabHeaderHelper
            .ObserveElementLabel((followed.GetOwnerObject() as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true))
            .Select(label => string.Format(CultureInfo.CurrentCulture, MessageStrings.LinkedToProperty,
                property, string.IsNullOrWhiteSpace(label) ? Strings.Element : label));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _deinterlaceProbeVersion++;

        _componentSubscription?.Dispose();
        _componentSubscription = null;
        _linkFailureSubscription?.Dispose();
        _linkFailureSubscription = null;

        if (_menuInitialized)
        {
            SyncMenuForDataContext();
        }

        if (DataContext is PropertyEditorViewModel model)
        {
            PropertyEditorViewModel own = RowEditor(model);
            if (own.GetService<IPropertyLinkSelection>() is { } linkSelection)
            {
                _linkFailureSubscription = linkSelection.Failure
                    .Where(failure => failure.Source.Matches(own))
                    .Subscribe(failure => ShowLinkFailure(own, failure.Error));
                model.Own(_linkFailureSubscription);
            }

            SubscribeMarkers(model);
            FollowFieldState(model);
        }
        else
        {
            SubscribeMarkers(null);
            FollowFieldState(null);
        }
    }

    // A field whose value does not move and says nothing else has no button, unless it can start a movement here.
    private void FollowFieldState(PropertyEditorViewModel? model)
    {
        _fieldSubscription?.Dispose();
        _fieldSubscription = null;
        if (!IsField || model is null) return;

        bool animates = model.PropertyAdapter is IAnimatablePropertyAdapter;
        _fieldSubscription = model.HasAnimation
            .CombineLatest(model.HasExpression, model.IsLinked, _markerTip,
                (hasAnimation, hasExpression, linked, markers) => hasAnimation || hasExpression || linked || markers is not null)
            .Subscribe(says => IsVisible = says || (ShowsAtRest && animates));
        model.Own(_fieldSubscription);
    }

    private FAMenuFlyout MenuFlyout => (FAMenuFlyout)menuButton.ContextFlyout!;

    internal void EnsureMenuInitialized()
    {
        if (_menuInitialized) return;
        _menuInitialized = true;

        resetItem = new FAMenuFlyoutItem
        {
            Name = nameof(resetItem),
            Text = Strings.Reset,
            [!FAMenuFlyoutItem.CommandProperty] = new ReflectionBinding("Reset"),
            [!InputElement.IsEnabledProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("CanEdit.Value"),
                    new ReflectionBinding("CanReset")
                }
            }
        };

        matchOtherElementsItem = new FAMenuFlyoutItem
        {
            Name = nameof(matchOtherElementsItem),
            Text = Strings.MultipleElements_ApplyValueToAll,
            [!FAMenuFlyoutItem.CommandProperty] = new ReflectionBinding("MatchOtherElements"),
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEdit.Value"),
            [!Visual.IsVisibleProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("ValueDifference.Value") { Converter = ObjectConverters.IsNotNull },
                    new ReflectionBinding("CanMatchOtherElements")
                }
            }
        };

        separateComponentsItem = new FAMenuFlyoutItem
        {
            Name = nameof(separateComponentsItem),
            IsVisible = false,
            Text = Strings.SeparateComponents,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        separateComponentsItem.Click += SeparateComponents_Click;

        unseparateComponentsItem = new FAMenuFlyoutItem
        {
            Name = nameof(unseparateComponentsItem),
            IsVisible = false,
            Text = Strings.UnseparateComponents,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanUnseparateComponents.Value"),
            [!ToolTip.TipProperty] = new ReflectionBinding("UnseparateComponentsDescription")
        };
        ToolTip.SetShowOnDisabled(unseparateComponentsItem, true);
        unseparateComponentsItem.Click += UnseparateComponents_Click;

        editAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(editAnimationItem),
            Text = Strings.EditAnimation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editAnimationItem.Click += EditAnimation_Click;

        editInlineAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(editInlineAnimationItem),
            Text = Strings.EditAnimationInInlineView,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editInlineAnimationItem.Click += EditInlineAnimation_Click;

        removeAnimationItem = new FAMenuFlyoutItem
        {
            Name = nameof(removeAnimationItem),
            Text = CommandNames.DeleteAnimation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanRemoveAnimation.Value")
        };
        removeAnimationItem.Click += RemoveAnimation_Click;

        lutFoldersSeparator = new FAMenuFlyoutSeparator { Name = nameof(lutFoldersSeparator), IsVisible = false };
        lutFoldersMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(lutFoldersMenu),
            IsVisible = false,
            Text = Strings.LutLibraryFolders
        };

        toggleLivePreview = new FAToggleMenuFlyoutItem
        {
            Name = nameof(toggleLivePreview),
            IsVisible = false,
            Text = Strings.EnableLivePreview,
            [!FAToggleMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding("IsLivePreviewEnabled.Value") { Mode = BindingMode.TwoWay }
        };

        uniformEditorToggle = new FAToggleMenuFlyoutItem
        {
            Name = nameof(uniformEditorToggle),
            IsVisible = false,
            Text = IsField ? Strings.SameValueForAll : Strings.UniformValue,
            [!FAToggleMenuFlyoutItem.IsCheckedProperty] = new ReflectionBinding("IsUniformEditorEnabled.Value") { Mode = BindingMode.TwoWay }
        };

        expressionSeparator = new FAMenuFlyoutSeparator { Name = nameof(expressionSeparator), IsVisible = false };
        editExpressionItem = new FAMenuFlyoutItem
        {
            Name = nameof(editExpressionItem),
            IsVisible = false,
            Text = Strings.EditExpression,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        editExpressionItem.Click += EditExpression_Click;

        removeExpressionItem = new FAMenuFlyoutItem
        {
            Name = nameof(removeExpressionItem),
            IsVisible = false,
            Text = Strings.RemoveExpression,
            [!InputElement.IsEnabledProperty] = new MultiBinding
            {
                Converter = BoolConverters.And,
                Bindings =
                {
                    new ReflectionBinding("CanEditProperty.Value"),
                    new ReflectionBinding("HasExpression.Value")
                }
            }
        };
        removeExpressionItem.Click += RemoveExpression_Click;

        linkToAnotherPropertyItem = new FAMenuFlyoutItem
        {
            Name = nameof(linkToAnotherPropertyItem),
            IsVisible = false,
            Text = Strings.LinkToAnotherProperty,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        linkToAnotherPropertyItem.Click += LinkToAnotherProperty_Click;

        linkToSceneInputMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(linkToSceneInputMenu),
            IsVisible = false,
            Text = Strings.LinkToSceneInput,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };

        unlinkSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(unlinkSceneInputItem),
            IsVisible = false,
            Text = Strings.Unlink,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        unlinkSceneInputItem.Click += UnlinkSceneInput_Click;

        sceneInputSeparator = new FAMenuFlyoutSeparator { Name = nameof(sceneInputSeparator), IsVisible = false };
        showConnectedPropertiesItem = new FAMenuFlyoutItem
        {
            Name = nameof(showConnectedPropertiesItem),
            IsVisible = false,
            Text = Strings.ShowConnectedProperties
        };
        showConnectedPropertiesItem.Click += ShowConnectedProperties_Click;

        renameSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(renameSceneInputItem),
            IsVisible = false,
            Text = Strings.Rename
        };
        renameSceneInputItem.Click += RenameSceneInput_Click;

        deleteSceneInputItem = new FAMenuFlyoutItem
        {
            Name = nameof(deleteSceneInputItem),
            IsVisible = false,
            Text = Strings.Delete,
            IconSource = new FluentIconSource { Icon = Icon.Delete }
        };
        deleteSceneInputItem.Click += DeleteSceneInput_Click;

        htmlVariableSeparator = new FAMenuFlyoutSeparator { Name = nameof(htmlVariableSeparator), IsVisible = false };
        renameHtmlVariableItem = new FAMenuFlyoutItem
        {
            Name = nameof(renameHtmlVariableItem),
            IsVisible = false,
            Text = Strings.Rename
        };
        renameHtmlVariableItem.Click += RenameHtmlVariable_Click;

        deleteHtmlVariableItem = new FAMenuFlyoutItem
        {
            Name = nameof(deleteHtmlVariableItem),
            IsVisible = false,
            Text = Strings.Delete,
            IconSource = new FluentIconSource { Icon = Icon.Delete }
        };
        deleteHtmlVariableItem.Click += DeleteHtmlVariable_Click;

        markerSeparator = new FAMenuFlyoutSeparator { Name = nameof(markerSeparator), IsVisible = false };
        addMarkerItem = new FAMenuFlyoutItem
        {
            Name = nameof(addMarkerItem),
            IsVisible = false,
            Text = Strings.AddMarker,
            IconSource = new FluentIconSource { Icon = Icon.Flag }
        };
        addMarkerItem.Click += AddMarker_Click;

        copyPropertyPathSeparator = new FAMenuFlyoutSeparator { Name = nameof(copyPropertyPathSeparator), IsVisible = false };
        copyPropertyPathItem = new FAMenuFlyoutItem
        {
            Name = nameof(copyPropertyPathItem),
            IsVisible = false,
            Text = Strings.CopyPropertyPath
        };
        copyPropertyPathItem.Click += CopyPropertyPath_Click;

        copyGetPropertyCodeItem = new FAMenuFlyoutItem
        {
            Name = nameof(copyGetPropertyCodeItem),
            IsVisible = false,
            Text = Strings.CopyGetPropertyCode
        };
        copyGetPropertyCodeItem.Click += CopyGetPropertyCode_Click;

        copyPropertyPathSubItem = new FAMenuFlyoutSubItem
        {
            Name = nameof(copyPropertyPathSubItem),
            IsVisible = false,
            Text = Strings.CopyPropertyPath
        };

        copyGetPropertyCodeSubItem = new FAMenuFlyoutSubItem
        {
            Name = nameof(copyGetPropertyCodeSubItem),
            IsVisible = false,
            Text = Strings.CopyGetPropertyCode
        };

        MenuFlyout.Items.Add(resetItem);
        MenuFlyout.Items.Add(matchOtherElementsItem);
        MenuFlyout.Items.Add(separateComponentsItem);
        MenuFlyout.Items.Add(unseparateComponentsItem);
        MenuFlyout.Items.Add(editAnimationItem);
        MenuFlyout.Items.Add(editInlineAnimationItem);
        MenuFlyout.Items.Add(removeAnimationItem);
        MenuFlyout.Items.Add(lutFoldersSeparator);
        MenuFlyout.Items.Add(lutFoldersMenu);
        MenuFlyout.Items.Add(toggleLivePreview);
        MenuFlyout.Items.Add(uniformEditorToggle);
        MenuFlyout.Items.Add(expressionSeparator);
        MenuFlyout.Items.Add(editExpressionItem);
        MenuFlyout.Items.Add(removeExpressionItem);
        MenuFlyout.Items.Add(linkToAnotherPropertyItem);
        MenuFlyout.Items.Add(linkToSceneInputMenu);
        MenuFlyout.Items.Add(unlinkSceneInputItem);
        MenuFlyout.Items.Add(sceneInputSeparator);
        MenuFlyout.Items.Add(showConnectedPropertiesItem);
        MenuFlyout.Items.Add(renameSceneInputItem);
        MenuFlyout.Items.Add(deleteSceneInputItem);
        MenuFlyout.Items.Add(htmlVariableSeparator);
        MenuFlyout.Items.Add(renameHtmlVariableItem);
        MenuFlyout.Items.Add(deleteHtmlVariableItem);
        MenuFlyout.Items.Add(markerSeparator);
        MenuFlyout.Items.Add(addMarkerItem);
        MenuFlyout.Items.Add(copyPropertyPathSeparator);
        MenuFlyout.Items.Add(copyPropertyPathItem);
        MenuFlyout.Items.Add(copyGetPropertyCodeItem);
        MenuFlyout.Items.Add(copyPropertyPathSubItem);
        MenuFlyout.Items.Add(copyGetPropertyCodeSubItem);
        if (IsField) ArrangeFieldMenu();

        SyncMenuForDataContext();
    }

    // The menu of a field starts with what sets its value in motion, as the field has no button of its own for a menu, and
    // ends with the reset and the way to every other property.
    private void ArrangeFieldMenu()
    {
        startMovementItem = new FAMenuFlyoutItem
        {
            Name = nameof(startMovementItem),
            Text = Strings.PropertyPanel_StartMovement,
            IconSource = new FluentIconSource { Icon = Icon.Diamond },
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEdit.Value")
        };
        startMovementItem.Click += (_, _) =>
        {
            if (DataContext is PropertyEditorViewModel { IsDisposed: false } model && model.GetService<IEditorClock>() is { } clock)
                model.StartAnimation(clock.CurrentTime.Value);
        };
        hostCommandItem = new FAMenuFlyoutItem { Name = nameof(hostCommandItem) };
        hostCommandItem.Click += (_, _) => (DataContext as PropertyEditorViewModel)?.HostCommand?.Run();
        resetItem!.IconSource = new FluentIconSource { Icon = Icon.ArrowReset };
        var resetSeparator = new FAMenuFlyoutSeparator();
        allPropertiesSeparator = new FAMenuFlyoutSeparator();
        allPropertiesItem = new FAMenuFlyoutItem
        {
            Name = nameof(allPropertiesItem),
            Text = Strings.PropertyPanel_ShowAllProperties
        };
        allPropertiesItem.Click += (_, _) =>
        {
            if ((DataContext as PropertyEditorViewModel)?.GetService<ElementPropertyTabViewModel>() is { } tab)
                tab.ShowsAllProperties.Value = true;
        };

        MenuFlyout.Items.Remove(resetItem);
        MenuFlyout.Items.Remove(matchOtherElementsItem!);
        MenuFlyout.Items.Insert(0, startMovementItem);
        MenuFlyout.Items.Insert(1, hostCommandItem);
        MenuFlyout.Items.Add(resetSeparator);
        MenuFlyout.Items.Add(resetItem);
        MenuFlyout.Items.Add(matchOtherElementsItem!);
        MenuFlyout.Items.Add(allPropertiesSeparator);
        MenuFlyout.Items.Add(allPropertiesItem);
    }

    // What the field menu offers now.
    private void RefreshFieldMenu()
    {
        if (startMovementItem is null) return;

        var model = DataContext as PropertyEditorViewModel;
        bool moves = model?.HasAnimation.Value == true;
        startMovementItem.IsVisible = editAnimationItem!.IsVisible && !moves;
        editAnimationItem.IsVisible &= moves;
        editInlineAnimationItem!.IsVisible &= moves;
        removeAnimationItem!.IsVisible &= moves;
        PropertyEditorHostCommand? command = model?.HostCommand is { } offered && offered.IsAvailable() ? offered : null;
        hostCommandItem!.IsVisible = command is not null;
        hostCommandItem.Text = command?.Text ?? "";
        hostCommandItem.IsEnabled = model?.CanEditProperty.Value == true;
        bool hasList = model?.GetService<ElementPropertyTabViewModel>() is not null;
        allPropertiesSeparator!.IsVisible = hasList;
        allPropertiesItem!.IsVisible = hasList;
    }

    internal FAMenuFlyoutItem? FindMenuItem(string name)
    {
        EnsureMenuInitialized();
        return MenuFlyout.Items.OfType<FAMenuFlyoutItem>().FirstOrDefault(i => i.Name == name);
    }

    private void EnsureVideoMenusInitialized()
    {
        if (transferInterpretationMenu is not null) return;

        FARadioMenuFlyoutItem TransferItem(VideoTransferInterpretation tag, string text)
        {
            var item = new FARadioMenuFlyoutItem
            {
                GroupName = "TransferInterpretation",
                Tag = tag,
                Text = text
            };
            item.Click += TransferInterpretation_Click;
            return item;
        }

        transferInterpretationMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(transferInterpretationMenu),
            IsVisible = false,
            Text = GraphicsStrings.SourceVideo_TransferInterpretation,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Auto, GraphicsStrings.VideoTransfer_Auto));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.QuickTime, GraphicsStrings.VideoTransfer_QuickTime));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Bt1886, GraphicsStrings.VideoTransfer_Bt1886));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Srgb, GraphicsStrings.VideoTransfer_Srgb));
        transferInterpretationMenu.Items.Add(TransferItem(VideoTransferInterpretation.Bt709Scene, GraphicsStrings.VideoTransfer_Bt709Scene));

        FARadioMenuFlyoutItem DeinterlaceItem(string groupName, object tag, string text)
        {
            var item = new FARadioMenuFlyoutItem
            {
                GroupName = groupName,
                Tag = tag,
                Text = text
            };
            item.Click += DeinterlaceOption_Click;
            return item;
        }

        deinterlaceStatusItem = new FAMenuFlyoutItem
        {
            Name = nameof(deinterlaceStatusItem),
            IsEnabled = false,
            IsVisible = false
        };

        deinterlaceFieldOrderMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceFieldOrderMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceFieldOrder
        };
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.Auto, GraphicsStrings.VideoDeinterlace_Auto));
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.TopFieldFirst, GraphicsStrings.VideoDeinterlace_TopFieldFirst));
        deinterlaceFieldOrderMenu.Items.Add(DeinterlaceItem("DeinterlaceFieldOrder", DeinterlaceFieldOrder.BottomFieldFirst, GraphicsStrings.VideoDeinterlace_BottomFieldFirst));

        deinterlaceMethodMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceMethodMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceMethod
        };
        deinterlaceMethodMenu.Items.Add(DeinterlaceItem("DeinterlaceMethod", DeinterlaceMethod.Bwdif, GraphicsStrings.VideoDeinterlace_Bwdif));
        deinterlaceMethodMenu.Items.Add(DeinterlaceItem("DeinterlaceMethod", DeinterlaceMethod.Yadif, GraphicsStrings.VideoDeinterlace_Yadif));

        deinterlaceFrameRateMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceFrameRateMenu),
            Text = GraphicsStrings.SourceVideo_DeinterlaceFrameRate
        };
        deinterlaceFrameRateMenu.Items.Add(DeinterlaceItem("DeinterlaceFrameRateMode", DeinterlaceFrameRateMode.Frame, GraphicsStrings.VideoDeinterlace_Frame));
        deinterlaceFrameRateMenu.Items.Add(DeinterlaceItem("DeinterlaceFrameRateMode", DeinterlaceFrameRateMode.Field, GraphicsStrings.VideoDeinterlace_Field));

        deinterlaceMenu = new FAMenuFlyoutSubItem
        {
            Name = nameof(deinterlaceMenu),
            IsVisible = false,
            Text = GraphicsStrings.SourceVideo_Deinterlace,
            [!InputElement.IsEnabledProperty] = new ReflectionBinding("CanEditProperty.Value")
        };
        deinterlaceMenu.Items.Add(deinterlaceStatusItem);
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.Off, GraphicsStrings.VideoDeinterlace_Off));
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.Auto, GraphicsStrings.VideoDeinterlace_Auto));
        deinterlaceMenu.Items.Add(DeinterlaceItem("DeinterlaceMode", DeinterlaceMode.On, GraphicsStrings.VideoDeinterlace_On));
        deinterlaceMenu.Items.Add(new FAMenuFlyoutSeparator());
        deinterlaceMenu.Items.Add(deinterlaceFieldOrderMenu);
        deinterlaceMenu.Items.Add(deinterlaceMethodMenu);
        deinterlaceMenu.Items.Add(deinterlaceFrameRateMenu);

        int insertIndex = MenuFlyout.Items.IndexOf(expressionSeparator!);
        MenuFlyout.Items.Insert(insertIndex, transferInterpretationMenu);
        MenuFlyout.Items.Insert(insertIndex + 1, deinterlaceMenu);
    }

    private void SyncMenuForDataContext()
