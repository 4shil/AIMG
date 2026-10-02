using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Beutl.RuntimeComponents;

// Runs a program that an installation needs, such as tar or a package manager, until it ends or the installation is canceled.
internal static partial class RuntimeComponentProcess
{
    private const int SigInt = 2;

    // A canceled program is killed, or with isInterrupted told to end, as Ctrl+C does on Unix, and waited for however long it takes: one that
    // changes files which other programs use puts them in order first, and another run of it could not go on beside it.
    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(
        ProcessStartInfo info, CancellationToken cancellationToken, bool isInterrupted = false)
    {
        using Process process = Start(info);
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task<string> error = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (isInterrupted && !OperatingSystem.IsWindows())
