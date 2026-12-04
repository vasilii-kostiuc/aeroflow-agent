using AeroFlow.Agent.Audio;
using Microsoft.Extensions.Options;

namespace AeroFlow.Agent.Tests;

public sealed class ProcessPlayerRunnerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aeroflow agent runner tests {Guid.NewGuid()}");

    public ProcessPlayerRunnerTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public async Task PlayerAndFileInFoldersWithSpacesAreStarted()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // The fake player is a shell script.
        }

        // Exits 0 only when it gets exactly one argument and that argument is an existing file.
        var player = Path.Combine(_dir, "fake player");
        File.WriteAllText(player, "#!/bin/sh\n[ \"$#\" = 1 ] && [ -f \"$1\" ] || exit 2\nexit 0\n");
        File.SetUnixFileMode(player, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var audio = Path.Combine(_dir, "a b.wav");
        File.WriteAllText(audio, "");

        var runner = new ProcessPlayerRunner(Options.Create(new AgentOptions { PlayerCommand = $"\"{player}\" {{file}}" }));

        Assert.Equal(0, await runner.PlayAsync(audio, CancellationToken.None));
    }

    [Fact]
    public async Task EmptyCommandIsRefused()
    {
        var runner = new ProcessPlayerRunner(Options.Create(new AgentOptions { PlayerCommand = " " }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.PlayAsync("a.wav", CancellationToken.None));
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);
}
