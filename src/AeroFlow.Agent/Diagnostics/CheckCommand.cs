using System.Reflection;
using System.Text;

namespace AeroFlow.Agent.Diagnostics;

/// <summary>
/// `AeroFlow.Agent check [--sound]`: prints the installation check for the person
/// setting the agent up. Exit code 0 when nothing failed, 1 otherwise.
/// </summary>
public static class CheckCommand
{
    public const string Name = "check";
    public const string SoundFlag = "--sound";

    public static async Task<int> RunAsync(InstallationCheck check, bool withSound, TextWriter output)
    {
        var version = typeof(CheckCommand).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        output.WriteLine($"AeroFlow Agent {version}: проверка установки");
        output.WriteLine();

        var results = await check.RunAsync(withSound, CancellationToken.None);
        var width = results.Max(result => result.Name.Length);
        foreach (var result in results)
        {
            // ASCII markers: a Windows console font may lack check-mark glyphs.
            output.WriteLine($"[{Marker(result.Status)}] {result.Name.PadRight(width)}  {result.Detail}");
            if (result.Hint is not null)
            {
                output.WriteLine($"       {new string(' ', width)}  -> {result.Hint}");
            }
        }

        var failed = results.Count(result => result.Status == CheckStatus.Failed);
        output.WriteLine();
        output.WriteLine(failed == 0 ? "Ошибок нет." : $"Ошибок: {failed}.");

        return failed == 0 ? 0 : 1;
    }

    /// <summary>The Windows console shows UTF-8 Cyrillic only once asked to.</summary>
    public static void UseUtf8Console() => Console.OutputEncoding = Encoding.UTF8;

    private static string Marker(CheckStatus status) => status switch
    {
        CheckStatus.Passed => " OK ",
        CheckStatus.Failed => "FAIL",
        _ => "SKIP",
    };
}
