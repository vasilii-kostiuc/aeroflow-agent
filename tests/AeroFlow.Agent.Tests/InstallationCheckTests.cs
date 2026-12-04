using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AeroFlow.Agent.Audio;
using AeroFlow.Agent.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace AeroFlow.Agent.Tests;

public sealed class InstallationCheckTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"aeroflow-agent-check-tests-{Guid.NewGuid()}");

    public InstallationCheckTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public async Task CoreIsFineWhenItRefusesWithoutTokenAndAcceptsTheToken()
    {
        var result = await Check(core: CoreResponding(withToken: HttpStatusCode.NotFound, withoutToken: HttpStatusCode.Unauthorized))
            .CheckCoreAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Passed, result.Status);
    }

    [Fact]
    public async Task CoreRejectingTheTokenFails()
    {
        var result = await Check(core: CoreResponding(withToken: HttpStatusCode.Unauthorized, withoutToken: HttpStatusCode.Unauthorized))
            .CheckCoreAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("AGENT_TOKEN", result.Hint);
    }

    [Fact]
    public async Task AnAddressThatAnswers404WithoutTokenIsNotCore()
    {
        var result = await Check(core: CoreResponding(withToken: HttpStatusCode.NotFound, withoutToken: HttpStatusCode.NotFound))
            .CheckCoreAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("не к core", result.Detail);
    }

    [Fact]
    public async Task UnreachableCoreFails()
    {
        var core = new FakeHttpHandler(_ => throw new HttpRequestException("Connection refused"));

        var result = await Check(core: core).CheckCoreAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("недоступен", result.Detail);
    }

    [Fact]
    public async Task MissingCoreTokenFailsWithoutAsking()
    {
        var core = CoreResponding(HttpStatusCode.NotFound, HttpStatusCode.Unauthorized);

        var result = await Check(options => options.CoreToken = "", core).CheckCoreAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Equal(0, core.Requests);
    }

    [Fact]
    public void BrokerFailuresAreExplained()
    {
        Assert.Contains("логин или пароль",
            InstallationCheck.ExplainBrokerFailure(new BrokerUnreachableException(new AuthenticationFailureException("ACCESS_REFUSED")), "q").Detail);
        Assert.Contains("сертификат",
            InstallationCheck.ExplainBrokerFailure(new BrokerUnreachableException(new AuthenticationException("rejected")), "q").Detail);
        Assert.Contains("недоступен",
            InstallationCheck.ExplainBrokerFailure(new BrokerUnreachableException(new SocketException((int)SocketError.ConnectionRefused)), "q").Detail);
        Assert.Contains("очереди q",
            InstallationCheck.ExplainBrokerFailure(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND")), "q").Detail);
        Assert.Contains("прав",
            InstallationCheck.ExplainBrokerFailure(new OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 403, "ACCESS_REFUSED")), "q").Detail);
    }

    [Fact]
    public async Task ClosedBrokerPortFails()
    {
        var result = await Check(options => options.AmqpUri = "amqp://guest:guest@127.0.0.1:1/").CheckBrokerAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("недоступен", result.Detail);
    }

    [Fact]
    public void CaCertificateIsSkippedWithoutTls() =>
        Assert.Equal(CheckStatus.Skipped, Check(options => options.AmqpUri = "amqp://guest:guest@localhost:5672/").CheckCaCertificate().Status);

    [Fact]
    public void MissingCaCertificateFails()
    {
        var result = Check(Tls(Path.Combine(_dir, "missing.crt"))).CheckCaCertificate();

        Assert.Equal(CheckStatus.Failed, result.Status);
        Assert.Contains("не найден", result.Detail);
    }

    [Fact]
    public void CaCertificateIsRead()
    {
        var path = Path.Combine(_dir, "ca.crt");
        using (var key = RSA.Create(2048))
        {
            var request = new CertificateRequest("CN=Test Broker CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            File.WriteAllText(path, ca.ExportCertificatePem());
        }

        var result = Check(Tls(path)).CheckCaCertificate();

        Assert.Equal(CheckStatus.Passed, result.Status);
        Assert.Contains("Test Broker CA", result.Detail);
    }

    [Fact]
    public void AFileThatIsNotACertificateFails()
    {
        var path = Path.Combine(_dir, "ca.crt");
        File.WriteAllText(path, "not a certificate");

        Assert.Equal(CheckStatus.Failed, Check(Tls(path)).CheckCaCertificate().Status);
    }

    [Fact]
    public void WritableCacheDirectoryPasses() =>
        Assert.Equal(CheckStatus.Passed, Check(options => options.CacheDir = Path.Combine(_dir, "cache")).CheckCache().Status);

    [Fact]
    public void CacheDirectoryThatIsAFileFails()
    {
        var file = Path.Combine(_dir, "file");
        File.WriteAllText(file, "");

        Assert.Equal(CheckStatus.Failed, Check(options => options.CacheDir = file).CheckCache().Status);
    }

    [Fact]
    public void PlayerIsFoundInPath()
    {
        var player = Path.Combine(_dir, "fakeplayer");
        File.WriteAllText(player, "");

        Assert.Equal(player, InstallationCheck.ResolveExecutable("fakeplayer", $"/nonexistent{Path.PathSeparator}{_dir}", windows: false));
        Assert.Equal(player, InstallationCheck.ResolveExecutable(player, pathVariable: null, windows: false));
    }

    [Fact]
    public void OnWindowsANameWithoutExtensionMatchesTheExe()
    {
        var player = Path.Combine(_dir, "fakeplayer.exe");
        File.WriteAllText(player, "");

        Assert.Equal(player, InstallationCheck.ResolveExecutable("fakeplayer", _dir, windows: true));
    }

    [Fact]
    public void MissingPlayerFails() =>
        Assert.Equal(CheckStatus.Failed, Check(options => options.PlayerCommand = "no-such-player-aeroflow {file}").CheckPlayer().Status);

    [Fact]
    public void QuotedPlayerPathWithSpacesIsFound()
    {
        var folder = Path.Combine(_dir, "Program Files");
        Directory.CreateDirectory(folder);
        var player = Path.Combine(folder, "fakeplayer");
        File.WriteAllText(player, "");

        var result = Check(options => options.PlayerCommand = $"\"{player}\" -nodisp {{file}}").CheckPlayer();

        Assert.Equal(CheckStatus.Passed, result.Status);
        Assert.Equal(player, result.Detail);
    }

    [Fact]
    public void PlayerIsSkippedInSimulateMode() =>
        Assert.Equal(CheckStatus.Skipped, Check(options => options.Simulate = true).CheckPlayer().Status);

    [Fact]
    public async Task SoundPlaysAValidWavAndRemovesIt()
    {
        var player = new RecordingPlayer(exitCode: 0);

        var result = await Check(player: player).CheckSoundAsync(CancellationToken.None);

        Assert.Equal(CheckStatus.Passed, result.Status);
        Assert.Equal("RIFF"u8.ToArray(), player.Played![..4]);
        Assert.Equal("WAVE"u8.ToArray(), player.Played[8..12]);
        Assert.False(File.Exists(player.Path));
    }

    [Fact]
    public async Task PlayerExitingWithAnErrorFailsTheSound() =>
        Assert.Equal(CheckStatus.Failed, (await Check(player: new RecordingPlayer(exitCode: 1)).CheckSoundAsync(CancellationToken.None)).Status);

    [Fact]
    public void TestSignalHeaderMatchesItsSize()
    {
        var wav = TestSignal.Wav();

        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal(wav.Length - 44, BitConverter.ToInt32(wav, 40));
    }

    [Fact]
    public async Task ChecksThatDependOnAFailedOneAreSkipped()
    {
        var check = Check(options =>
        {
            options.AmqpUri = "amqps://aeroflow-agent:secret@broker.invalid:5671/%2f";
            options.BrokerCaCertPath = Path.Combine(_dir, "missing.crt");
            options.Simulate = true;
        });

        var results = await check.RunAsync(withSound: true, CancellationToken.None);

        Assert.Equal(
            [InstallationCheck.Configuration, InstallationCheck.CaCertificate, InstallationCheck.Broker, InstallationCheck.Core,
             InstallationCheck.Cache, InstallationCheck.Player, InstallationCheck.Sound],
            results.Select(result => result.Name));
        Assert.Equal(CheckStatus.Failed, Status(results, InstallationCheck.CaCertificate));
        Assert.Equal(CheckStatus.Skipped, Status(results, InstallationCheck.Broker));
        Assert.Equal(CheckStatus.Skipped, Status(results, InstallationCheck.Sound));
    }

    [Fact]
    public void ConfigurationShowsTheFilesButNotThePassword()
    {
        var file = Path.Combine(_dir, "appsettings.json");
        File.WriteAllText(file, "{}");
        var configuration = new ConfigurationBuilder().SetBasePath(_dir).AddJsonFile("appsettings.json").Build();

        var result = Check(options => options.AmqpUri = "amqps://aeroflow-agent:secret@broker.test:5671/%2f", configuration: configuration)
            .CheckConfiguration();

        Assert.Contains(file, result.Detail);
        Assert.Contains("amqps://aeroflow-agent@broker.test:5671", result.Detail);
        Assert.DoesNotContain("secret", result.Detail);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static CheckStatus Status(IEnumerable<CheckResult> results, string name) => results.Single(result => result.Name == name).Status;

    private static Action<AgentOptions> Tls(string caPath) => options =>
    {
        options.AmqpUri = "amqps://aeroflow-agent:secret@broker.test:5671/%2f";
        options.BrokerCaCertPath = caPath;
    };

    private InstallationCheck Check(
        Action<AgentOptions>? configure = null,
        FakeHttpHandler? core = null,
        IPlayerProcessRunner? player = null,
        IConfiguration? configuration = null)
    {
        var options = new AgentOptions { CoreBaseUrl = "http://core.test/", CoreToken = "token", CacheDir = Path.Combine(_dir, "cache") };
        configure?.Invoke(options);

        return new InstallationCheck(
            Options.Create(options),
            configuration ?? new ConfigurationBuilder().Build(),
            new HostingEnvironment { EnvironmentName = "Production" },
            new HttpClient(core ?? CoreResponding(HttpStatusCode.NotFound, HttpStatusCode.Unauthorized)),
            player ?? new RecordingPlayer(exitCode: 0));
    }

    private static FakeHttpHandler CoreResponding(HttpStatusCode withToken, HttpStatusCode withoutToken) =>
        new(request => new HttpResponseMessage(request.Headers.Authorization is null ? withoutToken : withToken));

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class RecordingPlayer(int exitCode) : IPlayerProcessRunner
    {
        public string? Path { get; private set; }

        public byte[]? Played { get; private set; }

        public Task<int> PlayAsync(string filePath, CancellationToken cancellationToken)
        {
            Path = filePath;
            Played = File.ReadAllBytes(filePath);
            return Task.FromResult(exitCode);
        }
    }
}
