using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MatDock.Core.Entities;
using MatDock.Core.Execution;
using MatDock.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// ThixDock and MatDock (apiVersion 15): the sign-in of a device in the browser (<c>/api/v1/device/start</c>, the confirm page, <c>/poll</c>), its key
/// that opens only <c>/api/v1/device</c> and only for an administrator, the environments it sees and the Docker API of one over a WebSocket – against
/// the whole app in memory, whose Docker is <see cref="FakeHostSessionFactory"/>.
/// </summary>
public sealed class DeviceSignInTests : IClassFixture<DeviceSignInTests.Site>
{
    private const string Password = "UserPass123!";

    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            Local = App.AddLocalEnvironment("device-local");
            (Off, ViaBridge) = App.Db(db =>
            {
                var off = new DockerEnvironment { Name = "device-off", ConnectionType = ConnectionType.Ssh, Host = "10.0.0.5", Username = "root", IsEnabled = false };
                var bridge = new DockerEnvironment { Name = "device-via-bridge", ConnectionType = ConnectionType.Bridge, Host = "https://server2:4455/", RemoteEnvironment = "local", IsEnabled = true };
                db.Environments.AddRange(off, bridge);
                db.SaveChanges();
                return (off.Id, bridge.Id);
            });
        }

        public MatDockFactory App { get; }
        public long Local { get; }
        public long Off { get; }
        public long ViaBridge { get; }

        public void Dispose() => App.Dispose();
    }

    private readonly Site _site;

    public DeviceSignInTests(Site site) => _site = site;

    private MatDockFactory App => _site.App;

    // ---------------------------------------------------------------- the sign-in

    [Fact]
    public async Task Start_answers_a_code_to_compare_and_the_address_of_the_confirm_page()
    {
        var start = await StartAsync("ANNA-PC");

        Assert.Matches("^[A-HJKMNP-Z]{4}-[0-9]{4}$", start.UserCode);
        Assert.Equal("http://localhost/Account/Apps/Link?code=" + start.UserCode, start.VerificationUrl);
        Assert.Equal(5, start.Interval);
        Assert.Equal(600, start.ExpiresIn);
        Assert.True(start.DeviceCode.Length >= 40);

        // only the hash of the secret is kept
        var link = App.Db(db => db.DeviceLinks.Single(d => d.UserCode == start.UserCode));
        Assert.NotEqual(start.DeviceCode, link.DeviceCodeHash);
        Assert.Equal(ApiKeyService.Hash(start.DeviceCode), link.DeviceCodeHash);
        Assert.Equal("thixdock", link.Client);
        Assert.Equal("ANNA-PC", link.DeviceName);
    }

    [Fact]
    public async Task The_app_waits_until_the_person_allows_it_then_gets_its_key_once()
    {
        var start = await StartAsync("ANNA-PC");
        var (status, error) = await PollErrorAsync(start.DeviceCode);
        Assert.Equal((HttpStatusCode)428, status);
        Assert.Equal("authorization_pending", error);

        var admin = await SignInAsync(UserRole.Admin);
        var page = await (await admin.GetAsync("/Account/Apps/Link?code=" + start.UserCode.ToLowerInvariant().Replace("-", " "))).Content.ReadAsStringAsync();
        Assert.Contains(start.UserCode, page);
        Assert.Contains("Allow ThixDock on “ANNA-PC”?", page);
        Assert.Contains("?handler=Allow", page);

        var allowed = await DecideAsync(admin, start.UserCode, "Allow");
        Assert.Contains("ThixDock on &quot;ANNA-PC&quot; is connected", allowed);

        using var granted = await PollAsync(start.DeviceCode);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        var answer = await JsonAsync(granted);
        var token = answer.GetProperty("token").GetString()!;
        Assert.StartsWith("mdk_", token);
        Assert.False(string.IsNullOrEmpty(answer.GetProperty("accountName").GetString()));

        // once
        Assert.Equal((HttpStatusCode.BadRequest, "expired_token"), await PollErrorAsync(start.DeviceCode));

        var key = App.Db(db => db.ApiKeys.Single(k => k.KeyHash == ApiKeyService.Hash(token)));
        Assert.Equal(ApiKeyScope.Device, key.Scope);
        Assert.Equal("thixdock", key.Client);
        Assert.Equal("ANNA-PC", key.DeviceName);
        Assert.Equal("ThixDock · ANNA-PC", key.Name);
        Assert.NotNull(key.UserId);

        // the decision is in the activity log, the polls are not
        Assert.True(App.Db(db => db.ActivityEntries.Any(e => e.Action.Contains("AppLink") && e.Message!.Contains("is connected"))));
        Assert.False(App.Db(db => db.ActivityEntries.Any(e => e.Action.Contains("/api/v1/device"))));
    }

    [Fact]
    public async Task A_denied_device_gets_access_denied()
    {
        var start = await StartAsync("DENIED-PC");
        var admin = await SignInAsync(UserRole.Admin);

        Assert.Contains("was not connected", await DecideAsync(admin, start.UserCode, "Deny"));
        Assert.Equal((HttpStatusCode.BadRequest, "access_denied"), await PollErrorAsync(start.DeviceCode));
    }

    [Fact]
    public async Task An_expired_sign_in_is_over_for_the_app_and_the_page()
    {
        var start = await StartAsync("SLOW-PC");
        App.Db(db => db.DeviceLinks.Where(d => d.UserCode == start.UserCode).ExecuteUpdate(s => s.SetProperty(d => d.ExpiresAt, DateTime.UtcNow.AddMinutes(-1))));

        Assert.Equal((HttpStatusCode.BadRequest, "expired_token"), await PollErrorAsync(start.DeviceCode));
        Assert.Equal((HttpStatusCode.BadRequest, "expired_token"), await PollErrorAsync("not-a-device-code"));

        var admin = await SignInAsync(UserRole.Admin);
        var page = await (await admin.GetAsync("/Account/Apps/Link?code=" + start.UserCode)).Content.ReadAsStringAsync();
        Assert.Contains("This code is unknown or has expired", page);
        Assert.DoesNotContain("?handler=Allow", page);
    }

    [Theory]
    [InlineData(UserRole.User)]
    [InlineData(UserRole.Viewer)]
    public async Task Only_an_administrator_may_allow_a_device(UserRole role)
    {
        var start = await StartAsync("USER-PC");
        var person = await SignInAsync(role);

        var page = await (await person.GetAsync("/Account/Apps/Link?code=" + start.UserCode)).Content.ReadAsStringAsync();
        Assert.Contains("Only an administrator of MatDock can connect an app", page);
        Assert.DoesNotContain("?handler=Allow", page);

        // allowed anyway (a hand-made POST): refused, the app still waits
        var response = await PostDecisionAsync(person, start.UserCode, "Allow", page);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Redirect || body.Contains("Only an administrator of MatDock can connect an app"),
            $"{response.StatusCode}: {body}");
        Assert.Equal(((HttpStatusCode)428, "authorization_pending"), await PollErrorAsync(start.DeviceCode));
    }

    [Fact]
    public async Task A_person_has_at_most_twenty_connected_apps()
    {
        var (admin, adminId) = await SignInWithIdAsync(UserRole.Admin);
        App.Db(db =>
        {
            for (var i = 0; i < 20; i++)
            {
                var (_, prefix, hash) = ApiKeyService.NewKey();
                db.ApiKeys.Add(new ApiKey { Name = "ThixDock · PC" + i, Prefix = prefix, KeyHash = hash, Scope = ApiKeyScope.Device, UserId = adminId, Client = "thixdock", DeviceName = "PC" + i });
            }

            return db.SaveChanges();
        });

        var start = await StartAsync("PC-21");
        Assert.Contains("You have 20 connected apps already", await DecideAsync(admin, start.UserCode, "Allow"));
        Assert.Equal(((HttpStatusCode)428, "authorization_pending"), await PollErrorAsync(start.DeviceCode));

        // the same device signing in again replaces its key, so it does not count
        var again = await StartAsync("PC3");
        Assert.Contains("is connected", await DecideAsync(admin, again.UserCode, "Allow"));
    }

    [Fact]
    public async Task Signing_in_again_on_the_same_device_replaces_its_key()
    {
        var admin = await SignInAsync(UserRole.Admin);
        var first = await ConnectAsync(admin, "TWICE-PC");
        var second = await ConnectAsync(admin, "TWICE-PC");

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceGetAsync(first, "/api/v1/device/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await DeviceGetAsync(second, "/api/v1/device/environments")).StatusCode);
    }

    // ---------------------------------------------------------------- the key of a device

    [Fact]
    public async Task The_key_lists_the_environments_with_whether_the_app_can_use_them()
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "LIST-PC");
        using var response = await DeviceGetAsync(token, "/api/v1/device/environments");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);

        Assert.False(string.IsNullOrEmpty(body.GetProperty("accountName").GetString()));
        var environments = body.GetProperty("environments").EnumerateArray().ToDictionary(e => e.GetProperty("name").GetString()!);
        var local = environments["device-local"];
        Assert.Equal(_site.Local, local.GetProperty("id").GetInt64());
        Assert.Equal("local", local.GetProperty("connection").GetString());
        Assert.Equal("unix:///var/run/docker.sock", local.GetProperty("host").GetString());
        Assert.True(local.GetProperty("enabled").GetBoolean());
        Assert.True(local.GetProperty("canConnect").GetBoolean());
        Assert.Equal(JsonValueKind.Null, local.GetProperty("reason").ValueKind);

        var off = environments["device-off"];
        Assert.Equal("ssh", off.GetProperty("connection").GetString());
        Assert.Equal("root@10.0.0.5", off.GetProperty("host").GetString());
        Assert.False(off.GetProperty("canConnect").GetBoolean());
        Assert.Contains("switched off", off.GetProperty("reason").GetString());

        var bridge = environments["device-via-bridge"];
        Assert.Equal("bridge", bridge.GetProperty("connection").GetString());
        Assert.False(bridge.GetProperty("canConnect").GetBoolean());
        Assert.Contains("another MatDock", bridge.GetProperty("reason").GetString());

        // ordered by name, and never a secret
        var names = body.GetProperty("environments").EnumerateArray().Select(e => e.GetProperty("name").GetString()).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.Ordinal), names);
        Assert.DoesNotContain("password", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("/api/v1/status")]
    [InlineData("/api/v1/environments")]
    [InlineData(BridgeProtocol.EnvironmentsPath)]
    [InlineData("/metrics")]
    [InlineData("/mcp")]
    public async Task The_key_of_a_device_opens_nothing_else(string path)
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "NARROW-PC");

        // the MCP server answers POSTs only
        var method = path == "/mcp" ? HttpMethod.Post : HttpMethod.Get;
        HttpRequestMessage Request() => new(method, path)
        {
            Content = method == HttpMethod.Post ? new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json") : null,
        };

        using var bearerRequest = Request();
        bearerRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var bearer = await App.CreateClient().SendAsync(bearerRequest);
        Assert.Equal(HttpStatusCode.Forbidden, bearer.StatusCode);

        using var headerRequest = Request();
        headerRequest.Headers.Add("X-Api-Key", token);
        using var header = await App.CreateClient().SendAsync(headerRequest);
        Assert.Equal(HttpStatusCode.Forbidden, header.StatusCode);
    }

    [Fact]
    public async Task No_other_key_opens_the_api_of_a_device()
    {
        string Make(ApiKeyScope scope)
        {
            using var scopeServices = App.Services.CreateScope();
            return scopeServices.ServiceProvider.GetRequiredService<ApiKeyService>().CreateAsync("other-" + scope, scope, null).GetAwaiter().GetResult().Key!;
        }

        foreach (var key in new[] { MatDockFactory.EngineKey, Make(ApiKeyScope.Full), Make(ApiKeyScope.Read), Make(ApiKeyScope.Bridge) })
        {
            using var response = await DeviceGetAsync(key, "/api/v1/device/environments");
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.False(string.IsNullOrEmpty((await JsonAsync(response)).GetProperty("error").GetString()));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await App.CreateClient().GetAsync("/api/v1/device/environments")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceGetAsync("mdk_unknown0000000000000000000000", "/api/v1/device/environments")).StatusCode);

        // and nobody makes a key of a device by hand
        using var services = App.Services.CreateScope();
        Assert.False((await services.ServiceProvider.GetRequiredService<ApiKeyService>().CreateAsync("by hand", ApiKeyScope.Device, null)).Ok);
    }

    [Fact]
    public async Task A_person_who_is_no_longer_an_administrator_is_refused_at_the_next_call()
    {
        var (admin, adminId) = await SignInWithIdAsync(UserRole.Admin);
        var token = await ConnectAsync(admin, "DEMOTED-PC");
        Assert.Equal(HttpStatusCode.OK, (await DeviceGetAsync(token, "/api/v1/device/environments")).StatusCode);

        App.Db(db => db.Users.Where(u => u.Id == adminId).ExecuteUpdate(s => s.SetProperty(u => u.Role, UserRole.User)));
        using var demoted = await DeviceGetAsync(token, "/api/v1/device/environments");
        Assert.Equal(HttpStatusCode.Forbidden, demoted.StatusCode);
        Assert.Contains("no longer one", (await JsonAsync(demoted)).GetProperty("error").GetString());

        App.Db(db => db.Users.Where(u => u.Id == adminId).ExecuteUpdate(s => s.SetProperty(u => u.Role, UserRole.Admin).SetProperty(u => u.IsActive, false)));
        Assert.Equal(HttpStatusCode.Forbidden, (await DeviceGetAsync(token, "/api/v1/device/environments")).StatusCode);
    }

    [Fact]
    public async Task The_app_disconnects_itself()
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "LEAVING-PC");

        using var request = new HttpRequestMessage(HttpMethod.Delete, "/api/v1/device/key");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.NoContent, (await App.CreateClient().SendAsync(request)).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceGetAsync(token, "/api/v1/device/environments")).StatusCode);
        Assert.True(App.Db(db => db.ActivityEntries.Any(e => e.Action == "Apps · Disconnect" && e.Message!.Contains("LEAVING-PC"))));
    }

    [Fact]
    public async Task The_person_sees_and_disconnects_the_app_on_the_profile()
    {
        var admin = await SignInAsync(UserRole.Admin);
        var token = await ConnectAsync(admin, "PROFILE-PC");

        var profile = await (await admin.GetAsync("/Account/Profile?tab=apps")).Content.ReadAsStringAsync();
        Assert.Contains("ThixDock · PROFILE-PC", profile);
        var id = App.Db(db => db.ApiKeys.Single(k => k.KeyHash == ApiKeyService.Hash(token)).Id);

        var response = await admin.PostAsync("/Account/Profile?handler=Disconnect", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(profile),
            ["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }));
        var after = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("is disconnected: its key no longer works", after);
        Assert.DoesNotContain("ThixDock · PROFILE-PC</span>", after);
        Assert.Equal(HttpStatusCode.Unauthorized, (await DeviceGetAsync(token, "/api/v1/device/environments")).StatusCode);
        Assert.True(App.Db(db => db.ActivityEntries.Any(e => e.Action.Contains("Profile · Disconnect") && e.Ok)));
    }

    [Fact]
    public async Task System_api_keys_lists_the_keys_of_devices_with_their_owner()
    {
        var admin = await SignInAsync(UserRole.Admin);
        await ConnectAsync(admin, "LISTED-PC");

        var page = await (await admin.GetAsync("/Settings/ApiKeys")).Content.ReadAsStringAsync();
        Assert.Contains("LISTED-PC", page);
        Assert.Contains("connected by ", page);
        Assert.DoesNotContain("<option value=\"Device\"", await (await admin.GetAsync("/Settings/ApiKeyEdit")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Status_names_api_version_12_and_the_feature()
    {
        var status = await JsonAsync(await App.Api(MatDockFactory.EngineKey).GetAsync("/api/v1/status"));
        Assert.Equal(MatDock.Web.Api.MatDockApi.ApiVersion, status.GetProperty("apiVersion").GetInt32());
        Assert.Contains("thixdock", status.GetProperty("features").EnumerateArray().Select(f => f.GetString()));
    }

    // ---------------------------------------------------------------- the Docker API of an environment

    [Fact]
    public async Task The_tunnel_answers_why_it_cannot_open_before_the_upgrade()
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "REFUSED-PC");

        Assert.Equal(HttpStatusCode.NotFound, (await DeviceGetAsync(token, "/api/v1/device/environments/987654/docker")).StatusCode);

        using var off = await DeviceGetAsync(token, $"/api/v1/device/environments/{_site.Off}/docker");
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);
        Assert.Contains("switched off", (await JsonAsync(off)).GetProperty("error").GetString());

        using var bridge = await DeviceGetAsync(token, $"/api/v1/device/environments/{_site.ViaBridge}/docker");
        Assert.Equal(HttpStatusCode.Conflict, bridge.StatusCode);
        Assert.Contains("connect ThixDock to that MatDock", (await JsonAsync(bridge)).GetProperty("error").GetString());

        // a request that is no WebSocket
        Assert.Equal(HttpStatusCode.BadRequest, (await DeviceGetAsync(token, $"/api/v1/device/environments/{_site.Local}/docker")).StatusCode);

        // without the key of a device the handshake fails
        var anonymous = App.Server.CreateWebSocketClient();
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => anonymous.ConnectAsync(TunnelUri(_site.Local), CancellationToken.None));
        Assert.Contains("401", refused.Message);
    }

    [Fact]
    public async Task The_tunnel_runs_dial_stdio_on_the_host_and_streams_its_answer()
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "TUNNEL-PC");
        App.Hosts.StreamResults = true;
        App.Hosts.Respond = c => c.EndsWith("system dial-stdio", StringComparison.Ordinal) ? "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK" : null;
        try
        {
            using var socket = await TunnelAsync(token, _site.Local);
            Assert.Equal("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nOK", await ReceiveAllTextAsync(socket));
            Assert.Equal(WebSocketCloseStatus.NormalClosure, socket.CloseStatus);
            Assert.Contains("docker system dial-stdio", App.Hosts.Commands);
        }
        finally
        {
            App.Hosts.StreamResults = false;
            App.Hosts.Respond = null;
        }
    }

    [Fact]
    public async Task A_tunnel_whose_command_fails_closes_with_its_reason()
    {
        var token = await ConnectAsync(await SignInAsync(UserRole.Admin), "FAILING-PC");
        App.Hosts.Fails = c => c.Contains("dial-stdio", StringComparison.Ordinal);
        try
        {
            using var socket = await TunnelAsync(token, _site.Local);
            Assert.Equal(string.Empty, await ReceiveAllTextAsync(socket));
            Assert.Equal(WebSocketCloseStatus.InternalServerError, socket.CloseStatus);
            Assert.Equal("simulated failure", socket.CloseStatusDescription);
        }
        finally
        {
            App.Hosts.Fails = null;
        }
    }

    // ---------------------------------------------------------------- helpers

    private sealed record Start(string DeviceCode, string UserCode, string VerificationUrl, int Interval, int ExpiresIn);

    private async Task<Start> StartAsync(string device)
    {
        using var response = await App.CreateClient().PostAsJsonAsync("/api/v1/device/start", new { client = "thixdock", deviceName = device });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        return new Start(body.GetProperty("deviceCode").GetString()!, body.GetProperty("userCode").GetString()!, body.GetProperty("verificationUrl").GetString()!,
            body.GetProperty("interval").GetInt32(), body.GetProperty("expiresIn").GetInt32());
    }

    private Task<HttpResponseMessage> PollAsync(string deviceCode) => App.CreateClient().PostAsJsonAsync("/api/v1/device/poll", new { deviceCode });

    private async Task<(HttpStatusCode Status, string? Error)> PollErrorAsync(string deviceCode)
    {
        using var response = await PollAsync(deviceCode);
        return (response.StatusCode, (await JsonAsync(response)).GetProperty("error").GetString());
    }

    /// <summary>The whole sign-in of a device, allowed by <paramref name="admin"/>: the key.</summary>
    private async Task<string> ConnectAsync(HttpClient admin, string device)
    {
        var start = await StartAsync(device);
        Assert.Contains("is connected", await DecideAsync(admin, start.UserCode, "Allow"));
        using var granted = await PollAsync(start.DeviceCode);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        return (await JsonAsync(granted)).GetProperty("token").GetString()!;
    }

    private async Task<string> DecideAsync(HttpClient browser, string userCode, string handler)
    {
        var page = await (await browser.GetAsync("/Account/Apps/Link?code=" + userCode)).Content.ReadAsStringAsync();
        using var response = await PostDecisionAsync(browser, userCode, handler, page);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private static Task<HttpResponseMessage> PostDecisionAsync(HttpClient browser, string userCode, string handler, string page)
        => browser.PostAsync("/Account/Apps/Link?handler=" + handler, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = SignIn.AntiforgeryToken(page),
            ["Code"] = userCode,
        }));

    private async Task<HttpClient> SignInAsync(UserRole role) => (await SignInWithIdAsync(role)).Browser;

    private async Task<(HttpClient Browser, long Id)> SignInWithIdAsync(UserRole role)
    {
        var name = role.ToString().ToLowerInvariant() + Guid.NewGuid().ToString("N")[..8];
        var id = SignIn.AddUser(App, name, Password, role);
        var browser = App.Browser();
        var html = await (await browser.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", html, name, Password)).StatusCode);
        return (browser, id);
    }

    private Task<HttpResponseMessage> DeviceGetAsync(string key, string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return App.CreateClient().SendAsync(request);
    }

    private Uri TunnelUri(long environmentId) => new(App.Server.BaseAddress, $"/api/v1/device/environments/{environmentId}/docker");

    private Task<WebSocket> TunnelAsync(string key, long environmentId)
    {
        var client = App.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers.Authorization = "Bearer " + key;
        return client.ConnectAsync(TunnelUri(environmentId), CancellationToken.None);
    }

    /// <summary>Everything until the server closes (then the close is answered).</summary>
    private static async Task<string> ReceiveAllTextAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var text = new StringBuilder();
        var buffer = new byte[8192];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
                return text.ToString();
            }

            Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
            text.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
        }
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
        => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}

/// <summary>Without an engine key and named keys the API stays off (503), also when people connected apps: their keys open only /api/v1/device.</summary>
public sealed class DeviceKeyAloneTests(NoKeyFactory site) : IClassFixture<NoKeyFactory>
{
    [Fact]
    public async Task The_keys_of_devices_do_not_switch_the_api_on()
    {
        var (key, prefix, hash) = ApiKeyService.NewKey();
        site.Db(db =>
        {
            db.ApiKeys.Add(new ApiKey { Name = "ThixDock · ALONE-PC", Prefix = prefix, KeyHash = hash, Scope = ApiKeyScope.Device, UserId = 1, Client = "thixdock", DeviceName = "ALONE-PC" });
            return db.SaveChanges();
        });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await site.CreateClient().GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await site.Api(key).GetAsync("/api/v1/status")).StatusCode);
    }
}
