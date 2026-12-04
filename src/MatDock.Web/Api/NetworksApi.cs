using MatDock.Core.Environments;
using MatDock.Core.Networks;

namespace MatDock.Web.Api;

/// <summary>Body of <c>POST /api/v1/networks</c>: a bridge network with the mark of the tool that asks.</summary>
public sealed class NetworkBody
{
    public string? Name { get; set; }

    /// <summary>The mark of the tool that makes it (e.g. <c>matos</c>), required; a removal through the API may name it.</summary>
    public string? ManagedBy { get; set; }

    public string? Description { get; set; }

    /// <summary>An IPv4 network like <c>10.253.250.0/24</c>; Docker picks one from its pools when it is missing.</summary>
    public string? Subnet { get; set; }

    /// <summary>An address inside <see cref="Subnet"/>; Docker takes the first one when it is missing.</summary>
    public string? Gateway { get; set; }

    /// <summary>No way out of the network (<c>--internal</c>).</summary>
    public bool? Internal { get; set; }

    public NetworkRequest ToRequest() => new(Name, ManagedBy, Description, Subnet, Gateway, Internal == true);
}

/// <summary>Body of <c>POST /networks/{name}/connect</c> and <c>/disconnect</c>.</summary>
public sealed class NetworkMemberBody
{
    /// <summary>The name (or id) of the container.</summary>
    public string? Container { get; set; }

    /// <summary>More names of the container on this network (connect only).</summary>
    public List<string>? Aliases { get; set; }

    /// <summary><c>docker network disconnect -f</c> (disconnect only).</summary>
    public bool? Force { get; set; }
}

/// <summary>
/// <c>/api/v1/networks</c> (apiVersion 14): the networks of an environment with their addresses, marks and containers (running ones with their IPv4 address,
/// stopped ones without), a bridge network made with the mark of the tool that asks (labels <c>matdock.managedBy</c>, <c>matdock.description</c>; a subnet and
/// gateway when given, internal when asked), removed only while no container is on it and never one of Docker's own, another tool's or a compose project's
/// (unless it carries the mark that is named), and a container connected or disconnected. Connecting a container that is on the network already answers
/// 200 with <c>changed: false</c>; disconnecting one that is not on it is a 409. Every endpoint takes <c>?environment=</c>.
/// </summary>
public static class NetworksApi
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/networks", ListAsync).WithSummary("The networks of an environment: addresses, marks, compose project and every container on it.");
        api.MapGet("/networks/{name}", GetAsync).WithSummary("One network (apiVersion 14).");
        api.MapPost("/networks", CreateAsync).WithSummary("Makes a bridge network with a mark: {name, managedBy, description?, subnet?, gateway?, internal?} (apiVersion 14).");
        api.MapDelete("/networks/{name}", RemoveAsync).WithSummary("Removes a network no container is on (?managedBy= only one with that mark); never bridge, host or none.");
        api.MapPost("/networks/{name}/connect", ConnectAsync).WithSummary("Connects a container: {container, aliases?}; one already on it answers 200, changed false (apiVersion 14).");
        api.MapPost("/networks/{name}/disconnect", DisconnectAsync).WithSummary("Disconnects a container: {container, force?}; 409 when it is not on it (apiVersion 14).");
    }

    /// <summary>What the API says of a network.</summary>
    public static object ToDto(NetworkInfo n) => new
    {
        name = n.Name,
        id = n.Id,
        driver = n.Driver,
        scope = n.Scope,
        @internal = n.Internal,
        subnet = n.Subnet,
        gateway = n.Gateway,
        builtIn = n.BuiltIn,
        // The name of apiVersion 2 to 13, kept for the callers from before.
        predefined = n.BuiltIn,
        inUse = n.InUse,
        managedBy = n.ManagedBy,
        description = n.Description,
        composeProject = n.ComposeProject,
        labels = n.Labels,
        containers = n.Containers.Select(c => new { name = c.Name, ipv4 = c.Ipv4 }),
    };

    private static async Task<IResult> ListAsync(HttpContext http, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            return ApiResults.Ok((await inventory.ListAsync(env, http.RequestAborted)).Select(ToDto));
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> GetAsync(HttpContext http, string name, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            return await inventory.GetAsync(env, name, http.RequestAborted) is { } network
                ? ApiResults.Ok(ToDto(network))
                : ApiResults.NotFound($"Network '{name}' not found.");
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> CreateAsync(HttpContext http, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<NetworkBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        var request = (body ?? new NetworkBody()).ToRequest();
        if (NetworkInventory.Problem(request) is { } problem)
        {
            return ApiResults.BadRequest(problem);
        }

        try
        {
            var (outcome, network) = await inventory.CreateAsync(env, request, http.RequestAborted);
            if (!outcome.Ok)
            {
                return ApiResults.Error(outcome.Status, outcome.Message);
            }

            return network is null
                ? Results.Json(new { ok = true, message = outcome.Message }, ApiResults.Json, statusCode: StatusCodes.Status201Created)
                : Results.Json(ToDto(network), ApiResults.Json, statusCode: StatusCodes.Status201Created);
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> RemoveAsync(HttpContext http, string name, string? managedBy, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        try
        {
            return Answer(await inventory.RemoveAsync(env, name, managedBy?.Trim(), http.RequestAborted));
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> ConnectAsync(HttpContext http, string name, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<NetworkMemberBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        try
        {
            return Answer(await inventory.ConnectAsync(env, name, body?.Container, body?.Aliases, http.RequestAborted));
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static async Task<IResult> DisconnectAsync(HttpContext http, string name, EnvironmentService environments, NetworkInventory inventory)
    {
        var (env, error) = await MatDockApi.ResolveEnvironmentAsync(http, environments);
        if (env is null)
        {
            return error!;
        }

        var (body, bad) = await ApiResults.ReadBodyAsync<NetworkMemberBody>(http.Request);
        if (bad is not null)
        {
            return bad;
        }

        try
        {
            return Answer(await inventory.DisconnectAsync(env, name, body?.Container, body?.Force == true, http.RequestAborted));
        }
        catch (InvalidOperationException ex)
        {
            return ApiResults.BadGateway(ex.Message);
        }
    }

    private static IResult Answer(NetworkOutcome outcome)
        => outcome.Ok ? ApiResults.Ok(new { ok = true, message = outcome.Message, changed = outcome.Changed }) : ApiResults.Error(outcome.Status, outcome.Message);
}
