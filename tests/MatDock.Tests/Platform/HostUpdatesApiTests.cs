using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MatDock.Core.Entities;
using MatDock.Core.Operations;
using MatDock.Core.Security;
using MatDock.Core.Updates;
using MatDock.Web.Api;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// The updates of the host over <c>/api/v1/host</c> (what a launcher like MatOS shows in its own look): the last check, a new one, the upgrade of every
/// package followed to its end, a run read from the host and a restart of the host that needs a confirmation. A read key starts nothing.
/// </summary>
public sealed class HostUpdatesApiTests : IClassFixture<HostUpdatesApiTests.Site>
{
    private const string HostAnswer = """
        os|Debian GNU/Linux 13 (trixie)
        lists|1794193370
        reboot|1
        Inst docker-ce [5:29.9.2-1~debian.13~trixie] (5:29.9.3-1~debian.13~trixie Docker CE:trixie [amd64])
        Inst vim-tiny [2:9.1.1230-2+deb13u1] (2:9.1.1230-2+deb13u2 Debian-Security:13/stable-security [amd64]) []
        Inst tzdata [2026b-0+deb13u1] (2026f-0+deb13u1 Debian:13-updates/stable-updates [all])
        """;

    public sealed class Site : IDisposable
    {
        public Site()
        {
            HostUpdatesApi.PollInterval = TimeSpan.FromMilliseconds(20);
            App = new MatDockFactory();
            EnvId = App.AddLocalEnvironment("apt-host");
            App.Hosts.Respond = command =>
                command.Contains("chroot /host", StringComparison.Ordinal) ? HostAnswer
                : command.Contains("tail -n", StringComparison.Ordinal) ? "exit|0\nReading package lists...\nSetting up vim-tiny (2:9.1.1230-2+deb13u2) ..."
                : null;
            using var scope = App.Services.CreateScope();
            ReadKey = scope.ServiceProvider.GetRequiredService<ApiKeyService>().CreateAsync("host-read", ApiKeyScope.Read, null).GetAwaiter().GetResult().Key!;
        }

        public MatDockFactory App { get; }
        public long EnvId { get; }
        public string ReadKey { get; }
        public HostUpdateCache Cache => App.Services.GetRequiredService<HostUpdateCache>();

        public void Dispose() => App.Dispose();
    }

    private readonly Site _site;

    public HostUpdatesApiTests(Site site) => _site = site;

    private HttpClient Full => _site.App.Api(MatDockFactory.EngineKey);

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private async Task<JsonElement> EndAsync(HttpResponseMessage accepted)
    {
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var id = (await JsonAsync(accepted)).GetProperty("operationId").GetString()!;
        await _site.App.Services.GetRequiredService<OperationRegistry>().WaitAsync(id);
        return await JsonAsync(await Full.GetAsync("/api/v1/operations/" + id));
    }

    private List<string> Commands()
    {
        lock (_site.App.Hosts.Commands)
        {
            return _site.App.Hosts.Commands.ToList();
        }
    }

    [Fact]
    public async Task A_check_refreshes_the_lists_and_the_view_has_the_counts()
    {
        var end = await EndAsync(await Full.PostAsync("/api/v1/host/updates/check", null));

        Assert.Equal("succeeded", end.GetProperty("status").GetString());
        Assert.Contains(Commands(), c => c.Contains("chroot /host", StringComparison.Ordinal) && c.Contains("REFRESH=1", StringComparison.Ordinal));

        var view = await JsonAsync(await _site.App.Api(_site.ReadKey).GetAsync("/api/v1/host/updates"));
        Assert.Equal("apt-host", view.GetProperty("environment").GetString());
        Assert.True(view.GetProperty("supported").GetBoolean());
        Assert.True(view.GetProperty("apt").GetBoolean());
        Assert.Equal("Debian GNU/Linux 13 (trixie)", view.GetProperty("os").GetString());
        Assert.Equal(3, view.GetProperty("pending").GetInt32());
        Assert.Equal(1, view.GetProperty("security").GetInt32());
        Assert.Equal("29.9.3", view.GetProperty("dockerTarget").GetString());
        Assert.True(view.GetProperty("rebootRequired").GetBoolean());
        Assert.Equal(JsonValueKind.String, view.GetProperty("checkedAt").ValueKind);
        Assert.Contains(view.GetProperty("packages").EnumerateArray(), p => p.GetProperty("name").GetString() == "vim-tiny" && p.GetProperty("security").GetBoolean());
    }

    [Fact]
    public async Task The_upgrade_of_every_package_runs_on_the_hosts_systemd_and_is_followed_to_its_end()
    {
        await EndAsync(await Full.PostAsync("/api/v1/host/updates/check", null));

        var accepted = await Full.PostAsync("/api/v1/host/updates/apply", null);
        var unit = (await JsonAsync(accepted)).GetProperty("unit").GetString()!;
        Assert.True(HostUpdateCommands.IsValidUnitName(unit));
        var end = await EndAsync(accepted);

        Assert.Equal("succeeded", end.GetProperty("status").GetString());
        Assert.Contains("Setting up vim-tiny", end.GetProperty("output").GetString());
        Assert.Equal(0, end.GetProperty("result").GetProperty("exitCode").GetInt32());
        Assert.True(end.GetProperty("result").GetProperty("rebootRequired").GetBoolean());
        var start = Assert.Single(Commands(), c => c.Contains("systemd-run", StringComparison.Ordinal) && c.Contains(unit, StringComparison.Ordinal));
        Assert.Contains("apt-get upgrade -y -q --with-new-pkgs", start);
        Assert.DoesNotContain("dist-upgrade", start);
        Assert.Contains("--force-confold", start);

        var view = await JsonAsync(await Full.GetAsync("/api/v1/host/updates"));
        Assert.Equal(unit, view.GetProperty("lastRun").GetProperty("unit").GetString());
        Assert.True(view.GetProperty("lastRun").GetProperty("finished").GetBoolean());

        var run = await JsonAsync(await Full.GetAsync($"/api/v1/host/updates/runs/{unit}"));
        Assert.True(run.GetProperty("finished").GetBoolean());
        Assert.Equal(0, run.GetProperty("exitCode").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await Full.GetAsync("/api/v1/host/updates/runs/rm -rf")).StatusCode);
    }

    [Fact]
    public async Task Only_docker_takes_the_docker_packages()
    {
        await EndAsync(await Full.PostAsync("/api/v1/host/updates/check", null));

        var end = await EndAsync(await Full.PostAsJsonAsync("/api/v1/host/updates/apply", new { scope = "docker" }));

        Assert.Equal("succeeded", end.GetProperty("status").GetString());
        Assert.Contains(Commands(), c => c.Contains("install -y -q --only-upgrade", StringComparison.Ordinal) && c.Contains(" docker-ce", StringComparison.Ordinal)
                                         && !c.Contains("vim-tiny", StringComparison.Ordinal));
        Assert.Equal(HttpStatusCode.BadRequest, (await Full.PostAsJsonAsync("/api/v1/host/updates/apply", new { scope = "kernel" })).StatusCode);
    }

    [Fact]
    public async Task A_restart_needs_the_confirmation_and_a_read_key_starts_nothing()
    {
        var reader = _site.App.Api(_site.ReadKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync("/api/v1/host/updates/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync("/api/v1/host/updates/apply", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/v1/host/reboot", new { confirm = "reboot" })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await Full.PostAsync("/api/v1/host/reboot", null)).StatusCode);
        Assert.DoesNotContain(Commands(), c => c.Contains("systemctl reboot", StringComparison.Ordinal));

        var accepted = await Full.PostAsJsonAsync("/api/v1/host/reboot", new { confirm = "reboot" });

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        var reboot = Assert.Single(Commands(), c => c.Contains("systemctl reboot", StringComparison.Ordinal));
        Assert.Contains("nsenter -t 1", reboot);
        Assert.Contains($"--on-active={HostUpdateCommands.RebootDelaySeconds}s", reboot);
        Assert.Equal(JsonValueKind.String, (await JsonAsync(await Full.GetAsync("/api/v1/host/updates"))).GetProperty("rebootRequestedAt").ValueKind);
    }

    [Fact]
    public async Task Nothing_is_installed_before_a_check_and_a_host_without_apt_is_said_so()
    {
        using var app = new MatDockFactory();
        app.AddLocalEnvironment("fresh");
        app.Hosts.Respond = command => command.Contains("chroot /host", StringComparison.Ordinal) ? "os|Alpine Linux v3.22\nnoapt|\n" : null;
        var api = app.Api(MatDockFactory.EngineKey);

        var before = await JsonAsync(await api.GetAsync("/api/v1/host/updates"));
        Assert.Equal(JsonValueKind.Null, before.GetProperty("checkedAt").ValueKind);
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync("/api/v1/host/updates/apply", null)).StatusCode);

        var accepted = await api.PostAsync("/api/v1/host/updates/check", null);
        await app.Services.GetRequiredService<OperationRegistry>().WaitAsync((await JsonAsync(accepted)).GetProperty("operationId").GetString()!);

        var view = await JsonAsync(await api.GetAsync("/api/v1/host/updates"));
        Assert.False(view.GetProperty("apt").GetBoolean());
        Assert.Equal("No apt on this host.", view.GetProperty("summary").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync("/api/v1/host/updates/apply", null)).StatusCode);
        Assert.DoesNotContain(app.Hosts.Commands, c => c.Contains("systemd-run", StringComparison.Ordinal));
    }
}
