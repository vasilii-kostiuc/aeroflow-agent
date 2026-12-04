namespace AeroFlow.Agent.Audio;

/// <summary>
/// The one audio output of the agent, shared by playback jobs and the sound check of
/// the status page (task 042). A job always wins: it takes the output from a running
/// sound check, while a sound check starts only on a free output. Both decisions are
/// made under one lock, so a sound check cannot start once a job holds the output.
/// The sound check does not take the job slot: a second play command on a taken slot
/// is dropped as a contract violation, and the announcement would be lost.
/// </summary>
public sealed class AudioOutput
{
    private readonly Lock _lock = new();
    private ActiveJob? _job;
    private SoundCheck? _soundCheck;

    public PlayingJob? CurrentJob
    {
        get
        {
            lock (_lock)
            {
                return _job is null ? null : new PlayingJob(_job.JobId, _job.StartedAt);
            }
        }
    }

    public bool SoundCheckRunning
    {
        get
        {
            lock (_lock)
            {
                return _soundCheck is not null;
            }
        }
    }

    /// <param name="soundCheckStopped">Completes once an interrupted sound check has released the player; play after it.</param>
    /// <returns>false when another job holds the output.</returns>
    public bool TryBeginJob(string jobId, CancellationTokenSource cancellation, out Task soundCheckStopped)
    {
        lock (_lock)
        {
            soundCheckStopped = Task.CompletedTask;
            if (_job is not null)
            {
                return false;
            }

            _job = new ActiveJob(jobId, DateTimeOffset.UtcNow, cancellation);
            if (_soundCheck is not null)
            {
                _soundCheck.Cancellation.Cancel();
                soundCheckStopped = _soundCheck.Finished.Task;
            }

            return true;
        }
    }

    /// <summary>Cancels the job if it is the one holding the output (audio.stop).</summary>
    public void StopJob(string jobId)
    {
        lock (_lock)
        {
            if (_job?.JobId == jobId)
            {
                _job.Cancellation.Cancel();
            }
        }
    }

    public void EndJob(string jobId)
    {
        lock (_lock)
        {
            if (_job?.JobId == jobId)
            {
                _job = null;
            }
        }
    }

    /// <returns>null when a job holds the output or a sound check is already running.</returns>
    public SoundCheck? TryBeginSoundCheck()
    {
        lock (_lock)
        {
            if (_job is not null || _soundCheck is not null)
            {
                return null;
            }

            _soundCheck = new SoundCheck();

            return _soundCheck;
        }
    }

    public void EndSoundCheck(SoundCheck soundCheck)
    {
        lock (_lock)
        {
            if (_soundCheck == soundCheck)
            {
                _soundCheck = null;
            }
        }

        // Out of the slot, nobody cancels it any more.
        soundCheck.Cancellation.Dispose();
        soundCheck.Finished.TrySetResult();
    }

    private sealed record ActiveJob(string JobId, DateTimeOffset StartedAt, CancellationTokenSource Cancellation);
}

public sealed record PlayingJob(string JobId, DateTimeOffset StartedAt);

/// <summary>A running sound check; its token is cancelled when a job takes the output.</summary>
public sealed class SoundCheck
{
    internal CancellationTokenSource Cancellation { get; } = new();

    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CancellationToken Token => Cancellation.Token;
}
