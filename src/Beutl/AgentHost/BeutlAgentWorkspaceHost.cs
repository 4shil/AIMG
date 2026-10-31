using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using Beutl.Agents;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.OutputTab;
using Beutl.Graphics;
using Beutl.Logging;
using Beutl.Pages;
using Beutl.ProjectSystem;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using AvaloniaBitmap = Avalonia.Media.Imaging.Bitmap;

namespace Beutl.AgentHost;

internal sealed partial class BeutlAgentWorkspaceHost(
    AgentRuntimeManager runtime, AgentHostEndpoint endpoint, AiAgentConfig config, string beutlHome,
    Func<SettingsDialogViewModel>? createDialog = null, IAgentNotificationSoundPlayer? soundPlayer = null) : IAgentWorkspaceHost
{
    private static readonly ILogger s_logger = Log.CreateLogger<BeutlAgentWorkspaceHost>();
    private readonly AgentAttachmentStore _attachmentStore = new(beutlHome);
    public AgentRuntimeManager Runtime => runtime;
    public AgentThreadSessionHub ThreadSessions { get; } = new(beutlHome, soundPlayer);
    public IProperty<bool> FollowLiveMcpEdits => config.FollowLiveMcpEdits;
    public string DefaultProviderId => config.DefaultRuntimeProviderId.Value?.Trim() ?? "";
    public string? DefaultModel => string.IsNullOrWhiteSpace(config.DefaultModel.Value) ? null : config.DefaultModel.Value.Trim();
    public string? DefaultReasoningEffort => string.IsNullOrWhiteSpace(config.DefaultReasoningEffort.Value)
        ? null : config.DefaultReasoningEffort.Value.Trim();
    public AgentPermissionMode DefaultPermissionMode => AgentRuntimeConfiguration.ParsePermissionMode(config.DefaultPermissionMode.Value);
    public bool SteerOnSend => config.SteerOnSend.Value;
    public AgentComposerSendKey ComposerSendKey => config.ComposerSendKey.Value;
    public bool SuggestNextMessage => config.SuggestNextMessage.Value;
    public bool EnableNotifications => config.EnableNotifications.Value;
    public bool EnableNotificationSound => config.EnableNotificationSound.Value;
    public IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => endpoint.RunningOutputs;

    // The optional skills the settings turn on now (AgentToolkitOptionalGroups), which the tab offers and its MCP server serves.
    private IReadOnlySet<string> OptionalSkillGroups => AgentToolkitOptionalGroups.FromConfig(config);

    // The settings an Agent tab reads while it runs; a change to any other setting needs no tab to react.
    private static readonly HashSet<string> s_runtimeSettings =
    [
        nameof(AiAgentConfig.DefaultRuntimeProviderId), nameof(AiAgentConfig.DefaultPermissionMode),
        nameof(AiAgentConfig.DefaultModel), nameof(AiAgentConfig.DefaultReasoningEffort), nameof(AiAgentConfig.SteerOnSend),
        nameof(AiAgentConfig.ComposerSendKey), nameof(AiAgentConfig.SuggestNextMessage), nameof(AiAgentConfig.EnableNotifications),
        nameof(AiAgentConfig.EnableNotificationSound), nameof(AiAgentConfig.ClaudeCodeExecutablePath),
        nameof(AiAgentConfig.CodexExecutablePath), nameof(AiAgentConfig.CustomRuntimeProvidersJson)
    ];
    private EventHandler<PropertyChangedEventArgs>? _runtimeSettingsChanged;

    public event EventHandler<PropertyChangedEventArgs>? RuntimeSettingsChanged
    {
        add
        {
            if (_runtimeSettingsChanged is null)
                config.PropertyChanged += OnConfigPropertyChanged;
            _runtimeSettingsChanged += value;
        }
        remove
        {
            _runtimeSettingsChanged -= value;
            if (_runtimeSettingsChanged is null)
                config.PropertyChanged -= OnConfigPropertyChanged;
        }
    }

    // A change without a setting's name, which has every Agent tab probe its providers again.
    public void RefreshProviders() => _runtimeSettingsChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    private void OnConfigPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is { } name && s_runtimeSettings.Contains(name))
            _runtimeSettingsChanged?.Invoke(this, args);
    }

    public event EventHandler? TurnHistoryChanged
    {
        add => endpoint.TurnHistory.HistoryChanged += value;
        remove => endpoint.TurnHistory.HistoryChanged -= value;
    }

    public IReadOnlyList<AgentProviderDescriptor> GetProviders()
    {
        try
        {
            return AgentRuntimeConfiguration.GetProviders(config,
                AgentRuntimeConfiguration.ReadCustomProviders(config.CustomRuntimeProvidersJson.Value));
        }
        catch (JsonException ex)
        {
            s_logger.LogWarning(ex, "Could not read custom agent runtime providers.");
            return AgentRuntimeConfiguration.GetProviders(config, []);
        }
    }

    public AgentTabViewModel? CreateWorkspace(IEditorContext editor)
    {
        if (editor is not EditViewModel { Scene: { } scene })
            return null;
        Project? project = scene.FindHierarchicalParent<Project>();
        Uri? uri = project?.Uri ?? scene.Uri;
        if (uri is not { IsFile: true })
            return null;

        string path = Path.GetFullPath(uri.LocalPath);
        if (project is not null)
        {
            runtime.SetProjectScenes(path, project.Items.OfType<Scene>()
                .Where(item => item.Uri is { IsFile: true })
                .Select(item => item.Uri!.LocalPath));
        }

        return new AgentTabViewModel(this, editor, path);
    }

    public async Task OpenAiAgentSettingsAsync(Window owner)
    {
        if (createDialog is null)
            return;

        await SettingsDialog.ShowAsync(owner, createDialog, static settings => settings.GoToAiAgentSettingsPage());
    }

    public async Task<AgentTurnSummary> RunTurnAsync(
        IEditorContext? editor, string projectPath, AgentProviderDescriptor provider, AgentTurnRequest request,
        AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        // Null when no editor of the project is open, as for a phone's turn in a project loaded in the background.
        var edit = (EditViewModel?)editor;
        AgentTurnRequest prepared = request;
        IReadOnlyList<McpServerSpec> servers = [];
        // An agent that goes on by itself does so in its open session, and is told nothing.
        if (!request.IsContinuation)
        {
            // Before the scene is looked at, which can change during a download.
            await runtime.PrepareAsync(isAskedFor: true, cancellationToken);
            prepared = await PrepareRequestAsync(edit, projectPath, request, cancellationToken);
            servers = await GetMcpServersAsync(request.ThreadId,
                message => callbacks.Timeline(new AgentErrorNotice(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, message,
                    AgentDiagnosticKind.McpUnavailable)),
                cancellationToken);
        }
        var turn = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (edit is not null)
                EnsureEditorAvailable(edit);
            return endpoint.TurnHistory.TryBegin(request.ThreadId, request.TurnId, edit?.HistoryManager, projectPath, edit);
        }, DispatcherPriority.Normal, cancellationToken) ?? throw new InvalidOperationException(AgentStrings.ThreadBusy);

        runtime.PredictsNextMessages = SuggestNextMessage;
        try
        {
            return await runtime.RunTurnAsync(projectPath, provider, prepared, servers, callbacks, cancellationToken);
        }
        finally
        {
            var (edited, scenes) = await Dispatcher.UIThread.InvokeAsync(() => (endpoint.TurnHistory.Finish(turn), turn.CaptureScenes()));
            int count = edited.Sum(edit => edit.Count);
            if (count > 0)
            {
                var entry = new AgentTurnHistoryRecorded(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, count,
                    turn.Changes.ToArray(), await DescribeEditsAsync(request.TurnId, edited, scenes));
                try
                {
                    await runtime.RecordTurnHistoryAsync(projectPath, entry);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "Could not save the agent turn's history count.");
                    callbacks.Timeline(new AgentErrorNotice(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                        AgentStrings.HistorySaveFailed));
                }
                callbacks.Timeline(entry);
            }
        }
    }

    public async Task<bool> SteerTurnAsync(
        IEditorContext? editor, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken)
    {
        var prepared = await PrepareRequestAsync((EditViewModel?)editor, projectPath, request, cancellationToken);
        return await runtime.SteerTurnAsync(prepared, cancellationToken);
    }

    private async Task<AgentTurnRequest> PrepareRequestAsync(
        EditViewModel? edit, string projectPath, AgentTurnRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<AgentAttachedFile> attachments =
            request.Attachments?.Select(attachment => new AgentAttachedFile(
                attachment.Path, attachment.MediaType, attachment.Label, attachment.Detail)).ToArray() ?? [];
        var context = await Dispatcher.UIThread.InvokeAsync(
            () => CaptureContext(edit, request.ThreadId, projectPath, request.IncludeSceneContext ?? true, attachments,
                request.Mentions),
            DispatcherPriority.Normal, cancellationToken);
        return request with
        {
            Context = context,
            BundledSkills = ResolveBundledSkills(request.Text, OptionalSkillGroups)
        };
    }

    public async Task<AgentThreadMetadata> CompactContextAsync(
        string projectPath, Guid threadId, AgentProviderDescriptor provider, AgentTurnCallbacks callbacks, CancellationToken cancellationToken)
    {
        var servers = await GetMcpServersAsync(threadId, null, cancellationToken);
        runtime.PredictsNextMessages = SuggestNextMessage;
        return await runtime.CompactContextAsync(projectPath, threadId, provider, servers, callbacks, cancellationToken);
    }

    public Task<AgentAttachedFile> SavePastedImageAsync(AvaloniaBitmap image, CancellationToken cancellationToken)
        => _attachmentStore.SavePastedImageAsync(image, cancellationToken);

    public Task<AgentAttachedFile> SavePastedTextAsync(string text, CancellationToken cancellationToken)
        => _attachmentStore.SavePastedTextAsync(text, cancellationToken);

    public Task<AgentAttachedFile> SaveFrameImageAsync(byte[] image, CancellationToken cancellationToken)
        => _attachmentStore.SaveAsync("frame-", ".jpg", "image/jpeg", stream => stream.Write(image), cancellationToken);

    public void MarkAttachmentsSent(IEnumerable<string> paths) => _attachmentStore.MarkSent(paths);

    public void DeleteUnsentAttachment(string path) => _attachmentStore.DeleteUnsent(path);

    public async Task<AgentAttachedFile> CaptureFrameAsync(IEditorContext editor, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var edit = (EditViewModel)editor;
        EnsureEditorAvailable(edit);
        // The frame that is drawn is the one at the playhead once the preview has paused.
        await edit.Player.Pause();
        double seconds = (edit.Player.CurrentFrame.Value - edit.Scene.Start.Value).ToSeconds();
        using var frame = await editor.GetRequiredService<IFullScaleFrameRenderer>().DrawFrameAtFullScale();
        var file = await _attachmentStore.SaveAsync("frame-", ".png", "image/png", stream =>
        {
            if (!frame.Save(stream, EncodedImageFormat.Png))
                throw new IOException(AgentStrings.FrameCaptureFailed);
