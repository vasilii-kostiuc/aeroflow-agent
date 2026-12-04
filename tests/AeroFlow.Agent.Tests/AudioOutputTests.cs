using AeroFlow.Agent.Audio;

namespace AeroFlow.Agent.Tests;

public sealed class AudioOutputTests
{
    private readonly AudioOutput _output = new();

    [Fact]
    public void ASecondJobIsRefusedWhileOneHoldsTheOutput()
    {
        Assert.True(_output.TryBeginJob("job-1", new CancellationTokenSource(), out _));

        Assert.False(_output.TryBeginJob("job-2", new CancellationTokenSource(), out _));
        Assert.Equal("job-1", _output.CurrentJob?.JobId);
    }

    [Fact]
    public void SoundCheckWaitsForAFreeOutput()
    {
        _output.TryBeginJob("job-1", new CancellationTokenSource(), out _);
        Assert.Null(_output.TryBeginSoundCheck());

        _output.EndJob("job-1");
        Assert.NotNull(_output.TryBeginSoundCheck());
        Assert.Null(_output.TryBeginSoundCheck());
    }

    [Fact]
    public async Task AJobTakesTheOutputFromASoundCheck()
    {
        var soundCheck = _output.TryBeginSoundCheck()!;

        Assert.True(_output.TryBeginJob("job-1", new CancellationTokenSource(), out var soundCheckStopped));

        Assert.True(soundCheck.Token.IsCancellationRequested);
        Assert.False(soundCheckStopped.IsCompleted);
        _output.EndSoundCheck(soundCheck);
        await soundCheckStopped.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(_output.SoundCheckRunning);
    }

    [Fact]
    public void AJobOnAFreeOutputDoesNotWait()
    {
        _output.TryBeginJob("job-1", new CancellationTokenSource(), out var soundCheckStopped);

        Assert.True(soundCheckStopped.IsCompleted);
    }

    [Fact]
    public void StopCancelsOnlyTheJobHoldingTheOutput()
    {
        var cancellation = new CancellationTokenSource();
        _output.TryBeginJob("job-1", cancellation, out _);

        _output.StopJob("job-2");
        Assert.False(cancellation.IsCancellationRequested);

        _output.StopJob("job-1");
        Assert.True(cancellation.IsCancellationRequested);
    }
}
