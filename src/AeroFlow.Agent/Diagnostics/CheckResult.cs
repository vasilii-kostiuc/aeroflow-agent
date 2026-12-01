namespace AeroFlow.Agent.Diagnostics;

public enum CheckStatus
{
    Passed,
    Failed,
    Skipped,
}

/// <summary>One line of the installation check: what was checked, the outcome and, for a failure, what to do.</summary>
public sealed record CheckResult(string Name, CheckStatus Status, string Detail, string? Hint = null)
{
    public static CheckResult Passed(string name, string detail) => new(name, CheckStatus.Passed, detail);

    public static CheckResult Failed(string name, string detail, string? hint = null) => new(name, CheckStatus.Failed, detail, hint);

    public static CheckResult Skipped(string name, string detail) => new(name, CheckStatus.Skipped, detail);
}
