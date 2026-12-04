using System.Reflection;
using Microsoft.Extensions.Configuration;

namespace AeroFlow.Agent.Diagnostics;

/// <summary>
/// How the agent describes its own setup to a person: the installation check and the
/// status page. Nothing here shows the broker password or the core token.
/// </summary>
public static class AgentSettings
{
    public static string Version { get; } =
        typeof(AgentSettings).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";

    /// <summary>The configuration files that exist and were read, in reading order.</summary>
    public static IReadOnlyList<string> ConfigurationFiles(IConfiguration configuration) =>
        (configuration as IConfigurationRoot)?.Providers
            .OfType<FileConfigurationProvider>()
            .Select(provider => provider.Source.FileProvider?.GetFileInfo(provider.Source.Path ?? ""))
            .Where(file => file is { Exists: true })
            .Select(file => file!.PhysicalPath ?? file.Name)
            .ToList() ?? [];

    /// <summary>The broker address without the password.</summary>
    public static string BrokerAddress(string amqpUri)
    {
        if (!Uri.TryCreate(amqpUri, UriKind.Absolute, out var uri))
        {
            return "(AmqpUri не разобран)";
        }

        var user = uri.UserInfo.Split(':')[0];
        var port = uri.IsDefaultPort || uri.Port < 0 ? (uri.Scheme == "amqps" ? 5671 : 5672) : uri.Port;

        return $"{uri.Scheme}://{(user.Length > 0 ? user + "@" : "")}{uri.Host}:{port}";
    }
}
