using System.Text.Json;
using Beutl.Agents;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Services;
using Beutl.RemoteControl;
using SkiaSharp;

namespace Beutl.Services;

// The desktop's Agent tab hosts as the thread write methods reach them.
internal interface IRemoteAgentHosts
{
    // Runs action on the UI thread with the Agent tab host of the window that has the project loaded, and an open editor of
    // the project if it has one. Without a project, or with one no window has loaded while requireLoaded is false, it runs
    // with the current window's host and no editor. Throws ProjectNotOpen when requireLoaded and no window has the project.
    Task<T> RunWithAgentHostAsync<T>(string? projectFile, bool requireLoaded,
        Func<IAgentWorkspaceHost, IEditorContext?, Task<T>> action, CancellationToken cancellationToken);
}

// The thread write methods (#5540): providers, new threads, messages, answers to an agent's permission requests and
// questions, and stopping turns. A turn a phone starts goes through the project's Agent tab sessions, so it runs as one sent
// from a tab; an answer goes to the runtime, where the first answer wins, whether a phone or the desktop gives it.
internal sealed class RemoteThreadActions(IRemoteAgentHosts hosts, RemoteProjectCatalog catalog)
{
    public Task<RemoteAgentProviders> ProvidersAsync(CancellationToken cancellationToken)
        => hosts.RunWithAgentHostAsync(null, false, async (host, _) =>
        {
            var providers = await Task.WhenAll(host.GetProviders().Select(async provider =>
            {
                var probe = await host.Runtime.ProbeProviderAsync(provider, cancellationToken);
                var models = await host.Runtime.GetKnownModelsAsync(provider, cancellationToken);
                return new RemoteAgentProvider(provider.Id, provider.DisplayName, probe.ExecutablePath is not null,
                    [.. models.Select(model => new RemoteAgentModel(model.Id, model.DisplayName, model.ReasoningEfforts,
                        model.DefaultReasoningEffort, model.IsProviderDefault))]);
            }));
            return new RemoteAgentProviders(providers,
                string.IsNullOrEmpty(host.DefaultProviderId) ? null : host.DefaultProviderId, ToRemote(host.DefaultPermissionMode));
        }, cancellationToken);

    public async Task<RemoteThreadCreated> CreateAsync(RemoteThreadCreateParams parameters, CancellationToken cancellationToken)
    {
        string file = await catalog.GetFileAsync(parameters.ProjectId, cancellationToken).ConfigureAwait(false);
        var thread = await hosts.RunWithAgentHostAsync(file, false, (host, _) =>
            AgentThreadRemoteControl.CreateThreadAsync(host, file, FindProvider(host, parameters.ProviderId), parameters.Model,
                parameters.ReasoningEffort, parameters.PermissionMode is { } mode ? ToAgent(mode) : null, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        return new RemoteThreadCreated(thread.Id.ToString("D"));
    }

    public async Task<RemoteThreadSent> SendAsync(RemoteSession session, RemoteThreadSendParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.Frame is not null && !session.Supports(RemoteThreadWriteMethods.FrameCapability))
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated,
                "threads/send needs the \"threads.frame\" capability for a frame attachment.");
        if (parameters.Files is { Count: > 0 } && !session.Supports(RemoteThreadWriteMethods.FilesCapability))
            throw new RemoteRpcException(RemoteErrorCodes.CapabilityNotNegotiated,
                "threads/send needs the \"threads.files\" capability for file attachments.");
        if (parameters.Files is { Count: > 4 })
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "At most four files can be attached.");
        if (string.IsNullOrWhiteSpace(parameters.Text))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "text is empty.");
        byte[]? frameImage = null;
        if (parameters.Frame is { } frame)
        {
            if (!double.IsFinite(frame.Time) || frame.Time < 0)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.time must be a non-negative number.");
            if (string.IsNullOrWhiteSpace(frame.Jpeg))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg is empty.");
            if (frame.Jpeg.Length > ((RemoteThreadWriteMethods.MaxFrameJpegBytes + 2) / 3) * 4)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg has an unsupported size.");
            try
            {
                frameImage = Convert.FromBase64String(frame.Jpeg);
            }
            catch (FormatException)
            {
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg is not base64.");
            }
            if (frameImage.Length is 0 or > RemoteThreadWriteMethods.MaxFrameJpegBytes)
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg has an unsupported size.");
            if (!IsReadableJpeg(frameImage))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "frame.jpeg is not a readable JPEG image.");
            if (frame.Rectangle is { } rectangle
                && (!double.IsFinite(rectangle.X) || !double.IsFinite(rectangle.Y)
                    || !double.IsFinite(rectangle.Width) || !double.IsFinite(rectangle.Height)
                    || rectangle.X < 0 || rectangle.Y < 0 || rectangle.Width <= 0 || rectangle.Height <= 0))
                throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                    "frame.rectangle must be a positive rectangle in scene coordinates.");
        }
        var (file, thread) = await catalog.FindThreadAsync(parameters.ProjectId, parameters.ThreadId, cancellationToken).ConfigureAwait(false);
        string projectRoot = Path.GetDirectoryName(Path.GetFullPath(file))
            ?? throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The project file has no directory.");
        List<AgentUserAttachment> materialAttachments = [];
        if (parameters.Files is { Count: > 0 } files)
        {
            foreach (RemoteThreadFileAttachment attachment in files)
            {
                if (attachment is null || string.IsNullOrWhiteSpace(attachment.Path) || string.IsNullOrWhiteSpace(attachment.Name)
                    || string.IsNullOrWhiteSpace(attachment.MediaType))
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "A file attachment is not valid.");
                string path = Path.GetFullPath(attachment.Path);
                if (!IsProjectMaterialPath(projectRoot, path))
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                        "A file attachment must be an imported project material.");
                if (!File.Exists(path))
                    throw new RemoteRpcException(RemoteErrorCodes.InvalidParams,
                        "An attached file is missing from the project.");
                materialAttachments.Add(new AgentUserAttachment(path, attachment.Name, attachment.MediaType,
                    "Project material", MediaFileMatcher.IsImage(path)));
            }
        }
        Guid? turnId = await hosts.RunWithAgentHostAsync(file, true, async (host, editor) =>
        {
            AgentAttachedFile? saved = null;
            bool submitted = false;
            try
            {
                AgentUserAttachment[] attachments = [];
                if (parameters.Frame is { } frame)
                {
                    saved = await host.SaveFrameImageAsync(frameImage!, cancellationToken);
                    string label = FormattableString.Invariant($"Frame {frame.Time:0.##} s");
                    string detail = frame.Rectangle is { } rectangle
                        ? FormattableString.Invariant(
                            $"Rectangle x={rectangle.X:0.#}, y={rectangle.Y:0.#}, width={rectangle.Width:0.#}, height={rectangle.Height:0.#} (scene px)")
                        : "Full frame";
                    attachments = [new AgentUserAttachment(saved.Path, label, saved.MediaType, detail, IsImage: true)];
                }
                if (materialAttachments.Count > 0)
                    attachments = [.. attachments, .. materialAttachments];
                Guid? result = await AgentThreadRemoteControl.SendAsync(host, file, thread, FindProvider(host, thread.ProviderId),
                    parameters.Text, editor, cancellationToken, attachments);
                submitted = true;
                return result;
            }
            catch (InvalidOperationException ex)
            {
                throw new RemoteRpcException(RemoteErrorCodes.ThreadBusy, ex.Message);
            }
            finally
            {
                if (!submitted && saved is not null)
                    host.DeleteUnsentAttachment(saved.Path);
            }
        }, cancellationToken).ConfigureAwait(false);
        return new RemoteThreadSent(turnId?.ToString("D"), IsQueued: turnId is null);
    }

    private static bool IsReadableJpeg(byte[] bytes)
    {
        try
        {
            using var header = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(header);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Jpeg)
                return false;
            ImageDecodeValidator.Validate(codec.Info);
            using var imageStream = new MemoryStream(bytes, writable: false);
            using var bitmap = SKBitmap.Decode(imageStream);
            return bitmap is { Width: > 0, Height: > 0 };
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

