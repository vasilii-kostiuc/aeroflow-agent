using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace AeroFlow.Agent.Diagnostics;

/// <summary>
/// Checks an installed agent end to end (task 041): configuration, the broker's CA
/// certificate, the broker, core and the token, the cache and the player, optionally
/// the sound. It only reads: it does not consume commands or publish anything, so
/// it can run next to a working agent. Results are returned, not printed, so the
/// console command and other callers present them their own way.
/// </summary>
public sealed class InstallationCheck
{
    public const string Configuration = "Конфигурация";
    public const string CaCertificate = "Сертификат CA";
    public const string Broker = "Брокер";
    public const string Core = "Core";
    public const string Cache = "Кэш";
    public const string Player = "Плеер";
    public const string Sound = "Звук";

    private static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(10);

    private readonly AgentOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;
    private readonly HttpClient _http;
    private readonly IPlayerProcessRunner _player;

    public InstallationCheck(IOptions<AgentOptions> options, IConfiguration configuration, IHostEnvironment environment, HttpClient http, IPlayerProcessRunner player)
    {
        _options = options.Value;
        _configuration = configuration;
        _environment = environment;
        _http = http;
        _player = player;
    }

    public async Task<IReadOnlyList<CheckResult>> RunAsync(bool withSound, CancellationToken cancellationToken)
    {
        var results = new List<CheckResult> { CheckConfiguration() };

        var ca = CheckCaCertificate();
        results.Add(ca);
        results.Add(ca.Status == CheckStatus.Failed
            ? CheckResult.Skipped(Broker, "не проверялся: сертификат CA не прочитан")
            : await CheckBrokerAsync(cancellationToken));

        results.Add(await CheckCoreAsync(cancellationToken));
        results.Add(CheckCache());

        var player = CheckPlayer();
        results.Add(player);
        if (withSound)
        {
            results.Add(player.Status == CheckStatus.Passed
                ? await CheckSoundAsync(cancellationToken)
                : CheckResult.Skipped(Sound, "не проверялся: плеер не готов"));
        }

        return results;
    }

    public CheckResult CheckConfiguration()
    {
        var files = (_configuration as IConfigurationRoot)?.Providers
            .OfType<FileConfigurationProvider>()
            .Select(provider => provider.Source.FileProvider?.GetFileInfo(provider.Source.Path ?? ""))
            .Where(file => file is { Exists: true })
            .Select(file => file!.PhysicalPath ?? file.Name)
            .ToList() ?? [];

        var detail = $"окружение {_environment.EnvironmentName}; файлы: {(files.Count > 0 ? string.Join(", ", files) : "нет")}; "
            + $"брокер {DescribeBroker()}; core {_options.CoreBaseUrl}";
        if (_options.Simulate)
        {
            detail += "; режим Simulate";
        }

        return CheckResult.Passed(Configuration, detail);
    }

    public CheckResult CheckCaCertificate()
    {
        if (!Uri.TryCreate(_options.AmqpUri, UriKind.Absolute, out var amqp) || amqp.Scheme != "amqps")
        {
            return CheckResult.Skipped(CaCertificate, "брокер без TLS");
        }

        if (string.IsNullOrEmpty(_options.BrokerCaCertPath))
        {
            return CheckResult.Passed(CaCertificate, "не задан: сертификат брокера проверяется по системному хранилищу");
        }

        var path = Path.GetFullPath(_options.BrokerCaCertPath);
        const string hint = "Скопируйте ca.crt с сервера (deploy/README.md, раздел Agent) и укажите путь к нему в BrokerCaCertPath.";
        if (!File.Exists(path))
        {
            return CheckResult.Failed(CaCertificate, $"{path}: файл не найден", hint);
        }

        try
        {
            using var ca = X509CertificateLoader.LoadCertificateFromFile(path);
            if (ca.NotAfter < DateTime.Now)
            {
                return CheckResult.Failed(CaCertificate, $"{path}: срок действия истёк {ca.NotAfter:yyyy-MM-dd}", hint);
            }

            return CheckResult.Passed(CaCertificate, $"{path}: {ca.Subject}, действует до {ca.NotAfter:yyyy-MM-dd}");
        }
        catch (CryptographicException exception)
        {
            return CheckResult.Failed(CaCertificate, $"{path}: не сертификат ({exception.Message})", hint);
        }
    }

    public async Task<CheckResult> CheckBrokerAsync(CancellationToken cancellationToken)
    {
        ConnectionFactory factory;
        try
        {
            factory = new ConnectionFactory
            {
                Uri = new Uri(_options.AmqpUri),
                ClientProvidedName = "aeroflow-agent check",
                AutomaticRecoveryEnabled = false,
                RequestedConnectionTimeout = NetworkTimeout,
                HandshakeContinuationTimeout = NetworkTimeout,
            };
        }
        catch (UriFormatException exception)
        {
            return CheckResult.Failed(Broker, $"AmqpUri не разобран: {exception.Message}", "Формат: amqps://aeroflow-agent:<пароль>@<домен>:5671/%2f");
        }

        BrokerTls.Configure(factory, _options.BrokerCaCertPath);
        var target = DescribeBroker();
        try
        {
            await using var connection = await factory.CreateConnectionAsync(cancellationToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);
            // Passive: only asks whether the queue exists and is accessible, takes no messages.
            await channel.QueueDeclarePassiveAsync(_options.CommandsQueue, cancellationToken);

            return CheckResult.Passed(Broker, $"{target}: подключение и доступ к {_options.CommandsQueue} в порядке");
        }
        catch (Exception exception) when (exception is BrokerUnreachableException or OperationInterruptedException or AuthenticationException or IOException or TimeoutException)
        {
            var (detail, hint) = ExplainBrokerFailure(exception, _options.CommandsQueue);
            return CheckResult.Failed(Broker, $"{target}: {detail}", hint);
        }
    }

    /// <summary>
    /// Turns a client exception into the reason an installer can act on. The client
    /// wraps the cause (BrokerUnreachableException and the like), so the whole chain
    /// is searched.
    /// </summary>
    public static (string Detail, string? Hint) ExplainBrokerFailure(Exception exception, string queue)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AuthenticationFailureException:
                    return ("брокер не принял логин или пароль",
                        "В AmqpUri нужны пользователь aeroflow-agent и AGENT_RABBITMQ_PASSWORD из .env сервера.");
                case AuthenticationException:
                    return ($"сертификат брокера не принят ({current.Message})",
                        "Нужен ca.crt этого сервера в BrokerCaCertPath, а адрес в AmqpUri должен совпадать с доменом сервера.");
                case OperationInterruptedException { ShutdownReason.ReplyCode: 404 }:
                    return ($"очереди {queue} на брокере нет", "Проверьте vhost в конце AmqpUri: на сервере это /%2f.");
                case OperationInterruptedException { ShutdownReason.ReplyCode: 403 }:
                    return ($"нет прав на очередь {queue}", "Права пользователю агента выдаёт deploy.sh на сервере.");
                case SocketException:
                    return ($"брокер недоступен ({current.Message})",
                        "Проверьте адрес и порт в AmqpUri и что порт открыт: на сервере это 5671.");
            }
        }

        return (exception.GetBaseException().Message, null);
    }

    /// <summary>
    /// Asks core for an asset that does not exist, with the token and without it.
    /// Without the token core must refuse (401): that proves the address leads to
    /// core's /internal and not to some other site. With the token it must get past
    /// the check and report the asset missing (404): the token is accepted.
    /// </summary>
    public async Task<CheckResult> CheckCoreAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(_options.CoreToken))
        {
            return CheckResult.Failed(Core, "CoreToken не задан", "CoreToken — AGENT_TOKEN из .env сервера.");
        }

        Uri url;
        try
        {
            url = new Uri(new Uri(_options.CoreBaseUrl), CoreDownload.FilePath(Guid.NewGuid()));
        }
        catch (UriFormatException exception)
        {
            return CheckResult.Failed(Core, $"CoreBaseUrl не разобран: {exception.Message}", "Формат: https://<домен>/");
        }

        try
        {
            var withToken = await StatusAsync(url, CoreDownload.Authorization(_options.CoreToken), cancellationToken);
            var withoutToken = await StatusAsync(url, authorization: null, cancellationToken);

            return InterpretCore(_options.CoreBaseUrl, withToken, withoutToken);
        }
        catch (HttpRequestException exception)
        {
            var tls = exception.InnerException is AuthenticationException;
            return CheckResult.Failed(Core, $"{_options.CoreBaseUrl}: core недоступен ({exception.GetBaseException().Message})",
                tls ? "Сертификат сайта не принят: проверьте адрес в CoreBaseUrl." : "Проверьте адрес в CoreBaseUrl и доступ в интернет.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CheckResult.Failed(Core, $"{_options.CoreBaseUrl}: нет ответа за {NetworkTimeout.TotalSeconds} с",
                "Проверьте адрес в CoreBaseUrl и доступ в интернет.");
        }
    }

    public static CheckResult InterpretCore(string target, HttpStatusCode withToken, HttpStatusCode withoutToken)
    {
        if (withoutToken is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        {
            return CheckResult.Failed(Core, $"{target}: без токена ответ {(int)withoutToken} вместо 401 — адрес ведёт не к core",
                "CoreBaseUrl — адрес сервера AeroFlow с / в конце: https://<домен>/");
        }

        return withToken switch
        {
            HttpStatusCode.NotFound => CheckResult.Passed(Core, $"{target}: core доступен, токен принят"),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                CheckResult.Failed(Core, $"{target}: core не принял токен", "CoreToken — AGENT_TOKEN из .env сервера."),
            _ => CheckResult.Failed(Core, $"{target}: с токеном неожиданный ответ {(int)withToken}"),
        };
    }

    public CheckResult CheckCache()
    {
        var path = Path.GetFullPath(_options.CacheDir);
        var relative = Path.IsPathRooted(_options.CacheDir) ? "" : " (от текущего каталога)";
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, $".check-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);

            return CheckResult.Passed(Cache, $"{path}{relative}: запись возможна");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CheckResult.Failed(Cache, $"{path}{relative}: {exception.Message}",
                "Задайте в CacheDir абсолютный путь к папке, куда агент может писать.");
        }
    }

    public CheckResult CheckPlayer()
    {
        if (_options.Simulate)
        {
            return CheckResult.Skipped(Player, "режим Simulate: звук не воспроизводится");
        }

        var executable = PlayerCommandLine.Split(_options.PlayerCommand).FirstOrDefault();
        if (executable is null)
        {
            return CheckResult.Failed(Player, "PlayerCommand пуст", "По умолчанию: ffplay -nodisp -autoexit -loglevel error {file}");
        }

        var resolved = ResolveExecutable(executable, Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows());

        return resolved is not null
            ? CheckResult.Passed(Player, resolved)
            : CheckResult.Failed(Player, $"{executable} не найден",
                "На Linux поставьте пакет ffmpeg; на Windows положите сборку ffmpeg в PATH или укажите полный путь к ffplay.exe в PlayerCommand (путь с пробелами — в кавычках).");
    }

    /// <summary>
    /// Finds the player the way the process start does: a path as given, a bare name
    /// in PATH. On Windows a name without an extension also matches name.exe.
    /// </summary>
    public static string? ResolveExecutable(string executable, string? pathVariable, bool windows)
    {
        IEnumerable<string> Candidates(string path) =>
            windows && !Path.HasExtension(path) ? [path, path + ".exe"] : [path];

        if (executable.Contains(Path.DirectorySeparatorChar) || executable.Contains(Path.AltDirectorySeparatorChar))
        {
            return Candidates(Path.GetFullPath(executable)).FirstOrDefault(File.Exists);
        }

        return (pathVariable ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => Candidates(Path.Combine(directory, executable)))
            .FirstOrDefault(File.Exists);
    }

    public async Task<CheckResult> CheckSoundAsync(CancellationToken cancellationToken)
    {
        var file = Path.Combine(Path.GetTempPath(), $"aeroflow-agent-check-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(file, TestSignal.Wav(), cancellationToken);
        try
        {
            var exitCode = await _player.PlayAsync(file, cancellationToken);

            return exitCode == 0
                ? CheckResult.Passed(Sound, "тестовый сигнал проигран — его должно быть слышно")
                : CheckResult.Failed(Sound, $"плеер завершился с кодом {exitCode}", "Проверьте аудиовыход и PlayerCommand.");
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return CheckResult.Failed(Sound, $"плеер не запустился ({exception.Message})", "Проверьте PlayerCommand.");
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task<HttpStatusCode> StatusAsync(Uri url, System.Net.Http.Headers.AuthenticationHeaderValue? authorization, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(NetworkTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Authorization = authorization } };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);

        return response.StatusCode;
    }

    /// <summary>The broker address without the password.</summary>
    private string DescribeBroker()
    {
        if (!Uri.TryCreate(_options.AmqpUri, UriKind.Absolute, out var uri))
        {
            return "(AmqpUri не разобран)";
        }

        var user = uri.UserInfo.Split(':')[0];
        var port = uri.IsDefaultPort || uri.Port < 0 ? (uri.Scheme == "amqps" ? 5671 : 5672) : uri.Port;

        return $"{uri.Scheme}://{(user.Length > 0 ? user + "@" : "")}{uri.Host}:{port}";
    }
}
