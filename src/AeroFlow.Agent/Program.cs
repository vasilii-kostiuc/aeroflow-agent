using AeroFlow.Agent;
using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Dedupe;
using AeroFlow.Agent.Diagnostics;
using Microsoft.Extensions.Options;

// `check [--sound]` runs the installation check instead of the agent (task 041).
var check = args is [CheckCommand.Name, ..];

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    // The check's own arguments are not configuration.
    Args = check ? [] : args,
    // appsettings*.json are read from the agent's own folder, not from the
    // directory it happens to be started from.
    ContentRootPath = AppContext.BaseDirectory,
});

// AGENT_Agent__Simulate=true style overrides on top of appsettings.json.
builder.Configuration.AddEnvironmentVariables("AGENT_");
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));

builder.Services.AddHttpClient<IAudioCache, DiskAudioCache>((provider, client) =>
{
    var options = provider.GetRequiredService<IOptions<AgentOptions>>().Value;
    client.BaseAddress = new Uri(options.CoreBaseUrl);
    client.DefaultRequestHeaders.Authorization = CoreDownload.Authorization(options.CoreToken);
});

builder.Services.AddSingleton<ProcessedMessages>();
builder.Services.AddSingleton<IPlayerProcessRunner>(provider =>
    provider.GetRequiredService<IOptions<AgentOptions>>().Value.Simulate
        ? ActivatorUtilities.CreateInstance<SimulatedPlayerRunner>(provider)
        : ActivatorUtilities.CreateInstance<ProcessPlayerRunner>(provider));
builder.Services.AddHostedService<Worker>();

if (check)
{
    // The check prints its own report; HTTP client logs would only clutter it.
    builder.Logging.ClearProviders();
    builder.Services.AddHttpClient<InstallationCheck>();
}

var host = builder.Build();

if (check)
{
    CheckCommand.UseUtf8Console();
    return await CheckCommand.RunAsync(
        host.Services.GetRequiredService<InstallationCheck>(),
        withSound: args.Contains(CheckCommand.SoundFlag),
        Console.Out);
}

await host.RunAsync();
return 0;
