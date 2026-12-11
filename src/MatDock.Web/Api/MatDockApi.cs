using MatDock.Core;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Operations;

namespace MatDock.Web.Api;

/// <summary>
/// The machine-to-machine REST API under <c>/api/v1</c> (the engine contract that Mattiverse drives, see
/// <c>Mattiverse/docs/ENGINES.md</c>). Guarded by <see cref="ApiKeyFilter"/>, anonymous at the cookie level. Every
/// endpoint calls the same services as the Razor pages; long actions run as <see cref="Operation"/>s.
/// </summary>
public static class MatDockApi
{
    /// <summary>Version of the API; raised when endpoints are added, so Mattiverse knows what it may call (2: environments, containers, images, volumes,
    /// networks, events, update rules; named keys. 3: SSH environments created and tested by the API. 4: the update overview, looking for updates in
    /// all stacks and updating all of them; update of a stack MatDock did not deploy. 5: backup targets (SMB, WebDAV, SFTP, restic) created, tested and
    /// deleted by the API. 6: a live reading of the host, GET /host, and the network and disk I/O and the share of the host of
    /// every container, GET /containers?maxAge=, for the Task Manager of MatOS. 7: the updates of the host: /host/updates, its check, the upgrade of
    /// every package, a run read from the host, /host/reboot. 8: the nodes of MatOS: managedBy, port, user and public key of an environment in
    /// GET /environments, DELETE /environments/{id}, and a restore into another environment, only the volumes if asked. 9: the volumes of MatOS:
    /// GET /volumes with kind, users, sizes and the settings of a share without its password, local volumes and SMB/NFS shares made, changed, tested and
    /// removed, and the files of a volume (list, read, download, upload, new folder, move, delete) that never leave it. 10: backup plans of MatOS:
    /// FTP/FTPS targets, bundle schedules with a cron (CRON_TZ), by hand only, a list of stacks, volumes alone, keep daily/weekly/monthly, the last
    /// run (ok, bytes, running) and POST /backup-schedules/{name}/run; bundles with their schedule and volume archives; /volume-backups. 11: the file
    /// manager of MatOS: the time an entry was changed, a part of a file (Range), an upload in parts (append), copy within a volume, copy or move between
    /// volumes (POST /volumes/transfer), a zip of files and folders and a search below a folder. 12: the update details of MatOS: why an image could not
    /// be compared, the images in the update overview, a check of named stacks only. 13: a folder of the host as a volume (kind folder with folderPath:
    /// the local driver binds it, the path checked, mounted once when it is made and refused when it is not there; read back from type=none, o=bind,
    /// also for one made by hand; tested and changed like a share) and GET /volumes/{name}/space, the size and free space of the filesystem of a volume.
    /// 14: the networks of MatOS: GET /networks with subnet, gateway, builtIn, managedBy, description, composeProject, labels and every container on it
    /// (running ones with their IPv4 address, stopped ones without), GET /networks/{name}, POST /networks (a bridge network with the labels
    /// matdock.managedBy and matdock.description, a subnet, gateway and internal when asked), DELETE /networks/{name}?managedBy= (never while a container
    /// is on it, never bridge/host/none, another mark or a compose project's network without its mark), POST /networks/{name}/connect and /disconnect).
    /// 15: ThixDock: the sign-in of a device in the browser, its key that opens only /api/v1/device, the environments it may use and their Docker API
    /// over a WebSocket, see <see cref="DeviceApi"/>).</summary>
    public const int ApiVersion = 15;

    /// <summary>What this MatDock can do besides its numbered API, as <c>GET /status</c> names it (<c>thixdock</c>: <see cref="DeviceApi"/>).</summary>
    public static readonly IReadOnlyList<string> Features = ["thixdock"];

    public const string BasePath = "/api/v1";

    public static void MapMatDockApi(this WebApplication app)
    {
        var api = app.MapGroup(BasePath)
            .AllowAnonymous() // the API key is the guard, not the session cookie
            .AddEndpointFilter<ApiKeyFilter>();

        api.MapGet("/status", StatusAsync);
        api.MapPut("/environments/local", EnsureLocalAsync);
        api.MapGet("/operations/{id}", GetOperation);

        StacksApi.Map(api);
        BackupsApi.Map(api);
        DockerApi.Map(api);
        UpdateRulesApi.Map(api);
        UpdatesApi.Map(api);
        HostUpdatesApi.Map(api);
        EnvironmentsApi.Map(api);
        BackupTargetsApi.Map(api);
        VolumesApi.Map(api);
        NetworksApi.Map(api);
        VolumeBackupsApi.Map(api);

    }

    private static async Task<IResult> StatusAsync(HttpContext http, EnvironmentService environments)
    {
        var all = await environments.GetAllAsync(http.RequestAborted);
        return ApiResults.Ok(new
        {
            ok = true,
            app = "matdock",
            version = AppVersion.Informational,
            apiVersion = ApiVersion,
            features = Features,
            environments = all.Select(e => new
            {
                id = e.Id,
                name = e.Name,
                type = MatDock.Core.Environments.ConnectionNames.Of(e.ConnectionType),
                status = e.Status.ToString().ToLowerInvariant(),
                enabled = e.IsEnabled,
            }),
        });
    }

    private static async Task<IResult> EnsureLocalAsync(HttpContext http, EnvironmentService environments)
    {
        var (ok, message, env, created) = await environments.EnsureLocalAsync(http.RequestAborted);
        return ok && env is not null
            ? ApiResults.Ok(new { id = env.Id, name = env.Name, created })
            : ApiResults.Conflict(message);
    }

    private static IResult GetOperation(string id, int? offset, OperationRegistry operations)
    {
        var operation = operations.Get(id);
        return operation is null
            ? ApiResults.NotFound("Operation not found (unknown, or finished more than an hour ago).")
            : ApiResults.Ok(ToDto(operation, offset ?? 0));
    }

    /// <summary>The polling shape of the contract: the output after <paramref name="offset"/> and the next offset.</summary>
    public static object ToDto(Operation operation, int offset)
    {
        var (text, next) = operation.Read(offset);
        return new
        {
            id = operation.Id,
            kind = operation.Kind,
            stack = operation.Target,
            status = operation.Status.ToString().ToLowerInvariant(),
            output = text,
            offset = next,
            finished = operation.IsFinished,
            error = operation.Error,
            result = operation.Result,
            startedAt = ApiResults.Utc(operation.StartedUtc),
            finishedAt = ApiResults.Utc(operation.FinishedUtc),
        };
    }

    /// <summary>
    /// The environment a request works on: <c>?environment=&lt;id or name&gt;</c>, otherwise the local environment
    /// (the host's Docker socket). Unknown = 404; no local environment or a disabled one = 409.
    /// </summary>
    public static async Task<(DockerEnvironment? Environment, IResult? Error)> ResolveEnvironmentAsync(
        HttpContext http, EnvironmentService environments)
    {
        var selector = http.Request.Query["environment"].ToString().Trim();
        DockerEnvironment? env;
        if (selector.Length == 0)
        {
            env = await environments.FindLocalAsync(http.RequestAborted);
            if (env is null)
            {
                return (null, ApiResults.Conflict(
                    "No local environment exists. Call PUT /api/v1/environments/local or start MatDock with MatDock__Environments__EnsureLocal=true."));
            }
        }
        else
        {
            var all = await environments.GetAllAsync(http.RequestAborted);
            env = long.TryParse(selector, out var id) ? all.FirstOrDefault(e => e.Id == id) : null;
            env ??= all.FirstOrDefault(e => string.Equals(e.Name, selector, StringComparison.OrdinalIgnoreCase));
            if (env is null)
            {
                return (null, ApiResults.NotFound($"Environment '{selector}' not found."));
            }
        }

        return env.IsEnabled
            ? (env, null)
            : (null, ApiResults.Conflict($"Environment '{env.Name}' is disabled."));
    }
}
