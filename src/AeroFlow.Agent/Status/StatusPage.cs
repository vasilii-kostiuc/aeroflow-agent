using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AeroFlow.Agent.Status;

/// <summary>
/// The status page of the agent (task 042) on http://127.0.0.1:StatusPort, for the
/// person at the machine next to the speakers. It has no login, so it listens on the
/// loopback address only. A site open in a browser on the same machine is kept out by
/// the Host check (DNS rebinding) and by a custom header that actions require: a
/// cross-site request cannot carry it without CORS, which the page never grants.
///
/// The page runs its own small web host next to the agent's, on the agent's services.
/// It is secondary: if it cannot start, the agent logs why and keeps playing.
/// </summary>
public sealed class StatusPage : IHostedService, IAsyncDisposable
{
    public const string ActionHeader = "X-AeroFlow-Agent";

    // The port is not compared: through ssh -L the local port may be another one.
    private static readonly string[] AllowedHosts = ["127.0.0.1", "localhost"];

    private readonly IServiceProvider _agent;
    private readonly AgentOptions _options;
    private readonly ILogger<StatusPage> _logger;
    private WebApplication? _app;

    public StatusPage(IServiceProvider agent, IOptions<AgentOptions> options, ILogger<StatusPage> logger)
    {
        _agent = agent;
        _options = options.Value;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.StatusPort == 0)
        {
            _logger.LogInformation("Status page is off (StatusPort = 0)");
            return;
        }

        WebApplication? app = null;
        try
        {
            app = Build(_agent, _options.StatusPort);
            await app.StartAsync(cancellationToken);
            _app = app;
            _logger.LogInformation("Status page: http://127.0.0.1:{Port}/", _options.StatusPort);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError("Status page not started on port {Port} ({Reason}); the agent works without it",
                _options.StatusPort, exception.GetBaseException().Message);
            if (app is not null)
            {
                await app.DisposeAsync();
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null)
        {
            await _app.StopAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    /// <param name="agent">The agent's services: its options, state, log and the installation check.</param>
    /// <param name="port">0 takes any free port (tests).</param>
    public static WebApplication Build(IServiceProvider agent, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
        // One log with the agent, and Ctrl+C stays with the agent's host.
        builder.Services.AddSingleton<ILoggerFactory>(new PageLogging(agent.GetRequiredService<ILoggerFactory>()));
        builder.Services.AddSingleton<IHostLifetime, HostedByAgent>();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, port));
        builder.Services.AddHostFiltering(options =>
        {
            options.AllowedHosts = AllowedHosts;
            options.IncludeFailureMessage = false;
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

        var app = builder.Build();
        app.UseHostFiltering();
        app.Use(GuardAsync);

        var page = PageHtml();
        app.MapGet("/", () => Results.Content(page, "text/html; charset=utf-8"));
        app.MapGet("/api/status", () => agent.GetRequiredService<StatusReporter>().Report());
        app.MapPost("/api/check", (CancellationToken cancellationToken) =>
            agent.GetRequiredService<InstallationCheck>().RunAsync(withSound: false, cancellationToken));
        app.MapPost("/api/check-sound", () => CheckSoundAsync(agent));

        return app;
    }

    private static async Task GuardAsync(HttpContext context, RequestDelegate next)
    {
        var headers = context.Response.Headers;
        headers.XFrameOptions = "DENY";
        headers.ContentSecurityPolicy = "frame-ancestors 'none'";
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = "no-store";

        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !context.Request.Headers.ContainsKey(ActionHeader))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(context);
    }

    /// <summary>
    /// The test chime of task 041 on a free audio output. A job that arrives meanwhile
    /// interrupts it: announcements come first.
    /// </summary>
    private static async Task<IResult> CheckSoundAsync(IServiceProvider agent)
    {
        var check = agent.GetRequiredService<InstallationCheck>();
        var player = check.CheckPlayer();
        if (player.Status != CheckStatus.Passed)
        {
            return Results.Ok(player);
        }

        var output = agent.GetRequiredService<AudioOutput>();
        var soundCheck = output.TryBeginSoundCheck();
        if (soundCheck is null)
        {
            return Results.Conflict(new { error = "Аудиовыход занят: звучит задание или уже идёт проверка звука." });
        }

        try
        {
            return Results.Ok(await check.CheckSoundAsync(soundCheck.Token));
        }
        catch (OperationCanceledException) when (soundCheck.Token.IsCancellationRequested)
        {
            return Results.Ok(CheckResult.Skipped(InstallationCheck.Sound, "прервана: началось воспроизведение задания"));
        }
        finally
        {
            output.EndSoundCheck(soundCheck);
        }
    }

    private static string PageHtml()
    {
        using var stream = typeof(StatusPage).Assembly.GetManifestResourceStream("AeroFlow.Agent.Status.status.html")
            ?? throw new InvalidOperationException("status.html is not embedded in the agent.");
        using var reader = new StreamReader(stream);

        return reader.ReadToEnd();
    }

    /// <summary>
    /// Writes into the agent's log, without what the page's own host says about
    /// starting and stopping: the agent's host prints that, and StatusPage reports the
    /// page address or why the page did not start.
    /// </summary>
    private sealed class PageLogging(ILoggerFactory agent) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) =>
            categoryName.StartsWith("Microsoft.Hosting.", StringComparison.Ordinal)
            || categoryName.StartsWith("Microsoft.Extensions.Hosting.", StringComparison.Ordinal)
                ? NullLogger.Instance
                : agent.CreateLogger(categoryName);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class HostedByAgent : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
