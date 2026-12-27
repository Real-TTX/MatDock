using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Volumes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace MatDock.Web.Pages.Volumes;

public class FilesModel : PageModel
{
    private readonly EnvironmentService _environmentService;
    private readonly VolumeFileService _fileService;
    private readonly IEnvironmentConnectionService _connectionService;

    public FilesModel(EnvironmentService environmentService, VolumeFileService fileService, IEnvironmentConnectionService connectionService)
    {
        _environmentService = environmentService;
        _fileService = fileService;
        _connectionService = connectionService;
    }

    public long EnvId { get; private set; }
    public string Volume { get; private set; } = string.Empty;

    /// <summary>The container whose file system is shown (/Containers/Files); empty for a volume.</summary>
    public string Container { get; private set; } = string.Empty;

    /// <summary>The container's name for the title, when the link brought it (the target itself is its id).</summary>
    public string ContainerName { get; private set; } = string.Empty;

    /// <summary>What the title and the breadcrumb call the target.</summary>
    public string DisplayName => NameOf(Volume, Container, ContainerName);

    public static string NameOf(string volume, string container, string containerName)
        => container.Length == 0 ? volume : containerName.Length > 0 ? containerName : container.Length > 12 ? container[..12] : container;

    public FileTarget Target => string.IsNullOrEmpty(Container) ? FileTarget.ForVolume(Volume) : FileTarget.ForContainer(Container);

    /// <summary>The page and the query part that name the target, for links.</summary>
    public string BasePath => Target.IsContainer ? "/Containers/Files" : "/Volumes/Files";
    public string TargetQuery => Target.IsContainer ? ContainerQuery(Container, ContainerName) : $"volume={Uri.EscapeDataString(Volume)}";

    /// <summary>The query that names a container target, with its name for the title when known.</summary>
    public static string ContainerQuery(string container, string? name)
        => $"container={Uri.EscapeDataString(container)}" + (string.IsNullOrEmpty(name) ? string.Empty : $"&containerName={Uri.EscapeDataString(name)}");
    public string Path { get; private set; } = string.Empty;
    public DockerEnvironment? Environment { get; private set; }

    /// <summary>All volumes on this environment, for the volume switcher dropdown (best-effort).</summary>
    public List<string> VolumeNames { get; private set; } = new();
    public IReadOnlyList<VolumeFileEntry> Entries { get; private set; } = new List<VolumeFileEntry>();
    public string? Error { get; private set; }

    [TempData] public string? StatusMessage { get; set; }
    [TempData] public bool IsError { get; set; }

    /// <summary>Path segments for the breadcrumb: (name, cumulative rel path).</summary>
    public IReadOnlyList<(string Name, string Rel)> Crumbs { get; private set; } = new List<(string, string)>();

    public async Task<IActionResult> OnGetAsync(long envId, string? volume, string? container, string? path, string? containerName)
    {
        if (!await LoadEnvAsync(envId))
        {
            return NotFound();
        }

        EnvId = envId;
        Volume = volume ?? string.Empty;
        Container = container ?? string.Empty;
        ContainerName = containerName ?? string.Empty;
        Path = VolumeFileCommands.NormalizeRelPath(path) ?? string.Empty;
        BuildCrumbs();

        var (entries, error) = await _fileService.ListAsync(Environment!, Target, Path, HttpContext.RequestAborted);
        Entries = entries;
        Error = error;

        if (Target.IsContainer)
        {
            return Page();
        }

        // Populate the volume switcher (best-effort; on failure it just shows the current volume).
        try
        {
            var vols = await _connectionService.ListVolumesAsync(_environmentService.BuildSettings(Environment!), HttpContext.RequestAborted);
            VolumeNames = vols.Select(v => v.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch { /* ignore */ }

        if (!VolumeNames.Contains(Volume))
        {
            VolumeNames.Insert(0, Volume);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostNewFileAsync(long envId, string? volume, string? container, string? path, string name)
    {
        var (ok, msg) = await Guard(envId, () => _fileService.CreateFileAsync(Environment!, T(volume, container), Combine(path, name), HttpContext.RequestAborted));
        return Finish(ok, msg, envId, volume, container, path);
    }

    public async Task<IActionResult> OnPostNewFolderAsync(long envId, string? volume, string? container, string? path, string name)
    {
        var (ok, msg) = await Guard(envId, () => _fileService.MakeDirAsync(Environment!, T(volume, container), Combine(path, name), HttpContext.RequestAborted));
        return Finish(ok, msg, envId, volume, container, path);
    }

    public async Task<IActionResult> OnPostDeleteAsync(long envId, string? volume, string? container, string? path, string target)
    {
        var (ok, msg) = await Guard(envId, () => _fileService.DeleteAsync(Environment!, T(volume, container), target, HttpContext.RequestAborted));
        return Finish(ok, msg, envId, volume, container, path);
    }

    public async Task<IActionResult> OnPostRenameAsync(long envId, string? volume, string? container, string? path, string target, string newName)
    {
        var (ok, msg) = await Guard(envId, () => _fileService.MoveAsync(Environment!, T(volume, container), target, Combine(path, newName), HttpContext.RequestAborted));
        return Finish(ok, ok ? "Renamed." : msg, envId, volume, container, path);
    }

    /// <summary>Moves an entry into another folder of the same volume or container, which is there already; <c>/</c> is its top.</summary>
    public async Task<IActionResult> OnPostMoveAsync(long envId, string? volume, string? container, string? path, string target, string? folder)
    {
        if (VolumeFileCommands.NormalizeRelPath(folder) is not { } to || VolumeFileCommands.NormalizeRelPath(target) is not { Length: > 0 } from)
        {
            return Finish(false, "This folder does not exist.", envId, volume, container, path);
        }

        var name = from[(from.LastIndexOf('/') + 1)..];
        var (ok, msg) = await Guard(envId, () => _fileService.MoveAsync(Environment!, T(volume, container), from, Combine(to, name), HttpContext.RequestAborted));
        return Finish(ok, ok ? $"Moved to /{to}." : msg, envId, volume, container, path);
    }

    /// <summary>The name a copy is offered under: <c>app.ini</c> becomes <c>app-copy.ini</c>.</summary>
    public static string CopyName(string name)
        => name.LastIndexOf('.') is > 0 and var dot ? $"{name[..dot]}-copy{name[dot..]}" : name + "-copy";

    public async Task<IActionResult> OnPostCopyAsync(long envId, string? volume, string? container, string? path, string target, string newName)
    {
        var (ok, msg) = await Guard(envId, () => _fileService.CopyAsync(Environment!, T(volume, container), target, Combine(path, newName), HttpContext.RequestAborted));
        return Finish(ok, msg, envId, volume, container, path);
    }

    public async Task<IActionResult> OnPostUploadAsync(long envId, string? volume, string? container, string? path, List<IFormFile>? file)
    {
        if (!await LoadEnvAsync(envId))
        {
            return Finish(false, "Environment not available.", envId, volume, container, path);
        }

        if (file is not { Count: > 0 })
        {
            return Finish(false, "No file selected.", envId, volume, container, path);
        }

        // One that fails does not hold up the others; the answer names it.
        var failed = new List<string>();
        foreach (var one in file)
        {
            // Strip any client-supplied directory components; place the file in the current folder.
            var name = System.IO.Path.GetFileName(one.FileName);
            await using var stream = one.OpenReadStream();
            var (ok, msg) = await _fileService.UploadAsync(Environment!, T(volume, container), Combine(path, name), stream, HttpContext.RequestAborted);
            if (!ok)
            {
                failed.Add($"{name}: {msg}");
            }
        }

        var message = file.Count == 1 ? failed.FirstOrDefault() ?? "Uploaded."
            : failed.Count == 0 ? $"{file.Count} files uploaded."
            : $"{file.Count - failed.Count} of {file.Count} files uploaded. {string.Join(" ", failed)}";
        return Finish(failed.Count == 0, message, envId, volume, container, path);
    }

    public async Task<IActionResult> OnGetDownloadAsync(long envId, string? volume, string? container, string target)
    {
        if (!await LoadEnvAsync(envId))
        {
            return NotFound();
        }

        var name = target.Split('/').LastOrDefault();
        // Sanitize for the Content-Disposition header (no control chars or quotes).
        var safe = new string((name ?? string.Empty).Where(ch => ch >= ' ' && ch != '"').ToArray());
        if (safe.Length == 0)
        {
            safe = "download";
        }

        Response.ContentType = "application/octet-stream";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{safe}\"";
        var (ok, error) = await _fileService.DownloadAsync(Environment!, T(volume, container), target, Response.Body, HttpContext.RequestAborted);
        if (ok)
        {
            return new EmptyResult();
        }

        if (Response.HasStarted)
        {
            HttpContext.Abort(); // half a file must not look like a whole one
            return new EmptyResult();
        }

        Response.Clear();
        return Finish(false, string.IsNullOrEmpty(error) ? "File could not be read." : error, envId, volume, container, target.Contains('/') ? target[..target.LastIndexOf('/')] : null);
    }

    private async Task<(bool Ok, string Message)> Guard(long envId, Func<Task<(bool, string)>> action)
    {
        if (!await LoadEnvAsync(envId))
        {
            return (false, "Environment not available.");
        }

        return await action();
    }

    private IActionResult Finish(bool ok, string message, long envId, string? volume, string? container, string? path)
    {
        StatusMessage = message;
        IsError = !ok;
        return string.IsNullOrEmpty(container)
            ? Redirect($"/Volumes/Files?envId={envId}&volume={Uri.EscapeDataString(volume ?? string.Empty)}&path={Uri.EscapeDataString(path ?? string.Empty)}")
            : Redirect($"/Containers/Files?envId={envId}&{ContainerQuery(container, (Request.HasFormContentType ? Request.Form["containerName"] : Request.Query["containerName"]).ToString())}&path={Uri.EscapeDataString(path ?? string.Empty)}");
    }

    private static FileTarget T(string? volume, string? container)
        => string.IsNullOrEmpty(container) ? FileTarget.ForVolume(volume) : FileTarget.ForContainer(container);

    private async Task<bool> LoadEnvAsync(long envId)
    {
        Environment = await _environmentService.GetAsync(envId, HttpContext.RequestAborted);
        return Environment is { IsEnabled: true };
    }

    /// <summary>Joins the current directory with a user-entered name, then normalizes/validates.</summary>
    private static string Combine(string? dir, string? name)
    {
        var d = VolumeFileCommands.NormalizeRelPath(dir) ?? string.Empty;
        var joined = string.IsNullOrEmpty(d) ? (name ?? string.Empty) : d + "/" + (name ?? string.Empty);
        return joined;
    }

    private void BuildCrumbs()
    {
        var crumbs = new List<(string, string)> { ("/", string.Empty) };
        if (Path.Length > 0)
        {
            var acc = "";
            foreach (var seg in Path.Split('/'))
            {
                acc = acc.Length == 0 ? seg : acc + "/" + seg;
                crumbs.Add((seg, acc));
            }
        }

        Crumbs = crumbs;
    }
}
