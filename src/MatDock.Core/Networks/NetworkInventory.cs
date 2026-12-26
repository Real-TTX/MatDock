using System.Net;
using System.Text.Json;
using MatDock.Core.Configuration;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Volumes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Networks;

/// <summary>A container on a network: its name and its IPv4 address there (null while it is stopped: Docker hands out the address when it starts).</summary>
public sealed record NetworkMember(string Name, string? Ipv4);

/// <summary>One network of an environment as the API shows it: what Docker says, its first IPv4 subnet and gateway, and every container on it, running or not.</summary>
public sealed record NetworkInfo(
    string Name,
    string Id,
    string Driver,
    string? Scope,
    bool Internal,
    string? Subnet,
    string? Gateway,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyList<NetworkMember> Containers)
{
    /// <summary>The three networks Docker makes itself (bridge, host, none): never removed.</summary>
    public bool BuiltIn => Name is "bridge" or "host" or "none";

    public string? ManagedBy => Labels.TryGetValue(NetworkCommands.ManagedByLabel, out var v) && v.Length > 0 ? v : null;

    public string? Description => Labels.TryGetValue(NetworkCommands.DescriptionLabel, out var v) && v.Length > 0 ? v : null;

    /// <summary>The compose project the network belongs to (a network of a stack), or null.</summary>
    public string? ComposeProject => Labels.TryGetValue(NetworkCommands.ComposeProjectLabel, out var v) && v.Length > 0 ? v : null;

    public bool InUse => Containers.Count > 0;

    /// <summary>When Docker made it (its own text of the time).</summary>
    public string? CreatedAt { get; init; }

    /// <summary>How many of the containers run: Docker removes no network with one of them, but one that only stopped containers need.</summary>
    public int Running { get; init; }

    /// <summary>Only stopped containers are on it: it can be removed, but they do not start again without it.</summary>
    public bool OnlyStopped => InUse && Running == 0;
}

/// <summary>What a new network should be: its name, the mark of the tool that asks, a line of words, the addresses, and whether it is internal.</summary>
public sealed record NetworkRequest(string? Name, string? ManagedBy, string? Description, string? Subnet, string? Gateway, bool Internal);

/// <summary>How a change of a network ended: ok, the HTTP status the API answers with, the words, and whether anything changed.</summary>
public sealed record NetworkOutcome(bool Ok, int Status, string Message, bool Changed = true)
{
    public static NetworkOutcome Done(string message, bool changed = true) => new(true, 200, message, changed);

    public static NetworkOutcome Bad(string message) => new(false, 400, message);

    public static NetworkOutcome Missing(string message) => new(false, 404, message);

    public static NetworkOutcome Conflict(string message) => new(false, 409, message);
}

/// <summary>
/// The networks of an environment for the API (<c>/api/v1/networks</c>, apiVersion 14): the list with addresses, marks and every container on a network
/// (running with its IPv4 address, stopped without one), a bridge network made with the mark of the tool that asked (its subnet and gateway when given, internal
/// when asked), removed only while no container is on it and never one of Docker's own or another tool's, and a container connected or disconnected. It runs the
/// docker CLI through the same host sessions as every other part of MatDock, so it works on a local, SSH, TCP and bridge environment alike.
/// </summary>
public sealed class NetworkInventory
{
    private readonly IHostSessionFactory _sessions;
    private readonly EnvironmentService _environments;
    private readonly MatDockOptions _options;
    private readonly ILogger<NetworkInventory> _logger;

    public NetworkInventory(IHostSessionFactory sessions, EnvironmentService environments, IOptions<MatDockOptions> options, ILogger<NetworkInventory> logger)
    {
        _sessions = sessions;
        _environments = environments;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// Every network with the containers on it (also the stopped ones, which keep their networks). With <paramref name="certain"/> it fails when the stopped
    /// ones could not be read: who offers a network for removal must know them.
    /// </summary>
    /// <param name="helpers">False for the pages: without the containers MatDock itself runs for a moment (<see cref="HelperContainers"/>).</param>
    public async Task<IReadOnlyList<NetworkInfo>> ListAsync(DockerEnvironment env, CancellationToken ct = default, bool certain = false, bool helpers = true)
    {
        var (head, client) = await OpenAsync(env, ct);
        using (client)
        {
            return await ListAsync(client, head, ct, certain, helpers);
        }
    }

    /// <summary>One network by its exact name (or full id), or null.</summary>
    public async Task<NetworkInfo?> GetAsync(DockerEnvironment env, string name, CancellationToken ct = default, bool helpers = true)
        => NetworkCommands.IsValidNetworkRef(name) ? Find(await ListAsync(env, ct, helpers: helpers), name) : null;

    /// <summary>The problem with a request for a new network, or null when it can be made.</summary>
    public static string? Problem(NetworkRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return "The name of the network is missing.";
        }
        if (!NetworkCommands.IsValidNewName(request.Name.Trim()))
        {
            return "The name of a network is lowercase letters, digits and - _ . (it starts with a letter or a digit), at most 63 characters.";
        }
        if (string.IsNullOrWhiteSpace(request.ManagedBy))
        {
            return "managedBy is missing: the API makes a network only with the mark of the tool that asks.";
        }
        if (!NetworkCommands.IsValidManagedBy(request.ManagedBy.Trim()))
        {
            return "managedBy is letters, digits and . _ -, at most 64 characters.";
        }

        var description = request.Description?.Trim();
        if (!string.IsNullOrEmpty(description) && (description.Length > 200 || description.Any(char.IsControl)))
        {
            return "The description is one line of at most 200 characters.";
        }

        var subnet = request.Subnet?.Trim();
        if (!string.IsNullOrEmpty(subnet) && !IsIpv4Network(subnet))
        {
            return $"The subnet '{subnet}' is not an IPv4 network like 10.253.250.0/24 (the address is the first of the network).";
        }

        return Ipam(request)?.Problem("bridge");
    }

    /// <summary>Makes a bridge network with the mark (and the description) as labels; 409 when the name is taken, Docker's refusal as 400 with its words.</summary>
    public async Task<(NetworkOutcome Outcome, NetworkInfo? Network)> CreateAsync(DockerEnvironment env, NetworkRequest request, CancellationToken ct = default)
    {
        if (Problem(request) is { } problem)
        {
            return (NetworkOutcome.Bad(problem), null);
        }

        var name = request.Name!.Trim();
        var labels = new List<(string, string)> { (NetworkCommands.ManagedByLabel, request.ManagedBy!.Trim()) };
        if (request.Description?.Trim() is { Length: > 0 } description)
        {
            labels.Add((NetworkCommands.DescriptionLabel, description));
        }

        var (head, client) = await OpenAsync(env, ct);
        using (client)
        {
            if (Find(await ListAsync(client, head, ct), name) is not null)
            {
                return (NetworkOutcome.Conflict($"Network \"{name}\" exists already."), null);
            }

            var result = await RunAsync(client, NetworkCommands.CreateBridge(name, request.Internal, Ipam(request), labels, head), ct);
            if (result.ExitStatus != 0)
            {
                return (NetworkOutcome.Bad("Docker refused the network: " + DockerWords(result)), null);
            }

            _logger.LogInformation("Network {Network} made for {ManagedBy} on {Environment}.", name, request.ManagedBy, env.Name);
            return (NetworkOutcome.Done($"Network \"{name}\" created."), Find(await ListAsync(client, head, ct), name));
        }
    }

    /// <summary>
    /// Removes a network no container is on (stopped ones count). Never one of Docker's own; with <paramref name="managedBy"/> only one with that mark; a network
    /// of a compose project only when it carries the mark that is named.
    /// </summary>
    public async Task<NetworkOutcome> RemoveAsync(DockerEnvironment env, string name, string? managedBy, CancellationToken ct = default)
    {
        if (!NetworkCommands.IsValidNetworkRef(name))
        {
            return NetworkOutcome.Missing($"Network \"{name}\" not found.");
        }

        var (head, client) = await OpenAsync(env, ct);
        using (client)
        {
            var network = Find(await ListAsync(client, head, ct), name);
            if (network is null)
            {
                return NetworkOutcome.Missing($"Network \"{name}\" not found.");
            }

            if (network.BuiltIn)
            {
                return NetworkOutcome.Conflict($"Network \"{network.Name}\" is one of Docker's own and is never removed.");
            }

            var markMatches = !string.IsNullOrEmpty(managedBy) && string.Equals(network.ManagedBy, managedBy, StringComparison.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(managedBy) && !markMatches)
            {
                return NetworkOutcome.Conflict($"Network \"{network.Name}\" carries another mark ({network.ManagedBy ?? "none"}).");
            }

            if (network.ComposeProject is { } project && !markMatches)
            {
                return NetworkOutcome.Conflict($"Network \"{network.Name}\" belongs to the compose project \"{project}\": it goes with its stack.");
            }

            if (network.InUse)
            {
                return NetworkOutcome.Conflict($"Network \"{network.Name}\" is used by {string.Join(", ", network.Containers.Select(c => c.Name))}.");
            }

            var result = await RunAsync(client, NetworkCommands.Remove(Ref(network), head), ct);
            if (result.ExitStatus != 0)
            {
                return NetworkOutcome.Conflict("Docker refused to remove the network: " + DockerWords(result));
            }

            _logger.LogInformation("Network {Network} removed on {Environment}.", network.Name, env.Name);
            return NetworkOutcome.Done($"Network \"{network.Name}\" removed.");
        }
    }

    /// <summary>Connects a container to a network (with more names on it when given); a container already on it is left as it is (200, changed false).</summary>
    public async Task<NetworkOutcome> ConnectAsync(DockerEnvironment env, string name, string? container, IReadOnlyList<string>? aliases, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return NetworkOutcome.Bad("The container is missing.");
        }

        container = container.Trim();
        if (!NetworkCommands.IsValidNetworkRef(container))
        {
            return NetworkOutcome.Bad($"Invalid container name '{container}'.");
        }

        var names = (aliases ?? []).Select(a => a?.Trim() ?? string.Empty).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (names.FirstOrDefault(a => !NetworkCommands.IsValidAlias(a)) is { } bad)
        {
            return NetworkOutcome.Bad($"Invalid alias '{bad}': letters, digits and - _ ., at most 63 characters.");
        }

        return await ChangeAsync(env, name, container, ct, async (client, head, network, member, onIt) =>
        {
            if (onIt)
            {
                return NetworkOutcome.Done($"{member} is already connected to \"{network.Name}\".", changed: false);
            }

            var result = await RunAsync(client, NetworkCommands.Connect(Ref(network), member, head, aliases: names), ct);
            return result.ExitStatus == 0
                ? NetworkOutcome.Done($"{member} connected to \"{network.Name}\".")
                : NetworkOutcome.Conflict("Docker refused to connect the container: " + DockerWords(result));
        });
    }

    /// <summary>Disconnects a container from a network (<paramref name="force"/>: <c>-f</c>); 409 when it is not on it.</summary>
    public async Task<NetworkOutcome> DisconnectAsync(DockerEnvironment env, string name, string? container, bool force, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(container))
        {
            return NetworkOutcome.Bad("The container is missing.");
        }

        container = container.Trim();
        if (!NetworkCommands.IsValidNetworkRef(container))
        {
            return NetworkOutcome.Bad($"Invalid container name '{container}'.");
        }

        return await ChangeAsync(env, name, container, ct, async (client, head, network, member, onIt) =>
        {
            if (!onIt)
            {
                return NetworkOutcome.Conflict($"{member} is not connected to \"{network.Name}\".");
            }

            var result = await RunAsync(client, NetworkCommands.Disconnect(Ref(network), member, force, head), ct);
            return result.ExitStatus == 0
                ? NetworkOutcome.Done($"{member} disconnected from \"{network.Name}\".")
                : NetworkOutcome.Conflict("Docker refused to disconnect the container: " + DockerWords(result));
        });
    }

    private async Task<NetworkOutcome> ChangeAsync(DockerEnvironment env, string name, string container, CancellationToken ct,
        Func<IHostSession, string, NetworkInfo, string, bool, Task<NetworkOutcome>> change)
    {
        if (!NetworkCommands.IsValidNetworkRef(name))
        {
            return NetworkOutcome.Missing($"Network \"{name}\" not found.");
        }

        var (head, client) = await OpenAsync(env, ct);
        using (client)
        {
            var network = Find(await ListAsync(client, head, ct), name);
            if (network is null)
            {
                return NetworkOutcome.Missing($"Network \"{name}\" not found.");
            }

            var inspect = await RunAsync(client, NetworkCommands.ContainerNetworksOf(container, head), ct);
            if (inspect.ExitStatus != 0)
            {
                return NetworkOutcome.Missing($"Container \"{container}\" not found.");
            }

            var (member, networks) = ParseContainerNetworks(inspect.StdOut, container);
            var onIt = networks.Contains(network.Name, StringComparer.Ordinal);
            return await change(client, head, network, member, onIt);
        }
    }

    // ---------------------------------------------------------------- parsing (public for the tests)

    /// <summary>
    /// Whether a failed <c>docker network inspect</c> of every network still answered: a network removed between <c>network ls</c> and
    /// <c>network inspect</c> makes Docker exit 1 while it still prints the others. Usable when stdout is a JSON array and every line of the error says
    /// that a network is missing; any other error is a real one.
    /// </summary>
    public static bool InspectUsable(string stdOut, string stdErr)
    {
        var lines = (stdErr ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || !lines.All(IsMissingNetwork) || string.IsNullOrWhiteSpace(stdOut))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(stdOut);
            return doc.RootElement.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // "Error: No such network: <id>" (older CLIs) or "Error response from daemon: network <id> not found" (newer ones).
    internal static bool IsMissingNetwork(string line)
        => line.Contains("No such network", StringComparison.OrdinalIgnoreCase)
           || (line.Contains("network ", StringComparison.OrdinalIgnoreCase) && line.EndsWith(" not found", StringComparison.OrdinalIgnoreCase));

    /// <summary>The networks of <c>docker network inspect</c> (a JSON array): the first IPv4 subnet and gateway, the labels, the running containers with their IPv4.</summary>
    public static IReadOnlyList<NetworkInfo> ParseInspect(string json)
    {
        var result = new List<NetworkInfo>();
        if (string.IsNullOrWhiteSpace(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var n in doc.RootElement.EnumerateArray())
            {
                if (n.ValueKind != JsonValueKind.Object || Text(n, "Name") is not { Length: > 0 } name)
                {
                    continue;
                }

                string? subnet = null;
                string? gateway = null;
                if (n.TryGetProperty("IPAM", out var ipam) && ipam.ValueKind == JsonValueKind.Object
                    && ipam.TryGetProperty("Config", out var config) && config.ValueKind == JsonValueKind.Array)
                {
                    // The first IPv4 subnet (an IPv6 one only when there is no other).
                    foreach (var c in config.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
                                 .OrderBy(c => (Text(c, "Subnet") ?? string.Empty).Contains(':') ? 1 : 0))
                    {
                        if (Text(c, "Subnet") is { Length: > 0 } s)
                        {
                            subnet = s;
                            gateway = Text(c, "Gateway") is { Length: > 0 } g ? g : null;
                            break;
                        }
                    }
                }

                var members = new List<NetworkMember>();
                if (n.TryGetProperty("Containers", out var containers) && containers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in containers.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.Object && Text(p.Value, "Name") is { Length: > 0 } member)
                        {
                            members.Add(new NetworkMember(member, Address(Text(p.Value, "IPv4Address"))));
                        }
                    }
                }

                var labels = new Dictionary<string, string>(StringComparer.Ordinal);
                if (n.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in l.EnumerateObject())
                    {
                        labels[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? string.Empty : p.Value.ToString();
                    }
                }

                result.Add(new NetworkInfo(name, Text(n, "Id") ?? string.Empty, Text(n, "Driver") ?? string.Empty, Text(n, "Scope"),
                    n.TryGetProperty("Internal", out var i) && i.ValueKind == JsonValueKind.True, subnet, gateway, labels, members)
                {
                    CreatedAt = Text(n, "Created"),
                    Running = members.Count,
                });
            }
        }
        catch (JsonException)
        {
            // Nothing readable: no networks.
        }

        return result;
    }

    /// <summary>The lines of <c>docker ps -a --format '{{.Names}}\t{{.Networks}}'</c>: the containers of each network by its name.</summary>
    public static Dictionary<string, List<string>> ParseMembers(string output)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n'))
        {
            var tab = line.IndexOf('\t');
            if (tab <= 0)
            {
                continue;
            }

            var container = line[..tab].Trim();
            foreach (var network in line[(tab + 1)..].TrimEnd('\r').Split('\t')[0].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!result.TryGetValue(network, out var list))
                {
                    result[network] = list = [];
                }

                if (!list.Contains(container))
                {
                    list.Add(container);
                }
            }
        }

        return result;
    }

    /// <summary>The answer of <see cref="NetworkCommands.ContainerNetworksOf"/>: the container's name (without the leading /) and its networks.</summary>
    public static (string Name, IReadOnlyList<string> Networks) ParseContainerNetworks(string output, string asked)
    {
        var parts = (DockerErrorMessages.FirstLine(output) ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return (asked, []);
        }

        return (parts[0].TrimStart('/'), parts.Skip(1).ToList());
    }

    /// <summary>The networks with the stopped containers added (they keep their networks but have no address there), sorted by name.</summary>
    public static IReadOnlyList<NetworkInfo> Merge(IReadOnlyList<NetworkInfo> networks, IReadOnlyDictionary<string, List<string>> members)
        => networks
            .Select(n =>
            {
                var known = n.Containers.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                var stopped = members.TryGetValue(n.Name, out var all) ? all.Where(c => !known.Contains(c)).Select(c => new NetworkMember(c, null)) : [];
                return n with { Containers = n.Containers.Concat(stopped).OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList() };
            })
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>A subnet in CIDR form whose address is the first of the network (10.253.250.0/24, not 10.253.250.5/24).</summary>
    public static bool IsIpv4Network(string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash <= 0 || !IPAddress.TryParse(cidr[..slash], out var address) || address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || address.ToString() != cidr[..slash] || !int.TryParse(cidr[(slash + 1)..], System.Globalization.NumberStyles.None, null, out var prefix) || prefix > 32)
        {
            return false;
        }

        var bits = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        var host = prefix == 32 ? 0u : uint.MaxValue >> prefix;
        return (bits & host) == 0;
    }

    // ---------------------------------------------------------------- helpers

    private static NetworkIpam? Ipam(NetworkRequest request)
    {
        var subnet = request.Subnet?.Trim();
        var gateway = request.Gateway?.Trim();
        return string.IsNullOrEmpty(subnet) && string.IsNullOrEmpty(gateway)
            ? null
            : new NetworkIpam(string.IsNullOrEmpty(subnet) ? null : subnet, string.IsNullOrEmpty(gateway) ? null : gateway, null, false, null, null);
    }

    private static NetworkInfo? Find(IReadOnlyList<NetworkInfo> networks, string name)
        => networks.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal))
           ?? (name.Length == 64 ? networks.FirstOrDefault(n => string.Equals(n.Id, name, StringComparison.Ordinal)) : null);

    /// <summary>The full id when Docker gave one (a name could also be read as the start of another network's id).</summary>
    private static string Ref(NetworkInfo network) => NetworkCommands.IsValidNetworkRef(network.Id) && network.Id.Length == 64 ? network.Id : network.Name;

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    /// <summary>"172.18.0.2/16" to "172.18.0.2"; null when empty.</summary>
    private static string? Address(string? cidr)
    {
        if (string.IsNullOrEmpty(cidr))
        {
            return null;
        }

        var slash = cidr.IndexOf('/');
        return slash > 0 ? cidr[..slash] : cidr;
    }

    private static string DockerWords((int ExitStatus, string StdOut, string StdErr) result)
        => (DockerErrorMessages.FirstLine(result.StdErr) ?? DockerErrorMessages.FirstLine(result.StdOut) ?? "no error output")
            .Replace("Error response from daemon: ", string.Empty, StringComparison.Ordinal);

    private async Task<IReadOnlyList<NetworkInfo>> ListAsync(IHostSession client, string head, CancellationToken ct, bool certain = false, bool helpers = true)
    {
        var inspect = await RunAsync(client, NetworkCommands.InspectAll(head), ct, TimeSpan.FromSeconds(60));
        if (inspect.ExitStatus != 0)
        {
            if (!InspectUsable(inspect.StdOut, inspect.StdErr))
            {
                throw new InvalidOperationException(DockerErrorMessages.InterpretDockerError(inspect.StdErr, inspect.StdOut));
            }

            // A network went away between `network ls` and `network inspect` (a compose down elsewhere): the others are still right.
            _logger.LogDebug("A network was removed while the networks were read: {Error}", inspect.StdErr);
        }

        var ps = await RunAsync(client, NetworkCommands.ContainerNetworks(head), ct, TimeSpan.FromSeconds(30));
        if (ps.ExitStatus != 0)
        {
            if (certain)
            {
                throw new InvalidOperationException(DockerErrorMessages.InterpretDockerError(ps.StdErr, ps.StdOut));
            }

            _logger.LogDebug("The networks of the stopped containers could not be read: {Error}", ps.StdErr);
        }

        var (networks, members) = (ParseInspect(inspect.StdOut), ps.ExitStatus == 0 ? ps.StdOut : string.Empty);
        if (!helpers)
        {
            (members, var names) = HelperContainers.Split(members);
            networks = networks.Select(n => n.Containers.Where(c => !names.Contains(c.Name)).ToList() is var others && others.Count == n.Containers.Count
                ? n : n with { Containers = others, Running = others.Count }).ToList();
        }

        return Merge(networks, ParseMembers(members));
    }

    private async Task<(string Head, IHostSession Client)> OpenAsync(DockerEnvironment env, CancellationToken ct)
    {
        var settings = _environments.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var client = _sessions.Create(settings);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, settings.TimeoutSeconds)));
        await client.ConnectAsync(cts.Token);
        return (head, client);
    }

    private async Task<(int ExitStatus, string StdOut, string StdErr)> RunAsync(IHostSession client, string command, CancellationToken ct, TimeSpan? timeout = null)
    {
        using var cmd = client.CreateCommand(command);
        var limit = timeout ?? TimeSpan.FromSeconds(Math.Max(10, _options.SshTimeoutSeconds));
        cmd.CommandTimeout = limit;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        await cmd.ExecuteAsync(cts.Token);
        return (cmd.ExitStatus ?? -1, cmd.Result ?? string.Empty, cmd.Error ?? string.Empty);
    }
}
