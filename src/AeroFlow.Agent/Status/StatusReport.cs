using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AeroFlow.Agent.Status;

/// <summary>The body of GET /api/status on the status page.</summary>
public sealed record StatusReport(
    AgentInfo Agent,
    IReadOnlyList<Setting> Settings,
    BrokerStatus Broker,
    PlayingJob? CurrentJob,
    bool SoundCheckRunning,
    IReadOnlyList<JobOutcome> RecentJobs,
    CacheInfo Cache,
    IReadOnlyList<LogLine> Log);

public sealed record AgentInfo(string Version, string Machine, string Environment, bool Simulate, DateTimeOffset StartedAt, IReadOnlyList<string> ConfigFiles);

/// <param name="Name">The key in the Agent section of appsettings, so it can be found in the file.</param>
public sealed record Setting(string Name, string Value);

/// <param name="Files">Audio files only, without the processed-message markers.</param>
public sealed record CacheInfo(string Path, int Files, long Bytes, string? Error);

/// <summary>
/// Puts together what the status page shows. The settings are the effective ones,
/// without the broker password and the core token: the page is for looking, the file
/// is for editing.
/// </summary>
public sealed class StatusReporter
{
    private readonly AgentOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly AgentStatus _status;
    private readonly AudioOutput _output;
    private readonly LogBuffer _log;

    public StatusReporter(IOptions<AgentOptions> options, IConfiguration configuration, IHostEnvironment environment, AgentStatus status, AudioOutput output, LogBuffer log)
    {
        _options = options.Value;
        _configuration = configuration;
        _environment = environment;
        _status = status;
        _output = output;
        _log = log;
    }

    public StatusReport Report() => new(
        new AgentInfo(AgentSettings.Version, Environment.MachineName, _environment.EnvironmentName, _options.Simulate, _status.StartedAt,
            AgentSettings.ConfigurationFiles(_configuration)),
        Settings(),
        _status.Broker,
        _output.CurrentJob,
        _output.SoundCheckRunning,
        _status.RecentJobs,
        Cache(),
        _log.Lines());

    private IReadOnlyList<Setting> Settings() =>
    [
        new(nameof(AgentOptions.AmqpUri), $"{AgentSettings.BrokerAddress(_options.AmqpUri)} (пароль не показывается)"),
        new(nameof(AgentOptions.BrokerCaCertPath), _options.BrokerCaCertPath.Length > 0 ? Path.GetFullPath(_options.BrokerCaCertPath) : "не задан"),
        new(nameof(AgentOptions.CoreBaseUrl), _options.CoreBaseUrl),
        new(nameof(AgentOptions.CoreToken), _options.CoreToken.Length > 0 ? "задан" : "не задан"),
        new(nameof(AgentOptions.CacheDir), Path.GetFullPath(_options.CacheDir)),
        new(nameof(AgentOptions.PlayerCommand), _options.PlayerCommand),
        new(nameof(AgentOptions.MaxCommandAgeSeconds), _options.MaxCommandAgeSeconds.ToString()),
        new(nameof(AgentOptions.Simulate), _options.Simulate ? "true" : "false"),
        new(nameof(AgentOptions.StatusPort), _options.StatusPort.ToString()),
    ];

    private CacheInfo Cache()
    {
        var path = Path.GetFullPath(_options.CacheDir);
        try
        {
            if (!Directory.Exists(path))
            {
                return new CacheInfo(path, 0, 0, "папки пока нет: она появится с первым файлом");
            }

            // The top level holds the audio files; markers live in processed/, an
            // unfinished download ends with .downloading.
            var files = new DirectoryInfo(path).EnumerateFiles()
                .Where(file => file.Extension != ".downloading")
                .ToList();

            return new CacheInfo(path, files.Count, files.Sum(file => file.Length), null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new CacheInfo(path, 0, 0, exception.Message);
        }
    }
}
