using AeroFlow.Agent.Contracts;

namespace AeroFlow.Agent.Status;

public enum BrokerState
{
    Connecting,
    Connected,
}

/// <param name="Since">When the state last changed; repeated failures of one attempt series keep it.</param>
public sealed record BrokerStatus(BrokerState State, DateTimeOffset Since, string? LastError, string? Hint);

/// <param name="Outcome">completed, failed or interrupted — the verdict reported to playback.</param>
public sealed record JobOutcome(string JobId, string Outcome, string? Reason, DateTimeOffset FinishedAt);

/// <summary>
/// What the agent knows about its own work, for the status page (task 042): the
/// broker connection and how the last jobs ended. Job ids only — the agent knows
/// nothing about announcements.
/// </summary>
public sealed class AgentStatus
{
    public const int RecentJobsLimit = 20;

    private readonly Lock _lock = new();
    private readonly LinkedList<JobOutcome> _recentJobs = [];
    private BrokerStatus _broker;

    public AgentStatus()
    {
        StartedAt = DateTimeOffset.UtcNow;
        _broker = new BrokerStatus(BrokerState.Connecting, StartedAt, null, null);
    }

    public DateTimeOffset StartedAt { get; }

    public BrokerStatus Broker
    {
        get
        {
            lock (_lock)
            {
                return _broker;
            }
        }
    }

    /// <summary>Newest first.</summary>
    public IReadOnlyList<JobOutcome> RecentJobs
    {
        get
        {
            lock (_lock)
            {
                return [.. _recentJobs];
            }
        }
    }

    public void BrokerConnected()
    {
        lock (_lock)
        {
            _broker = new BrokerStatus(BrokerState.Connected, DateTimeOffset.UtcNow, null, null);
        }
    }

    /// <summary>A connection attempt failed or the connection dropped; the agent keeps trying.</summary>
    public void BrokerUnavailable(string error, string? hint = null)
    {
        lock (_lock)
        {
            var since = _broker.State == BrokerState.Connecting ? _broker.Since : DateTimeOffset.UtcNow;
            _broker = new BrokerStatus(BrokerState.Connecting, since, error, hint);
        }
    }

    public void JobFinished(AgentEvent verdict)
    {
        var outcome = verdict.Event switch
        {
            AgentEvent.CompletedEvent => "completed",
            AgentEvent.FailedEvent => "failed",
            AgentEvent.InterruptedEvent => "interrupted",
            _ => verdict.Event,
        };

        lock (_lock)
        {
            _recentJobs.AddFirst(new JobOutcome(verdict.JobId, outcome, verdict.Reason, DateTimeOffset.UtcNow));
            if (_recentJobs.Count > RecentJobsLimit)
            {
                _recentJobs.RemoveLast();
            }
        }
    }
}
