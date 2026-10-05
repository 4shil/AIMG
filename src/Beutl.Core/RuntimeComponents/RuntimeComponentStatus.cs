using System.Net;

namespace Beutl.RuntimeComponents;

/// <summary>What a <see cref="RuntimeComponentInstaller"/> is doing.</summary>
public enum RuntimeComponentState
{
    /// <summary>Nothing: the software is installed, or nothing has asked for it, or its installation was canceled.</summary>
    Idle,

    /// <summary>It is being installed.</summary>
    Installing,

    /// <summary>It is being removed.</summary>
    Uninstalling,

    /// <summary>The last attempt failed, and <see cref="RuntimeComponentStatus.Failure"/> says why.</summary>
    Failed,
}

/// <summary>The steps of an installation.</summary>
public enum RuntimeComponentInstallStage
{
    Preparing,
    Downloading,
    Verifying,
    Extracting,
    Finishing,
}

/// <summary>How far an installation has got.</summary>
/// <param name="Stage">What is being done.</param>
/// <param name="BytesDone">How much of the download has arrived.</param>
/// <param name="BytesTotal">The size of the download, or null when it is not known or nothing is downloaded.</param>
/// <param name="Text">What is being done, in the language of the editor, where the stage does not say it.</param>
public readonly record struct RuntimeComponentProgress(
    RuntimeComponentInstallStage Stage, long BytesDone = 0, long? BytesTotal = null, string? Text = null)
{
    /// <summary>From 0 to 1 while there is a size to measure by, otherwise null.</summary>
    public double? Fraction
        => Stage == RuntimeComponentInstallStage.Downloading && BytesTotal is > 0 and var total
            ? Math.Clamp((double)BytesDone / total, 0, 1)
            : null;
}

/// <summary>What a <see cref="RuntimeComponentInstaller"/> is doing, for a display of it.</summary>
/// <param name="State">What it is doing.</param>
/// <param name="Progress">How far it has got, while it is installing.</param>
/// <param name="Failure">Why the last attempt failed, while <paramref name="State"/> is failed.</param>
public sealed record RuntimeComponentStatus(
    RuntimeComponentState State, RuntimeComponentProgress Progress = default, RuntimeComponentFailure? Failure = null)
{
    public static RuntimeComponentStatus Idle { get; } = new(RuntimeComponentState.Idle);

    /// <summary>Whether the user asked for it, who then watches it where they did, and not something that needed the software.</summary>
    public bool IsUserRequested { get; init; }

    /// <summary>Whether something is under way.</summary>
    public bool IsBusy => State is RuntimeComponentState.Installing or RuntimeComponentState.Uninstalling;
}

/// <summary>The kinds of failures that the editor has words of its own for.</summary>
public enum RuntimeComponentFailureKind
{
    /// <summary>Only the message says what happened.</summary>
    Other,

    /// <summary>The software is not offered for this operating system and processor.</summary>
    Unsupported,

    /// <summary>
    /// The user stopped the installation, or uninstalled the software, or it is only installed by them, so it is not installed without
    /// being asked for.
    /// </summary>
    Declined,

    /// <summary>There was no connection to the server.</summary>
    Offline,

    /// <summary>The server answered with an error, which <see cref="RuntimeComponentFailure.StatusCode"/> is.</summary>
    ServerError,

    /// <summary>The server stopped sending.</summary>
    Stalled,

    /// <summary>What was downloaded is not what was expected.</summary>
    Damaged,

    /// <summary>The disk is full.</summary>
    DiskFull,

    /// <summary>The files that are to be replaced or removed are in use.</summary>
    InUse,
}

/// <summary>Why a <see cref="RuntimeComponent"/> could not be installed or removed.</summary>
/// <param name="Kind">What kind of failure it is.</param>
/// <param name="Message">What happened, for the log and for agents.</param>
public sealed record RuntimeComponentFailure(RuntimeComponentFailureKind Kind, string Message)
{
    /// <summary>The name of the server, where the failure is about one.</summary>
    public string? Host { get; init; }
