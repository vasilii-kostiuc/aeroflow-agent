using System.Diagnostics;
using Microsoft.Extensions.Options;

namespace AeroFlow.Agent.Audio;

/// <summary>
/// Runs the configured system player (default: ffplay) as a child process; the
/// process exiting is the end of the sound, its exit code is the verdict. The
/// command template keeps the player swappable per machine (ffplay/aplay on Linux,
/// ffplay.exe on the airport Windows box) without code changes.
/// </summary>
public sealed class ProcessPlayerRunner : IPlayerProcessRunner
{
    private readonly string _commandTemplate;

    public ProcessPlayerRunner(IOptions<AgentOptions> options)
    {
        _commandTemplate = options.Value.PlayerCommand;
    }

    public async Task<int> PlayAsync(string filePath, CancellationToken cancellationToken)
    {
        var parts = PlayerCommandLine.ForFile(_commandTemplate, filePath);
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("PlayerCommand is empty.");
        }

        var startInfo = new ProcessStartInfo(parts[0])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in parts.Skip(1))
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Unable to start player \"{parts[0]}\".");

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // The player exited between the check and the kill — nothing left to stop.
            }

            await process.WaitForExitAsync(CancellationToken.None);

            throw;
        }

        return process.ExitCode;
    }
}
