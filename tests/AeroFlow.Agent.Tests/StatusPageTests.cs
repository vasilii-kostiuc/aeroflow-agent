using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Diagnostics;
using AeroFlow.Agent.Status;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AeroFlow.Agent.Tests;

public sealed class StatusPageTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aeroflow-agent-status-tests-{Guid.NewGuid()}");
    private readonly FakePlayer _player = new();
    private readonly HttpClient _http = new();
    private ServiceProvider? _services;
    private WebApplication? _app;

    public StatusPageTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public async Task ServesThePageAndTheStatus()
    {
        var url = await StartAsync();

        using var page = await _http.GetAsync(url);
        var status = await _http.GetFromJsonAsync<JsonElement>($"{url}api/status");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("AeroFlow Agent", await page.Content.ReadAsStringAsync());
        Assert.Equal("DENY", page.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("connecting", status.GetProperty("broker").GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("currentJob").ValueKind);
    }

    [Fact]
    public async Task ShowsTheJobHoldingTheOutput()
    {
        var url = await StartAsync();
        Service<AudioOutput>().TryBeginJob("job-1", new CancellationTokenSource(), out _);

        var status = await _http.GetFromJsonAsync<JsonElement>($"{url}api/status");

        Assert.Equal("job-1", status.GetProperty("currentJob").GetProperty("jobId").GetString());
    }

    [Fact]
    public async Task ActionsWithoutTheHeaderAreRefused()
    {
        var url = await StartAsync();

        using var check = await _http.PostAsync($"{url}api/check", null);
        using var sound = await _http.PostAsync($"{url}api/check-sound", null);

        Assert.Equal(HttpStatusCode.Forbidden, check.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sound.StatusCode);
        Assert.Equal(0, _player.Plays);
    }

    [Theory]
    [InlineData("evil.example", HttpStatusCode.BadRequest)]
    [InlineData("evil.example:5880", HttpStatusCode.BadRequest)]
    [InlineData("localhost:8080", HttpStatusCode.OK)] // ssh -L to another local port
    [InlineData("127.0.0.1", HttpStatusCode.OK)]
    public async Task OnlyLocalHostNamesAreServed(string host, HttpStatusCode expected)
    {
        var url = await StartAsync();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{url}api/status") { Headers = { Host = host } };

        using var response = await _http.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task CheckRunsTheInstallationChecksWithoutSound()
    {
        var url = await StartAsync();

        var results = await PostAsync<JsonElement>(url, "api/check");

        var names = results.EnumerateArray().Select(result => result.GetProperty("name").GetString()).ToList();
        Assert.Contains(InstallationCheck.Broker, names);
        Assert.DoesNotContain(InstallationCheck.Sound, names);
        Assert.Equal(0, _player.Plays);
    }

    [Fact]
    public async Task SoundPlaysOnAFreeOutput()
    {
        var url = await StartAsync();
        _player.Block = false;

        var result = await PostAsync<JsonElement>(url, "api/check-sound");

        Assert.Equal("passed", result.GetProperty("status").GetString());
        Assert.Equal(1, _player.Plays);
    }

    [Fact]
    public async Task SoundWaitsWhileAJobPlays()
    {
        var url = await StartAsync();
        Service<AudioOutput>().TryBeginJob("job-1", new CancellationTokenSource(), out _);

        using var response = await PostAsync(url, "api/check-sound");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, _player.Plays);
    }

    [Fact]
    public async Task AJobInterruptsTheSound()
    {
        var url = await StartAsync();
        var sound = PostAsync<JsonElement>(url, "api/check-sound");
        await _player.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(Service<AudioOutput>().TryBeginJob("job-1", new CancellationTokenSource(), out var soundCheckStopped));

        var result = await sound.WaitAsync(TimeSpan.FromSeconds(10));
        await soundCheckStopped.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("skipped", result.GetProperty("status").GetString());
        Assert.Contains("прервана", result.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task SimulateHasNoSound()
    {
        var url = await StartAsync(options => options.Simulate = true);

        var result = await PostAsync<JsonElement>(url, "api/check-sound");

        Assert.Equal("skipped", result.GetProperty("status").GetString());
        Assert.Equal(0, _player.Plays);
    }

    [Fact]
    public async Task ABusyPortLeavesTheAgentRunning()
    {
        using var busy = new TcpListener(IPAddress.Loopback, 0);
        busy.Start();
        var port = ((IPEndPoint)busy.LocalEndpoint).Port;
        var page = new StatusPage(Services(options => options.StatusPort = port), Service<IOptions<AgentOptions>>(), NullLogger<StatusPage>.Instance);

        await page.StartAsync(CancellationToken.None);
        await page.StopAsync(CancellationToken.None);
        await page.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        Directory.Delete(_dir, recursive: true);
    }

    private async Task<string> StartAsync(Action<AgentOptions>? configure = null)
    {
        _app = StatusPage.Build(Services(configure), port: 0);
        await _app.StartAsync();

        return _app.Urls.Single() + "/";
    }

    private async Task<HttpResponseMessage> PostAsync(string url, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url + path) { Headers = { { StatusPage.ActionHeader, "1" } } };

        return await _http.SendAsync(request);
    }

    private async Task<T> PostAsync<T>(string url, string path)
    {
        using var response = await PostAsync(url, path);
        response.EnsureSuccessStatusCode();

        return (await response.Content.ReadFromJsonAsync<T>())!;
    }

    private T Service<T>() where T : notnull => _services!.GetRequiredService<T>();

    private ServiceProvider Services(Action<AgentOptions>? configure)
    {
        // The player must exist for the player check; the fake runner stands in for playing it.
        var executable = Path.Combine(_dir, "fakeplayer");
        File.WriteAllText(executable, "");

        var options = new AgentOptions
        {
            // No broker and no core answer here: the checks fail fast, which is all the page needs.
            AmqpUri = "amqp://guest:guest@127.0.0.1:1/",
            CoreBaseUrl = "http://127.0.0.1:1/",
            CoreToken = "token",
            CacheDir = Path.Combine(_dir, "cache"),
            PlayerCommand = $"\"{executable}\" {{file}}",
        };
        configure?.Invoke(options);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Options.Create(options));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHostEnvironment>(new HostingEnvironment { EnvironmentName = "Test" });
        services.AddSingleton<IPlayerProcessRunner>(_player);
        services.AddSingleton<AudioOutput>();
        services.AddSingleton<AgentStatus>();
        services.AddSingleton<LogBuffer>();
        services.AddSingleton<StatusReporter>();
        services.AddHttpClient<InstallationCheck>();

        return _services = services.BuildServiceProvider();
    }

    /// <summary>Plays until cancelled unless Block is off.</summary>
    private sealed class FakePlayer : IPlayerProcessRunner
    {
        public bool Block { get; set; } = true;

        public int Plays { get; private set; }

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<int> PlayAsync(string filePath, CancellationToken cancellationToken)
        {
            Plays++;
            Started.TrySetResult();
            if (Block)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return 0;
        }
    }
}

public sealed class StatusReporterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aeroflow-agent-report-tests-{Guid.NewGuid()}");

    [Fact]
    public void TheReportHasNoPasswordAndNoToken()
    {
        var report = Reporter(new AgentOptions
        {
            AmqpUri = "amqps://aeroflow-agent:broker-secret@broker.test:5671/%2f",
            CoreToken = "core-secret",
            CacheDir = _dir,
        }).Report();

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("broker-secret", json);
        Assert.DoesNotContain("core-secret", json);
        Assert.Contains(report.Settings, setting => setting.Value.StartsWith("amqps://aeroflow-agent@broker.test:5671"));
        Assert.Contains(report.Settings, setting => setting is { Name: "CoreToken", Value: "задан" });
    }

    [Fact]
    public void CacheCountsAudioFilesOnly()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "processed"));
        File.WriteAllBytes(Path.Combine(_dir, "a.wav"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_dir, "b.mp3"), new byte[50]);
        File.WriteAllBytes(Path.Combine(_dir, "c.wav.downloading"), new byte[10]);
        File.WriteAllText(Path.Combine(_dir, "processed", "message-1"), "");

        var cache = Reporter(new AgentOptions { CacheDir = _dir }).Report().Cache;

        Assert.Equal((2, 150L), (cache.Files, cache.Bytes));
        Assert.Null(cache.Error);
    }

    [Fact]
    public void AMissingCacheIsNotAnError()
    {
        var cache = Reporter(new AgentOptions { CacheDir = Path.Combine(_dir, "not-yet") }).Report().Cache;

        Assert.Equal(0, cache.Files);
        Assert.NotNull(cache.Error);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static StatusReporter Reporter(AgentOptions options) => new(
        Options.Create(options),
        new ConfigurationBuilder().Build(),
        new HostingEnvironment { EnvironmentName = "Production" },
        new AgentStatus(),
        new AudioOutput(),
        new LogBuffer());
}
