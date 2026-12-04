using System.Net;
using System.Security.Cryptography;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Ssh;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace MatDock.Tests.Platform;

/// <summary>
/// The whole app in memory, on its own empty data directory, without background services and without Docker: the hosts answer through
/// <see cref="Connection"/> and <see cref="Hosts"/> (a canned <c>docker ps</c>). <see cref="ApiKey"/> is <c>MAT_API_KEY</c> and <see cref="EngineKey"/>
/// the key of <c>/api/v1</c> (<c>MatDock__Api__Key</c>), each unless switched off; with an <c>authority</c> the sign-in through MatIdentity is on, with
/// a fixed OpenID configuration so that no MatIdentity has to run. Program reads its settings from environment variables, so the test classes run
/// one after the other (DisableTestParallelization). In Development MatDock seeds the administrator <c>admin@example.com</c> / <c>Start12345</c> (the test account of every Mat app).
/// </summary>
public class MatDockFactory : WebApplicationFactory<Program>
{
    public const string ApiKey = "platform-key-0123456789";
    public const string EngineKey = "engine-key-0123456789";

    /// <summary>The id of every test instance (the suffix of its cookie names).</summary>
    public const string InstanceId = "7e57c00c";
    public const string Admin = "admin@example.com";
    public const string AdminPassword = "Start12345";

    /// <summary>The key MatIdentity signs with in the tests (made here, no network); it is in the fixed OpenID configuration's keys.</summary>
    public static readonly SigningCredentials SigningCredentials = NewCredentials("test-key");

    /// <summary>An RSA key of its own (another identity provider, or a forger).</summary>
    public static SigningCredentials NewCredentials(string keyId)
        => new(new RsaSecurityKey(RSA.Create(2048)) { KeyId = keyId }, SecurityAlgorithms.RsaSha256);

    private static readonly string[] Variables =
    [
        "MatDock__DataPath", "MatDock__Api__Key", "MatDock__Admin__Seed", "MatDock__Environments__EnsureLocal",
        MatPlatformSettings.ApiKeyVariable, MatPlatformSettings.AuthorityVariable, MatPlatformSettings.ClientIdVariable,
        MatPlatformSettings.ClientSecretVariable, MatPlatformSettings.InternalUrlVariable,
        MatSmtpSettings.HostVariable, MatSmtpSettings.PortVariable, MatSmtpSettings.UsernameVariable, MatSmtpSettings.PasswordVariable,
        MatSmtpSettings.FromVariable, MatSmtpSettings.TlsVariable,
    ];

    /// <summary>The MATSMTP_* variables of this factory (empty = none).</summary>
    protected virtual IReadOnlyDictionary<string, string> MatSmtp => new Dictionary<string, string>();

    private readonly string _data = Path.Combine(Path.GetTempPath(), "matdock-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string? _authority;
    private readonly bool _reachable;
    private readonly bool _platformKey;
    private readonly bool _engineKey;

    public MatDockFactory()
        : this(platformKey: true, engineKey: true, authority: null)
    {
    }

    protected MatDockFactory(bool platformKey, bool engineKey, string? authority, bool reachable = true)
    {
        _platformKey = platformKey;
        _engineKey = engineKey;
        _authority = authority;
        _reachable = reachable;
        Directory.CreateDirectory(_data);
        // One id for every test instance, so the tests know the names of its cookies (<see cref="SignIn.SessionCookie"/>).
        Directory.CreateDirectory(Path.Combine(_data, "config"));
        File.WriteAllText(Path.Combine(_data, "config", "instance-id"), InstanceId);
        SetVariables();
    }

    /// <summary>The Docker hosts as the platform tiles see them (images, disk, prune).</summary>
    public FakeConnectionService Connection { get; } = new();

    /// <summary>What <c>docker ps -a</c> answers on every host.</summary>
    public FakeHostSessionFactory Hosts { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        // Program reads them before the host is built; again, in case another factory changed them meanwhile.
        SetVariables();

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            services.RemoveAll<IEnvironmentConnectionService>();
            services.AddSingleton<IEnvironmentConnectionService>(Connection);
            services.RemoveAll<IHostSessionFactory>();
            services.AddSingleton<IHostSessionFactory>(Hosts);

            if (_authority is not null && _reachable)
            {
                var configuration = new OpenIdConnectConfiguration
                {
                    Issuer = _authority,
                    AuthorizationEndpoint = _authority + "/connect/authorize",
                    TokenEndpoint = _authority + "/connect/token",
                    EndSessionEndpoint = _authority + "/connect/logout",
                };
                configuration.SigningKeys.Add(SigningCredentials.Key);

                services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
                services.PostConfigure<JwtBearerOptions>(MatApiAccess.BearerScheme, options =>
                {
                    options.Configuration = configuration;
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                });
            }
        });
    }

    /// <summary>A browser that keeps cookies and does not follow redirects (the tests look at every step).</summary>
    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>A browser that already has <paramref name="cookies"/>.</summary>
    public HttpClient Browser(CookieContainer cookies)
    {
        _ = Server;
        return new HttpClient(new CookieContainerHandler(cookies) { InnerHandler = Server.CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
    }

    /// <summary>A caller with <paramref name="key"/> (default: <see cref="ApiKey"/>, like Mattiverse).</summary>
    public HttpClient Api(string key = ApiKey)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add("X-Api-Key", key);
        return client;
    }

    /// <summary>Works with the database of the app (only in the tests; the web layer asks the services).</summary>
    public T Db<T>(Func<MatDockDbContext, T> work)
    {
        using var scope = Services.CreateScope();
        return work(scope.ServiceProvider.GetRequiredService<MatDockDbContext>());
    }

    /// <summary>An HttpContext with the services of the app, for <see cref="MatIdentitySignIn.CompleteSignInAsync"/> without a running MatIdentity.</summary>
    public static DefaultHttpContext Context(IServiceScope scope)
    {
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost");
        return http;
    }

    /// <summary>A local environment (the host's Docker socket), online.</summary>
    public long AddLocalEnvironment(string name = "local")
        => Db(db =>
        {
            var env = new DockerEnvironment { Name = name, ConnectionType = ConnectionType.Local, Status = EnvironmentStatus.Online, IsEnabled = true };
            db.Environments.Add(env);
            db.SaveChanges();
            return env.Id;
        });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        foreach (var variable in Variables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_data, recursive: true);
        }
        catch (IOException)
        {
            // SQLite may hold the file a moment longer; the temp folder is cleaned up later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void SetVariables()
    {
        Environment.SetEnvironmentVariable("MatDock__DataPath", _data);
        Environment.SetEnvironmentVariable("MatDock__Admin__Seed", null);
        Environment.SetEnvironmentVariable("MatDock__Environments__EnsureLocal", null);
        Environment.SetEnvironmentVariable("MatDock__Api__Key", _engineKey ? EngineKey : null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ApiKeyVariable, _platformKey ? ApiKey : null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.AuthorityVariable, _authority);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientIdVariable, null);
        Environment.SetEnvironmentVariable(MatPlatformSettings.ClientSecretVariable, _authority is null ? null : "test-secret");
        Environment.SetEnvironmentVariable(MatPlatformSettings.InternalUrlVariable, null);
        foreach (var variable in new[] { MatSmtpSettings.HostVariable, MatSmtpSettings.PortVariable, MatSmtpSettings.UsernameVariable,
                     MatSmtpSettings.PasswordVariable, MatSmtpSettings.FromVariable, MatSmtpSettings.TlsVariable })
        {
            Environment.SetEnvironmentVariable(variable, MatSmtp.TryGetValue(variable, out var value) ? value : null);
        }
    }
}

/// <summary>Without <c>MAT_API_KEY</c>, but with the engine key: the platform endpoints take the engine key.</summary>
public sealed class EngineKeyOnlyFactory() : MatDockFactory(platformKey: false, engineKey: true, authority: null);

/// <summary>Neither <c>MAT_API_KEY</c> nor an engine key: the protected part answers 401 to everyone, /api/v1 answers 503 as before.</summary>
public sealed class NoKeyFactory() : MatDockFactory(platformKey: false, engineKey: false, authority: null);

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> (a MatIdentity that does not have to run).</summary>
public sealed class IdentityFactory() : MatDockFactory(platformKey: true, engineKey: true, authority: Authority)
{
    public const string Authority = "http://identity.test";
}

/// <summary>With <c>MATIDENTITY_AUTHORITY</c> at an address where nobody answers (MatIdentity is down).</summary>
public sealed class UnreachableIdentityFactory() : MatDockFactory(platformKey: true, engineKey: true, authority: "http://127.0.0.1:9", reachable: false);

/// <summary>Docker on every host, without Docker: <c>docker ps -a</c> answers <see cref="Containers"/>, everything else succeeds with no output.</summary>
public sealed class FakeHostSessionFactory : IHostSessionFactory
{
    /// <summary>The lines of <c>docker ps -a --format '{{json .}}'</c>.</summary>
    public List<string> Containers { get; } = [];

    /// <summary>Every command that was run on a host, in order (what the app really asked Docker to do).</summary>
    public List<string> Commands { get; } = [];

    /// <summary>When set: the output of a command (null = the default answer), so a test can make Docker say something else, also depending on what ran before.</summary>
    public Func<string, string?>? Respond { get; set; }

    /// <summary>When set and true for a command, the command fails (exit status 1, the answer as its error).</summary>
    public Func<string, bool>? Fails { get; set; }

    /// <summary>When set and not null for a command, the command exits 1 with this error and still prints its answer (Docker's way when it found only a part).</summary>
    public Func<string, string?>? PartlyFails { get; set; }

    /// <summary>When true, a command that streams (<c>BufferOutput = false</c>) reads its answer from <see cref="IHostCommand.OutputStream"/> too (off by default: the
    /// tests from before saw an empty stream there).</summary>
    public bool StreamResults { get; set; }

    /// <summary>What the commands got on stdin, in order (UTF-8), once their input was closed.</summary>
    public List<string> Inputs { get; } = [];

    public IHostSession Create(SshConnectionSettings settings) => new Session(this);

    private sealed class Session(FakeHostSessionFactory hosts) : IHostSession
    {
        public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

        public IHostCommand CreateCommand(string command)
        {
            lock (hosts.Commands)
            {
                hosts.Commands.Add(command);
            }

            var result = hosts.Respond?.Invoke(command)
                ?? (command.Contains(" ps -a", StringComparison.Ordinal) ? string.Join("\n", hosts.Containers) : string.Empty);
            return new Command(result, hosts.Fails?.Invoke(command) == true, hosts, hosts.PartlyFails?.Invoke(command));
        }

        public void Dispose()
        {
        }
    }

    private sealed class Command(string result, bool fails, FakeHostSessionFactory hosts, string? partError = null) : IHostCommand
    {
        private Stream? _output;

        public TimeSpan CommandTimeout { get; set; }

        public int? ExitStatus => fails || partError is not null ? 1 : 0;

        public string Error => fails ? (string.IsNullOrEmpty(result) ? "simulated failure" : result) : partError ?? string.Empty;

        public string Result => fails ? string.Empty : result;

        public Stream OutputStream => _output ??= hosts.StreamResults && !fails ? new MemoryStream(System.Text.Encoding.UTF8.GetBytes(result)) : new MemoryStream();

        public bool BufferOutput { get; set; }

        public string Execute() => result;

        public Task ExecuteAsync(CancellationToken ct) => Task.CompletedTask;

        public IAsyncResult BeginExecute() => Task.CompletedTask;

        public Stream CreateInputStream() => new RecordingStream(hosts.Inputs);

        public void EndExecute(IAsyncResult asyncResult)
        {
        }

        public void Dispose() => _output?.Dispose();
    }

    /// <summary>A stdin that writes down what it got when it is closed.</summary>
    private sealed class RecordingStream(List<string> inputs) : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (inputs)
                {
                    inputs.Add(System.Text.Encoding.UTF8.GetString(ToArray()));
                }
            }

            base.Dispose(disposing);
        }
    }
}
