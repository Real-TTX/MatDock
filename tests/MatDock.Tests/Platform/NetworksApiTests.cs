using System.Net;
using System.Text;
using System.Text.Json;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>
/// The networks of MatOS by the API (apiVersion 14) against a Docker that is played: the list with addresses, marks and containers, a bridge network made
/// with its labels (409 when the name is taken, Docker's refusal in its words), removed only when nothing is on it and it is not Docker's own, another tool's or a
/// compose project's, and a container connected and disconnected.
/// </summary>
public sealed class NetworksApiTests
{
    private const string MediaId = "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";

    /// <summary>A Docker with networks: <c>network inspect</c> of all, <c>ps -a</c> with the networks of each container, <c>container inspect</c> of one.</summary>
    private sealed class PlayedDocker
    {
        public sealed record Net(string Name, string Id, Dictionary<string, string> Labels, string? Subnet = null, string? Gateway = null, bool Internal = false);

        public List<Net> Networks { get; } =
        [
            new("bridge", "f6365043be5a97cc8e282119138ce87e309c284902a4ac6be14b41bf8237fe04", [], "172.17.0.0/16", "172.17.0.1"),
            new("host", "c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3", []),
            new("matos", "d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4", new() { ["matos.managed"] = "true" }, "10.253.0.0/24", "10.253.0.1"),
            new("shop_default", "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", new() { ["com.docker.compose.project"] = "shop" }),
            new("other", "e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5e5", new() { ["matdock.managedBy"] = "someone" }),
        ];

        /// <summary>Running containers: name to (network to IPv4).</summary>
        public Dictionary<string, Dictionary<string, string>> Running { get; } = new()
        {
            ["matos-dev"] = new() { ["matos"] = "10.253.0.2" },
        };

        /// <summary>Stopped containers: name to their networks.</summary>
        public Dictionary<string, List<string>> Stopped { get; } = new()
        {
            ["shop-web-1"] = ["shop_default"],
        };

        public string? Respond(string command)
        {
            if (command.Contains("network ls -q --no-trunc", StringComparison.Ordinal))
            {
                return JsonSerializer.Serialize(Networks.Select(n => new Dictionary<string, object?>
                {
                    ["Name"] = n.Name,
                    ["Id"] = n.Id,
                    ["Scope"] = "local",
                    ["Driver"] = n.Name is "host" ? "host" : "bridge",
                    ["IPAM"] = new { Driver = "default", Config = n.Subnet is null ? Array.Empty<object>() : [new { Subnet = n.Subnet, Gateway = n.Gateway }] },
                    ["Internal"] = n.Internal,
                    ["Labels"] = n.Labels,
                    ["Containers"] = Running.Where(r => r.Value.ContainsKey(n.Name))
                        .ToDictionary(r => "id-" + r.Key, r => new { Name = r.Key, IPv4Address = r.Value[n.Name] + "/24", IPv6Address = "" }),
                }));
            }

            if (command.Contains("{{.Networks}}", StringComparison.Ordinal))
            {
                return string.Join('\n', Running.Select(r => r.Key + "\t" + string.Join(',', r.Value.Keys))
                    .Concat(Stopped.Select(s => s.Key + "\t" + string.Join(',', s.Value))));
            }

            if (command.Contains(" container inspect '", StringComparison.Ordinal))
            {
                var name = Between(command, " container inspect '", "'");
                return Running.TryGetValue(name, out var running) ? "/" + name + string.Concat(running.Keys.Select(k => " " + k))
                    : Stopped.TryGetValue(name, out var stopped) ? "/" + name + string.Concat(stopped.Select(k => " " + k))
                    : "Error: No such container: " + name;
            }

            return null;
        }

        public bool Fails(string command)
            => command.Contains(" container inspect '", StringComparison.Ordinal)
               && Between(command, " container inspect '", "'") is var name && !Running.ContainsKey(name) && !Stopped.ContainsKey(name);

        private static string Between(string text, string start, string end)
        {
            var from = text.IndexOf(start, StringComparison.Ordinal) + start.Length;
            return text[from..text.IndexOf(end, from, StringComparison.Ordinal)];
        }
    }

    private static (MatDockFactory Site, PlayedDocker Docker, HttpClient Api) Start()
    {
        var site = new MatDockFactory();
        site.AddLocalEnvironment();
        var docker = new PlayedDocker();
        site.Hosts.Respond = docker.Respond;
        site.Hosts.Fails = docker.Fails;
        return (site, docker, site.Api(MatDockFactory.EngineKey));
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement;
    }

    private static List<string> Commands(MatDockFactory site)
    {
        lock (site.Hosts.Commands)
        {
            return [.. site.Hosts.Commands];
        }
    }

    private static bool Changes(string command)
        => command.Contains(" network create ", StringComparison.Ordinal) || command.Contains(" network rm ", StringComparison.Ordinal)
           || command.Contains(" network connect", StringComparison.Ordinal) || command.Contains(" network disconnect", StringComparison.Ordinal);

    [Fact]
    public async Task The_list_has_addresses_marks_and_every_container_with_its_address()
    {
        var (site, _, api) = Start();
        using (site)
        {
            var list = await ReadAsync(await api.GetAsync("/api/v1/networks"));
            Assert.Equal(["bridge", "host", "matos", "other", "shop_default"], list.EnumerateArray().Select(n => n.GetProperty("name").GetString()));

            var bridge = list.EnumerateArray().First(n => n.GetProperty("name").GetString() == "bridge");
            Assert.True(bridge.GetProperty("builtIn").GetBoolean());
            Assert.False(bridge.GetProperty("inUse").GetBoolean());

            var matos = list.EnumerateArray().First(n => n.GetProperty("name").GetString() == "matos");
            Assert.False(matos.GetProperty("builtIn").GetBoolean());
            Assert.Equal("10.253.0.0/24", matos.GetProperty("subnet").GetString());
            Assert.Equal("10.253.0.1", matos.GetProperty("gateway").GetString());
            Assert.Equal("true", matos.GetProperty("labels").GetProperty("matos.managed").GetString());
            var member = Assert.Single(matos.GetProperty("containers").EnumerateArray());
            Assert.Equal("matos-dev", member.GetProperty("name").GetString());
            Assert.Equal("10.253.0.2", member.GetProperty("ipv4").GetString());

            var shop = list.EnumerateArray().First(n => n.GetProperty("name").GetString() == "shop_default");
            Assert.Equal("shop", shop.GetProperty("composeProject").GetString());
            Assert.True(shop.GetProperty("inUse").GetBoolean()); // its container is stopped but keeps it
            Assert.Equal(JsonValueKind.Null, Assert.Single(shop.GetProperty("containers").EnumerateArray()).GetProperty("ipv4").ValueKind);

            foreach (var field in new[] { "name", "id", "driver", "scope", "internal", "subnet", "gateway", "builtIn", "inUse", "managedBy", "description", "composeProject", "labels", "containers" })
            {
                Assert.True(shop.TryGetProperty(field, out _), field);
            }

            var one = await ReadAsync(await api.GetAsync("/api/v1/networks/matos"));
            Assert.Equal("d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4d4", one.GetProperty("id").GetString());
            await ReadAsync(await api.GetAsync("/api/v1/networks/missing"), HttpStatusCode.NotFound);
            await ReadAsync(await api.GetAsync("/api/v1/networks/mat"), HttpStatusCode.NotFound); // never the start of another name or id
        }
    }

    [Fact]
    public async Task A_network_is_made_with_its_mark_and_answered_with_201()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            site.Hosts.Respond = command =>
            {
                if (command.Contains(" network create ", StringComparison.Ordinal))
                {
                    docker.Networks.Add(new("media", MediaId, new() { ["matdock.managedBy"] = "matos", ["matdock.description"] = "Media apps" },
                        "10.253.250.0/24", "10.253.250.1", Internal: true));
                }

                return docker.Respond(command);
            };

            var created = await ReadAsync(await api.PostAsync("/api/v1/networks", Json(new
            {
                name = "media", managedBy = "matos", description = "Media apps", subnet = "10.253.250.0/24", gateway = "10.253.250.1", @internal = true,
            })), HttpStatusCode.Created);
            Assert.Equal("media", created.GetProperty("name").GetString());
            Assert.Equal("matos", created.GetProperty("managedBy").GetString());
            Assert.Equal("Media apps", created.GetProperty("description").GetString());
            Assert.Equal("10.253.250.0/24", created.GetProperty("subnet").GetString());
            Assert.True(created.GetProperty("internal").GetBoolean());
            Assert.Empty(created.GetProperty("containers").EnumerateArray());

            var create = Assert.Single(Commands(site), c => c.Contains(" network create ", StringComparison.Ordinal));
            Assert.EndsWith(
                "docker network create --driver bridge --internal --subnet '10.253.250.0/24' --gateway '10.253.250.1' --label 'matdock.managedBy=matos' --label 'matdock.description=Media apps' 'media'",
                create);

            // The name is taken now.
            await ReadAsync(await api.PostAsync("/api/v1/networks", Json(new { name = "media", managedBy = "matos" })), HttpStatusCode.Conflict);
            Assert.Single(Commands(site), c => c.Contains(" network create ", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("{\"name\":\"Media\",\"managedBy\":\"matos\"}", "lowercase")]
    [InlineData("{\"name\":\"media\"}", "managedBy is missing")]
    [InlineData("{\"name\":\"media\",\"managedBy\":\"matos\",\"subnet\":\"10.253.250.7/24\"}", "IPv4 network")]
    [InlineData("{\"name\":\"media\",\"managedBy\":\"matos\",\"subnet\":\"10.253.250.0/24\",\"gateway\":\"10.0.0.1\"}", "inside the subnet")]
    [InlineData("", "name of the network is missing")]
    [InlineData("{not json", "Invalid JSON")]
    public async Task A_bad_network_is_refused_with_its_reason_before_Docker_is_asked(string body, string reason)
    {
        var (site, _, api) = Start();
        using (site)
        {
            var answer = await ReadAsync(await api.PostAsync("/api/v1/networks", new StringContent(body, Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest);
            Assert.Contains(reason, answer.GetProperty("error").GetString());
            Assert.DoesNotContain(Commands(site), Changes);
        }
    }

    [Fact]
    public async Task Dockers_refusal_is_a_400_in_its_words()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            site.Hosts.Fails = command => command.Contains(" network create ", StringComparison.Ordinal);
            site.Hosts.Respond = command => command.Contains(" network create ", StringComparison.Ordinal)
                ? "Error response from daemon: invalid pool request: Pool overlaps with other one on this address space"
                : docker.Respond(command);

            var answer = await ReadAsync(await api.PostAsync("/api/v1/networks", Json(new { name = "media", managedBy = "matos", subnet = "10.253.0.0/24" })),
                HttpStatusCode.BadRequest);
            Assert.Equal("Docker refused the network: invalid pool request: Pool overlaps with other one on this address space", answer.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task A_network_is_removed_only_when_nothing_is_on_it_and_it_is_ours()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            docker.Networks.Add(new("media", MediaId, new() { ["matdock.managedBy"] = "matos" }));
            docker.Running["matos-jellyfin-web"] = new() { ["media"] = "10.253.250.2" };

            // In use: 409 and nothing removed.
            var used = await ReadAsync(await api.DeleteAsync("/api/v1/networks/media?managedBy=matos"), HttpStatusCode.Conflict);
            Assert.Contains("matos-jellyfin-web", used.GetProperty("error").GetString());

            // Docker's own, another mark, a compose project's without its mark: 409.
            await ReadAsync(await api.DeleteAsync("/api/v1/networks/bridge"), HttpStatusCode.Conflict);
            await ReadAsync(await api.DeleteAsync("/api/v1/networks/host?managedBy=matos"), HttpStatusCode.Conflict);
            var other = await ReadAsync(await api.DeleteAsync("/api/v1/networks/other?managedBy=matos"), HttpStatusCode.Conflict);
            Assert.Contains("another mark (someone)", other.GetProperty("error").GetString());
            var compose = await ReadAsync(await api.DeleteAsync("/api/v1/networks/shop_default"), HttpStatusCode.Conflict);
            Assert.Contains("compose project \"shop\"", compose.GetProperty("error").GetString());
            await ReadAsync(await api.DeleteAsync("/api/v1/networks/missing"), HttpStatusCode.NotFound);
            Assert.DoesNotContain(Commands(site), Changes);

            // Free: removed by its full id.
            docker.Running.Remove("matos-jellyfin-web");
            var removed = await ReadAsync(await api.DeleteAsync("/api/v1/networks/media?managedBy=matos"));
            Assert.True(removed.GetProperty("ok").GetBoolean());
            Assert.EndsWith("docker network rm '" + MediaId + "'", Assert.Single(Commands(site), c => c.Contains(" network rm ", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task A_compose_projects_network_with_the_named_mark_may_go()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            docker.Networks.Add(new("matos-media_default", MediaId, new() { ["com.docker.compose.project"] = "matos-media", ["matdock.managedBy"] = "matos" }));

            await ReadAsync(await api.DeleteAsync("/api/v1/networks/matos-media_default"), HttpStatusCode.Conflict);
            await ReadAsync(await api.DeleteAsync("/api/v1/networks/matos-media_default?managedBy=matos"));
            Assert.Single(Commands(site), c => c.Contains(" network rm ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_container_is_connected_and_disconnected()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            docker.Networks.Add(new("media", MediaId, new() { ["matdock.managedBy"] = "matos" }));
            docker.Running["matos-jellyfin-web"] = new() { ["matos-jellyfin_default"] = "10.253.1.2" };

            var connected = await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { container = "matos-jellyfin-web", aliases = new[] { "jellyfin" } })));
            Assert.True(connected.GetProperty("changed").GetBoolean());
            Assert.EndsWith("docker network connect --alias 'jellyfin' '" + MediaId + "' 'matos-jellyfin-web'",
                Assert.Single(Commands(site), c => c.Contains(" network connect", StringComparison.Ordinal)));

            // Already on it: 200, nothing changed, no second command.
            docker.Running["matos-jellyfin-web"]["media"] = "10.253.250.2";
            var again = await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { container = "matos-jellyfin-web" })));
            Assert.False(again.GetProperty("changed").GetBoolean());
            Assert.Single(Commands(site), c => c.Contains(" network connect", StringComparison.Ordinal));

            var gone = await ReadAsync(await api.PostAsync("/api/v1/networks/media/disconnect", Json(new { container = "matos-jellyfin-web", force = true })));
            Assert.True(gone.GetProperty("changed").GetBoolean());
            Assert.EndsWith("docker network disconnect -f '" + MediaId + "' 'matos-jellyfin-web'",
                Assert.Single(Commands(site), c => c.Contains(" network disconnect", StringComparison.Ordinal)));

            // Not on it: 409.
            docker.Running["matos-jellyfin-web"].Remove("media");
            await ReadAsync(await api.PostAsync("/api/v1/networks/media/disconnect", Json(new { container = "matos-jellyfin-web" })), HttpStatusCode.Conflict);

            // A network or a container that is not there: 404; no container or a bad alias: 400.
            await ReadAsync(await api.PostAsync("/api/v1/networks/missing/connect", Json(new { container = "matos-jellyfin-web" })), HttpStatusCode.NotFound);
            await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { container = "nobody" })), HttpStatusCode.NotFound);
            await ReadAsync(await api.PostAsync("/api/v1/networks/media/disconnect", Json(new { container = "nobody" })), HttpStatusCode.NotFound);
            await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { })), HttpStatusCode.BadRequest);
            await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { container = "matos-jellyfin-web", aliases = new[] { "bad alias" } })),
                HttpStatusCode.BadRequest);
            Assert.Single(Commands(site), c => c.Contains(" network connect", StringComparison.Ordinal));
            Assert.Single(Commands(site), c => c.Contains(" network disconnect", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task A_network_removed_while_the_list_is_read_leaves_the_others()
    {
        var (site, docker, api) = Start();
        using (site)
        {
            // `network ls` named a network that a compose down removed before `network inspect`: Docker prints the others and exits 1.
            site.Hosts.PartlyFails = command => command.Contains("network ls -q --no-trunc", StringComparison.Ordinal)
                ? "Error response from daemon: network 9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f9f not found"
                : null;

            var list = await ReadAsync(await api.GetAsync("/api/v1/networks"));
            Assert.Equal(["bridge", "host", "matos", "other", "shop_default"], list.EnumerateArray().Select(n => n.GetProperty("name").GetString()));

            // The changes list first too: they still work.
            docker.Networks.Add(new("media", MediaId, new() { ["matdock.managedBy"] = "matos" }));
            docker.Running["matos-jellyfin-web"] = new() { ["matos-jellyfin_default"] = "10.253.1.2" };
            var connected = await ReadAsync(await api.PostAsync("/api/v1/networks/media/connect", Json(new { container = "matos-jellyfin-web" })));
            Assert.True(connected.GetProperty("changed").GetBoolean());

            // The older CLI's words are the same thing.
            site.Hosts.PartlyFails = command => command.Contains("network ls -q --no-trunc", StringComparison.Ordinal) ? "Error: No such network: 9f9f9f9f" : null;
            await ReadAsync(await api.GetAsync("/api/v1/networks/matos"));

            // Any other error is still one.
            site.Hosts.PartlyFails = command => command.Contains("network ls -q --no-trunc", StringComparison.Ordinal)
                ? "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?"
                : null;
            await ReadAsync(await api.GetAsync("/api/v1/networks"), HttpStatusCode.BadGateway);
        }
    }

    [Fact]
    public async Task A_read_key_may_look_but_not_change()
    {
        var (site, _, _) = Start();
        using (site)
        {
            string? key;
            using (var scope = site.Services.CreateScope())
            {
                (_, _, key) = await scope.ServiceProvider.GetRequiredService<ApiKeyService>()
                    .CreateAsync("reader", ApiKeyScope.Read, null);
            }

            var reader = site.Api(key!);
            await ReadAsync(await reader.GetAsync("/api/v1/networks"));
            await ReadAsync(await reader.PostAsync("/api/v1/networks", Json(new { name = "media", managedBy = "matos" })), HttpStatusCode.Forbidden);
            await ReadAsync(await reader.DeleteAsync("/api/v1/networks/matos"), HttpStatusCode.Forbidden);
            await ReadAsync(await reader.PostAsync("/api/v1/networks/matos/connect", Json(new { container = "matos-dev" })), HttpStatusCode.Forbidden);
            Assert.DoesNotContain(Commands(site), Changes);
        }
    }

    [Fact]
    public async Task An_unknown_environment_is_a_404()
    {
        var (site, _, api) = Start();
        using (site)
        {
            await ReadAsync(await api.GetAsync("/api/v1/networks?environment=nowhere"), HttpStatusCode.NotFound);
            await ReadAsync(await api.PostAsync("/api/v1/networks?environment=nowhere", Json(new { name = "media", managedBy = "matos" })), HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task The_api_version_is_at_least_14()
    {
        using var site = new MatDockFactory();
        var status = await ReadAsync(await site.Api(MatDockFactory.EngineKey).GetAsync("/api/v1/status"));
        Assert.True(status.GetProperty("apiVersion").GetInt32() >= 14);
    }
}
