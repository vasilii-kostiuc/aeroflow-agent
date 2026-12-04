using AeroFlow.Agent.Contracts;
using AeroFlow.Agent.Status;
using Microsoft.Extensions.Logging;

namespace AeroFlow.Agent.Tests;

public sealed class AgentStatusTests
{
    private readonly AgentStatus _status = new();

    [Fact]
    public void BrokerStartsConnectingWithoutError()
    {
        Assert.Equal(BrokerState.Connecting, _status.Broker.State);
        Assert.Null(_status.Broker.LastError);
    }

    [Fact]
    public void RepeatedFailuresKeepWhenTheOutageBegan()
    {
        _status.BrokerConnected();
        _status.BrokerUnavailable("connection lost");
        var since = _status.Broker.Since;

        _status.BrokerUnavailable("refused", "check the port");

        Assert.Equal(since, _status.Broker.Since);
        Assert.Equal("refused", _status.Broker.LastError);
        Assert.Equal("check the port", _status.Broker.Hint);
    }

    [Fact]
    public void ConnectingClearsTheError()
    {
        _status.BrokerUnavailable("refused", "hint");

        _status.BrokerConnected();

        Assert.Equal(BrokerState.Connected, _status.Broker.State);
        Assert.Null(_status.Broker.LastError);
        Assert.Null(_status.Broker.Hint);
    }

    [Fact]
    public void RecentJobsAreNewestFirstAndLimited()
    {
        for (var i = 0; i < AgentStatus.RecentJobsLimit + 5; i++)
        {
            _status.JobFinished(AgentEvent.Completed($"job-{i}"));
        }
        _status.JobFinished(AgentEvent.Failed("job-failed", "player exited with code 1"));
        _status.JobFinished(AgentEvent.Interrupted("job-stopped"));

        var jobs = _status.RecentJobs;

        Assert.Equal(AgentStatus.RecentJobsLimit, jobs.Count);
        Assert.Equal(("job-stopped", "interrupted"), (jobs[0].JobId, jobs[0].Outcome));
        Assert.Equal(("job-failed", "failed", "player exited with code 1"), (jobs[1].JobId, jobs[1].Outcome, jobs[1].Reason));
        Assert.Equal("completed", jobs[2].Outcome);
    }
}

public sealed class LogBufferTests
{
    [Fact]
    public void KeepsTheLastLines()
    {
        var buffer = new LogBuffer();
        var logger = buffer.CreateLogger("AeroFlow.Agent.Worker");

        for (var i = 0; i < LogBuffer.Capacity + 10; i++)
        {
            logger.LogInformation("line {Number}", i);
        }

        var lines = buffer.Lines();
        Assert.Equal(LogBuffer.Capacity, lines.Count);
        Assert.Equal("line 10", lines[0].Message);
        Assert.Equal($"line {LogBuffer.Capacity + 9}", lines[^1].Message);
        Assert.Equal(("Information", "AeroFlow.Agent.Worker"), (lines[0].Level, lines[0].Category));
    }

    [Fact]
    public void AnExceptionIsPartOfTheLine()
    {
        var buffer = new LogBuffer();

        buffer.CreateLogger("Worker").LogError(new InvalidOperationException("player missing"), "Job {JobId} failed", "job-1");

        Assert.Equal("Job job-1 failed (InvalidOperationException: player missing)", buffer.Lines().Single().Message);
    }
}
