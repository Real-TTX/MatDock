using System.Security.Claims;
using MatDock.Core.Activity;
using MatDock.Core.Configuration;
using MatDock.Core.Devices;
using MatDock.Core.Docker;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using MatDock.Core.Volumes;
using MatDock.Web.Infrastructure;
using MatPlatform;
using Microsoft.Extensions.Options;

namespace MatDock.Web.Api;

/// <summary>
/// The API of an app a person signs in from (ThixDock), <c>/api/v1/device</c> (apiVersion 15): the sign-in of the device in the browser
/// (<c>POST /start</c>, <c>POST /poll</c>; anonymous, there is no key yet), the environments with whether the app can use them (<c>GET /environments</c>),
/// the Docker API of one over a WebSocket (<c>GET /environments/{id}/docker</c>, <see cref="DockerTunnel"/>) and the app disconnecting itself
/// (<c>DELETE /key</c>). Only the key of a device opens the last three, and it opens nothing else (<see cref="ApiKeys.AuthenticateAsync"/>); at every
/// call its person must still be an administrator (<see cref="ConnectedAppService.AuthenticateAsync"/>), and the call runs as that person. These calls
/// stay out of the generic API lines of the activity log (a poll every five seconds is no action): allowing, denying and disconnecting are recorded
/// where they happen.
/// </summary>
public static class DeviceApi
{
    public const string Path = MatDockApi.BasePath + "/device";

    /// <summary>The confirm page of a sign-in (<c>Pages/Account/AppLink</c>).</summary>
    public const string ConfirmPage = "/Account/Apps/Link";

    /// <summary>The authentication type of a call with the key of a device (the person is the identity).</summary>
    public const string Scheme = "DeviceKey";

    private const string CallerItem = "matdock.device-caller";

    /// <summary>A request of this API (the generic activity lines and the note of host changes leave them out).</summary>
    public static bool Covers(string path)
        => path.Equals(Path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Path + "/", StringComparison.OrdinalIgnoreCase);

    public sealed record StartBody(string? Client, string? DeviceName);

    public sealed record PollBody(string? DeviceCode);

    public static void MapDeviceApi(this WebApplication app)
    {
        var device = app.MapGroup(Path).AllowAnonymous(); // the key of the device is the guard, not the session cookie

        device.MapPost("/start", StartAsync).RequireRateLimiting(MatPlatformEndpoints.AnonymousRateLimit)
            .WithSummary("Start the sign-in of a device (no key): show userCode, open verificationUrl, then poll with deviceCode every interval seconds.");
        device.MapPost("/poll", PollAsync)
            .WithSummary("Whether the person allowed the device: 428 authorization_pending, 200 {token, accountName} once, 400 access_denied or expired_token.");

        device.MapGet("/environments", EnvironmentsAsync).AddEndpointFilter(GuardAsync)
            .WithSummary("The environments with whether the app can open their Docker API (canConnect, reason). The key of a device only.");
        device.MapGet("/environments/{id:long}/docker", TunnelAsync).AddEndpointFilter(GuardAsync)
            .WithSummary("The Docker API of an environment over a WebSocket: binary messages carry the bytes of docker system dial-stdio. The key of a device only.");
        device.MapDelete("/key", DisconnectAsync).AddEndpointFilter(GuardAsync)
            .WithSummary("The app disconnects itself: its key stops working. The key of a device only.");
    }

    // ---------------------------------------------------------------- the sign-in

    private static async Task<IResult> StartAsync(HttpRequest request, DeviceSignInService devices)
    {
        var (body, error) = await ApiResults.ReadBodyAsync<StartBody>(request);
        if (error is not null)
        {
            return error;
        }

        var start = await devices.StartAsync(body?.Client, body?.DeviceName, request.HttpContext.RequestAborted);
        var verificationUrl = $"{request.Scheme}://{request.Host}{request.PathBase}{ConfirmPage}?code={Uri.EscapeDataString(start.UserCode)}";
        return ApiResults.Ok(new { start.DeviceCode, start.UserCode, verificationUrl, start.Interval, start.ExpiresIn });
    }

    private static async Task<IResult> PollAsync(HttpRequest request, DeviceSignInService devices)
    {
        var (body, error) = await ApiResults.ReadBodyAsync<PollBody>(request);
        if (error is not null)
        {
            return error;
        }

        var result = await devices.PollAsync(body?.DeviceCode, request.HttpContext.RequestAborted);
        return result.State switch
        {
            DevicePollState.Granted => ApiResults.Ok(new { token = result.Token, accountName = result.AccountName }),
            DevicePollState.Waiting => ApiResults.Error(StatusCodes.Status428PreconditionRequired, "authorization_pending"),
            DevicePollState.Denied => ApiResults.Error(StatusCodes.Status400BadRequest, "access_denied"),
            _ => ApiResults.Error(StatusCodes.Status400BadRequest, "expired_token"),
        };
    }

    // ---------------------------------------------------------------- with the key of a device

    private static async Task<IResult> EnvironmentsAsync(HttpContext http, EnvironmentService environments)
    {
        var all = await environments.GetAllAsync(http.RequestAborted);
        return ApiResults.Ok(new { accountName = Caller(http).AccountName, environments = all.Select(DeviceEnvironment.Of).ToList() });
    }

    /// <summary>
    /// Opens the Docker API of an environment: what keeps it from it is answered before the upgrade (JSON); after it, <see cref="DockerTunnel"/> runs
    /// <c>docker system dial-stdio</c> on the host. SSH sessions come from the tunnels' own pool (<see cref="IHostSessionFactory.CreateForTunnel"/>).
    /// </summary>
    private static async Task TunnelAsync(long id, HttpContext http, EnvironmentService environments, IHostSessionFactory hosts, ILoggerFactory logs)
    {
        var refusal = await RefuseAsync(id, http, environments);
        if (refusal.Error is not null)
        {
            await refusal.Error.ExecuteAsync(http);
            return;
        }

        var env = refusal.Environment!;
        var settings = environments.BuildSettings(env);
        var ct = http.RequestAborted;
        using var socket = await http.WebSockets.AcceptWebSocketAsync();
        try
        {
            using var session = hosts.CreateForTunnel(settings);
            await session.ConnectAsync(ct);
            await DockerTunnel.RunAsync(socket, session.CreateCommand(refusal.Command!), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logs.CreateLogger(typeof(DeviceApi)).LogInformation(ex, "The Docker tunnel to environment {Env} failed.", env.Name);
            var message = DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : ex.Message;
            await DockerTunnel.FailAsync(socket, $"On '{env.Name}': {message}");
        }
        finally
        {
            // Whatever went through may have changed the host: the lists MatDock keeps for a moment are read anew.
            HostChanges.Note();
        }
    }

    /// <summary>
    /// Why the tunnel to environment <paramref name="id"/> cannot open – 404 unknown, 409 switched off or a bridge, 400 no WebSocket request (asked last,
    /// so that a plain request learns whether the environment can be used) – or the environment and the command.
    /// </summary>
    private static async Task<(IResult? Error, MatDock.Core.Entities.DockerEnvironment? Environment, string? Command)> RefuseAsync(
        long id, HttpContext http, EnvironmentService environments)
    {
        var env = await environments.GetAsync(id, http.RequestAborted);
        if (env is null)
        {
            return (ApiResults.NotFound($"Environment {id} not found."), null, null);
        }

        if (DeviceEnvironment.RefusalOf(env) is { } reason)
        {
            return (ApiResults.Conflict(reason), null, null);
        }

        string command;
        try
        {
            command = DockerTunnel.Command(VolumeCommands.DockerHead(env.UseSudo, env.DockerHost));
        }
        catch (ArgumentException ex)
        {
            return (ApiResults.Conflict($"The environment '{env.Name}' cannot be reached: {ex.Message}"), null, null);
        }

        return http.WebSockets.IsWebSocketRequest
            ? (null, env, command)
            : (ApiResults.BadRequest("This address opens a WebSocket (the Docker API of the environment): send an upgrade request."), null, null);
    }

    private static async Task<IResult> DisconnectAsync(HttpContext http, ConnectedAppService apps, ActivityLogService activity)
    {
        var caller = Caller(http);
        if (await apps.DisconnectAsync(caller.Key!, http.RequestAborted) is { } app)
        {
            await activity.RecordAsync(caller.User!.Username, "api", "Apps · Disconnect", $"{app.AppName} · {app.DeviceName}", null, true,
                $"{app.AppName} on \"{app.DeviceName}\" disconnected itself.", CancellationToken.None);
        }

        return Results.NoContent();
    }

    /// <summary>
    /// Lets in only the key of a device whose person is still an administrator: 401 without a key (or an unknown, expired one), 403 for any other key
    /// – the engine key included – and for a person who lost the right. The call then runs as that person (the environments they see, the audit).
    /// </summary>
    private static async ValueTask<object?> GuardAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var presented = ApiKeys.Presented(http.Request);
        var engineKey = http.RequestServices.GetRequiredService<IOptions<MatDockOptions>>().Value.Api.Key;
        if (!string.IsNullOrWhiteSpace(engineKey) && !string.IsNullOrWhiteSpace(presented) && ApiKeyFilter.KeysMatch(engineKey.Trim(), presented))
        {
            return ApiResults.Error(StatusCodes.Status403Forbidden,
                "The engine key does not open /api/v1/device: it takes only the key an app got by signing in (ThixDock).");
        }

        var caller = await http.RequestServices.GetRequiredService<ConnectedAppService>().AuthenticateAsync(presented, http.RequestAborted);
        switch (caller.Access)
        {
            case DeviceAccess.NoKey:
                return ApiResults.Error(StatusCodes.Status401Unauthorized, caller.Message);
            case DeviceAccess.NotDeviceKey or DeviceAccess.NotAllowed:
                return ApiResults.Error(StatusCodes.Status403Forbidden, caller.Message);
        }

        var user = caller.User!;
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Name, user.Username),
            new Claim(ClaimTypes.Role, user.Role.ToString()),
            new Claim(AuthConstants.DisplayNameClaim, user.DisplayName),
        ], Scheme));
        http.Items[CallerItem] = caller;
        try
        {
            return await next(context);
        }
        catch (Exception ex) when (!http.RequestAborted.IsCancellationRequested && !http.Response.HasStarted)
        {
            // a JSON answer, as the rest of the API gives, instead of the HTML error page
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DeviceApi))
                .LogError(ex, "Device API request {Method} {Path} failed.", http.Request.Method, http.Request.Path);
            return ApiResults.Error(StatusCodes.Status500InternalServerError, $"Internal error: {ex.Message}");
        }
    }

    private static DeviceCaller Caller(HttpContext http)
        => http.Items[CallerItem] as DeviceCaller ?? throw new InvalidOperationException("The device guard did not run.");
}
