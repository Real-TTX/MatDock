using System.Formats.Tar;
using System.Text;
using System.Text.Json;
using MatDock.Core.Apps;
using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Data;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Git;
using MatDock.Core.Execution;
using MatDock.Core.Registries;
using MatDock.Core.Schedules;
using MatDock.Core.Ssh;
using MatDock.Core.Volumes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Stacks;

/// <summary>CRUD for managed stacks plus deploy/down via <c>docker compose</c> over SSH. A stack is either
/// inline (compose YAML from the editor) or git-backed (repo cloned and the whole tree shipped to the host).</summary>
public sealed class StackService
{
    private readonly MatDockDbContext _db;
    private readonly IHostSessionFactory _hostSessionFactory;
    private readonly EnvironmentService _environmentService;
    private readonly GitCredentialService _gitCredentials;
    private readonly GitRepositoryService _gitRepo;
    private readonly RegistryService _registries;
    private readonly ContainerService _containers;
    private readonly IScheduleEventBus _events;
    private readonly MatDockOptions _options;
    private readonly ILogger<StackService> _logger;
    private readonly DeploymentHistory? _history;
    private readonly SelfContainer? _self;

    public StackService(
        MatDockDbContext db,
        IHostSessionFactory hostSessionFactory,
        EnvironmentService environmentService,
        GitCredentialService gitCredentials,
        GitRepositoryService gitRepo,
        RegistryService registries,
        ContainerService containers,
        IScheduleEventBus events,
        IOptions<MatDockOptions> options,
        ILogger<StackService> logger,
        DeploymentHistory? history = null,
        SelfContainer? self = null)
    {
        _history = history;
        _self = self;
        _db = db;
        _hostSessionFactory = hostSessionFactory;
        _environmentService = environmentService;
        _gitCredentials = gitCredentials;
        _gitRepo = gitRepo;
        _registries = registries;
        _containers = containers;
        _events = events;
        _options = options.Value;
        _logger = logger;
    }

    public Task<List<Stack>> GetAllAsync(CancellationToken ct = default)
        => _db.Stacks.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);

    /// <summary>The services of <paramref name="stack"/> that updates leave alone (validated names only).</summary>
    public static IReadOnlyList<string> PinnedOf(Stack stack)
        => (stack.PinnedServices ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(StackCommands.IsValidServiceName)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Pins or unpins one service: updates (manual, schedule, API) no longer pull its image while it is pinned.</summary>
    public async Task<(bool Ok, string Message)> SetPinnedAsync(long id, string service, bool pinned, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidServiceName(service))
        {
            return (false, "Invalid service name.");
        }

        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var set = PinnedOf(stack).ToHashSet(StringComparer.Ordinal);
        if (!(pinned ? set.Add(service) : set.Remove(service)))
        {
            return (true, pinned ? $"{service} is already pinned." : $"{service} was not pinned.");
        }

        stack.PinnedServices = set.Count == 0 ? null : string.Join(',', set.OrderBy(s => s, StringComparer.Ordinal));
        await _db.SaveChangesAsync(ct);
        return (true, pinned ? $"{service} is pinned: updates skip it." : $"{service} is no longer pinned.");
    }

    /// <summary>
    /// Makes MatDock run <paramref name="image"/> for a service instead of the image in the compose file (which stays as it is); null or the compose's own image
    /// takes the override away again. It takes effect with the next deploy or update.
    /// </summary>
    public async Task<(bool Ok, string Message)> SetImageOverrideAsync(long id, string service, string? image, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidServiceName(service))
        {
            return (false, "Invalid service name.");
        }

        image = image?.Trim();
        if (!string.IsNullOrEmpty(image) && !Images.ImageCommands.IsValidImageRef(image))
        {
            return (false, "Invalid image reference.");
        }

        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var overrides = ImageOverrides.Of(stack).ToDictionary(o => o.Key, o => o.Value, StringComparer.Ordinal);
        if (!ImageOverrides.TryComposeImages(stack.ComposeYaml, out var composeImages) || !composeImages.TryGetValue(service, out var composeImage))
        {
            return (false, $"The compose file of this stack has no image for '{service}'." + (stack.IsGitBacked ? " Deploy it once so its compose file is known." : string.Empty));
        }

        if (string.IsNullOrEmpty(image) || string.Equals(image, composeImage, StringComparison.Ordinal))
        {
            if (!overrides.Remove(service))
            {
                return (true, $"{service} runs the image of the compose file already ({composeImage}).");
            }

            stack.ImageOverridesJson = ImageOverrides.Serialize(overrides);
            await _db.SaveChangesAsync(ct);
            return (true, $"{service} follows the compose file again ({composeImage}). Deploy to apply it.");
        }

        overrides[service] = new ImageOverride(composeImage, image);
        stack.ImageOverridesJson = ImageOverrides.Serialize(overrides);
        await _db.SaveChangesAsync(ct);
        return (true, $"{service} will run {image} instead of {composeImage}. Deploy to apply it.");
    }

    /// <summary>Restarts, stops, starts, recreates or scales one service of a managed stack (with its compose file and image overrides).</summary>
    public async Task<(bool Ok, string Output)> ServiceActionAsync(long id, string service, StackCommands.ServiceAction action, int replicas = 1, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidServiceName(service))
        {
            return (false, "Invalid service name.");
        }

        if (action == StackCommands.ServiceAction.Scale && replicas is < 0 or > 100)
        {
            return (false, "Between 0 and 100 containers.");
        }

        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var prep = await PrepareHostAsync(stack, ct);
        if (!prep.Ok)
        {
            return (false, prep.Message);
        }

        try
        {
            var command = StackCommands.Service(prep.Head!, stack.Name, EffectiveComposePath(stack), service, action, replicas, exportsOnStdin: true);
            if (action != StackCommands.ServiceAction.Start && await SelfPlaceAsync(stack, prep, ct) is { } self && string.Equals(self.Place.Service, service, StringComparison.Ordinal))
            {
                if (action != StackCommands.ServiceAction.Restart)
                {
                    return (false, SelfServiceRefusal);
                }

                if (self.Target.HandOver() is not { } handover)
                {
                    return (false, SelfHandover.NoHandover);
                }

                var (handed, said) = await ExecOnHostAsync(prep.Settings!, handover.Restart(prep.Head!), null, prep.Timeout, ct, stream: false);
                return handed ? (true, said.Trim()) : (false, string.IsNullOrWhiteSpace(said) ? "Failed." : said.Trim());
            }

            var (ok, output) = await ExecOnHostAsync(prep.Settings!, command, ExportsWriter(stack), prep.Timeout, ct, stream: false);
            var done = action switch
            {
                StackCommands.ServiceAction.Scale => $"{service} runs with {replicas} container(s).",
                StackCommands.ServiceAction.Recreate => $"{service} recreated.",
                _ => $"{service}: {action.ToString().ToLowerInvariant()} done.",
            };
            return ok ? (true, done) : (false, string.IsNullOrWhiteSpace(output) ? "Failed." : output.Trim());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }
    }

    /// <summary>Switches the redeploy webhook of a stack on with a new secret (a former URL stops working), or off.</summary>
    public async Task<(bool Ok, string? Token)> SetWebhookAsync(long id, bool enabled, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, null);
        }

        stack.WebhookToken = enabled
            ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_')
            : null;
        await _db.SaveChangesAsync(ct);
        return (true, stack.WebhookToken);
    }

    /// <summary>The stack whose webhook has this secret, or null (an unknown or too short secret never matches).</summary>
    public async Task<Stack?> GetByWebhookTokenAsync(string? token, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(token) || token.Length < 20 || token.Length > 100)
        {
            return null;
        }

        var stack = await _db.Stacks.AsNoTracking().FirstOrDefaultAsync(s => s.WebhookToken == token, ct);
        // The lookup is by the index; the comparison afterwards takes the same time for every candidate.
        return stack is not null && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(stack.WebhookToken ?? string.Empty), Encoding.UTF8.GetBytes(token)) ? stack : null;
    }

    /// <summary>
    /// Copies a stack into another environment (or the same one under another name): compose file, <c>.env</c>, Git source, image overrides and pinned services.
    /// Volumes are not copied (the volume migration does that); with <paramref name="deploy"/> the copy is started at once, unless it would write to the data
    /// of the original on the same host. A compose project that has the name already, also one MatDock does not manage, is never taken over.
    /// </summary>
    public async Task<(bool Ok, string Message, long Id)> CopyAsync(long id, long targetEnvironmentId, string? newName, bool deploy, CancellationToken ct = default)
    {
        var source = await _db.Stacks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (source is null)
        {
            return (false, "Stack not found.", 0);
        }

        if (await _environmentService.GetAsync(targetEnvironmentId, ct) is not { IsEnabled: true } env)
        {
            return (false, "The target environment is not available.", 0);
        }

        var name = string.IsNullOrWhiteSpace(newName) ? source.Name : newName.Trim();
        if (name == source.Name && targetEnvironmentId == source.EnvironmentId)
        {
            return (false, "A copy in the same environment needs another name.", 0);
        }

        // Why the copy must not be started unseen, and what to look at before.
        var doubt = targetEnvironmentId == source.EnvironmentId ? SharedByCopy(source) : null;
        var check = "its compose file";
        if (doubt is null || !deploy)
        {
            try
            {
                var names = ComposeVolumes.Read(source.ComposeYaml, EffectiveComposePath(source))?.ContainerNames ?? [];
                var taken = await TakenAsync(env, name, names, ct);
                if (taken.Stack is not null)
                {
                    return (false, taken.Stack, 0);
                }

                doubt ??= taken.Container;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogDebug(ex, "Could not list the stacks on {Env} for a copy.", env.Name);
                if (doubt is null)
                {
                    doubt = $"{env.Name} does not answer, and it may have a stack '{name}' already.";
                    check = $"the stacks on {env.Name}";
                }
            }
        }

        if (deploy && doubt is not null)
        {
            return (false, $"{doubt} Copy it without deploying and check {check} first.", 0);
        }

        var (created, message, copyId) = await CreateAsync(new StackInput
        {
            Name = name,
            EnvironmentId = targetEnvironmentId,
            ComposeYaml = source.ComposeYaml,
            EnvContent = source.EnvContent,
            GitRepoUrl = source.GitRepoUrl,
            GitReference = source.GitReference,
            GitComposePath = source.GitComposePath,
            GitEnvFile = source.GitEnvFile,
            // Not when there is a doubt: the first sync would deploy it.
            GitSyncCron = doubt is null ? source.GitSyncCron : null,
            GitCredentialId = source.GitCredentialId,
        }, ct);
        if (!created)
        {
            return (false, message, 0);
        }

        var copy = await _db.Stacks.FirstAsync(s => s.Id == copyId, ct);
        copy.ImageOverridesJson = source.ImageOverridesJson;
        copy.PinnedServices = source.PinnedServices;
        copy.DeployOptionsJson = source.DeployOptionsJson;
        copy.SecretsJson = source.SecretsJson;
        copy.Tags = source.Tags;
        copy.Icon = source.Icon;
        if (source.IsGitBacked)
        {
            copy.ComposeYaml = source.ComposeYaml; // the cache of the repo's compose file, so overrides can be checked before the first deploy
        }

        await _db.SaveChangesAsync(ct);
        if (!deploy)
        {
            return (true, $"Copied to '{name}'. " + (doubt is null ? "Its volumes are not copied."
                : $"{doubt} Check {check} before you deploy it.{(source.GitSyncCron is null ? string.Empty : " Its automatic sync is off.")}"), copyId);
        }

        var (deployed, output) = await DeployAsync(copyId, new DeployRequest(Trigger: DeployTrigger.Copy), ct);
        return deployed
            ? (true, $"Copied to '{name}' and deployed. Its volumes are not copied.", copyId)
            : (false, $"Copied to '{name}', but the deploy failed: {output.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim()}", copyId);
    }

    /// <summary>What a copy on the same host would use together with the original, so that two apps write to the same data; null when it gets data of its own.</summary>
    private static string? SharedByCopy(Stack source)
        => source.IsGitBacked && string.IsNullOrWhiteSpace(source.ComposeYaml) ? $"MatDock knows the compose file of '{source.Name}' only after its first deploy."
            : ComposeVolumes.Read(source.ComposeYaml, EffectiveComposePath(source)) is not { } compose ? $"The compose file does not tell which data the copy would share with '{source.Name}'."
            : compose.Shared.FirstOrDefault() is { } volume ? $"The copy would use the same volume as '{source.Name}', '{volume}'."
            : compose.Folders.FirstOrDefault() is { } folder ? $"The copy would write to the same place on the host as '{source.Name}', '{folder}'."
            : null;

    /// <summary>
    /// What a copy (or a restore under another name) would meet on the environment, each as a sentence: a stack of MatDock or any other compose project with
    /// its name, which its deploy would take over, or a container with a name that the compose file fixes. Throws when the host does not answer.
    /// </summary>
    public async Task<(string? Stack, string? Container)> TakenAsync(DockerEnvironment env, string name, IReadOnlyList<string> containerNames, CancellationToken ct = default)
    {
        var containers = await _containers.ListAsync(env, ct, includeStats: false);
        if (containers.Any(c => string.Equals(c.Project, name, StringComparison.OrdinalIgnoreCase))
            || (await GetAllAsync(ct)).Any(s => s.EnvironmentId == env.Id && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return ($"A stack named '{name}' already exists on {env.Name}. Choose another name.", null);
        }

        return (null, containerNames.FirstOrDefault(n => containers.Any(c => c.Name == n)) is { } taken
            ? $"The compose file names a container '{taken}', and {env.Name} has one already."
            : null);
    }

    /// <summary>Sets the overrides of a stack from stored JSON (a restored backup): the ones that fit its compose file stay, the rest are dropped.</summary>
    public async Task RestoreImageOverridesAsync(long id, string? json, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return;
        }

        stack.ImageOverridesJson = ImageOverrides.Serialize(ImageOverrides.Parse(json));
        ReconcileOverrides(stack, stack.ComposeYaml);
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Drops the overrides that no longer fit the compose file (see <see cref="ImageOverrides.Reconcile"/>) and answers what was dropped.</summary>
    private static IReadOnlyList<string> ReconcileOverrides(Stack stack, string? composeYaml)
    {
        var current = ImageOverrides.Of(stack);
        if (current.Count == 0)
        {
            return Array.Empty<string>();
        }

        var kept = ImageOverrides.Reconcile(current, composeYaml, out var notes);
        if (notes.Count > 0)
        {
            stack.ImageOverridesJson = ImageOverrides.Serialize(kept);
        }

        return notes;
    }

    private static string WithNotes((bool Ok, string Output) result, IReadOnlyList<string> notes)
        => notes.Count == 0 ? result.Output : result.Output + "\n" + string.Join("\n", notes.Select(n => "Image override dropped, " + n));

    public Task<Stack?> GetAsync(long id, CancellationToken ct = default)
        => _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);

    /// <summary>The managed stack with this (compose project) name in an environment, or null.</summary>
    public Task<Stack?> GetByNameAsync(long environmentId, string name, CancellationToken ct = default)
        => _db.Stacks.FirstOrDefaultAsync(s => s.EnvironmentId == environmentId && s.Name == name, ct);

    /// <summary>
    /// Creates or updates an inline stack by (environment, name) — the same validation and storage as the editor.
    /// Repeating it with the same values changes nothing. <paramref name="managedBy"/> null keeps the stored owner.
    /// Fails for a git-backed stack of that name (its compose comes from the repository).
    /// </summary>
    public async Task<(bool Ok, string Message, Stack? Stack, bool Created)> UpsertInlineAsync(
        long environmentId, string name, string composeYaml, string? envContent, string? managedBy, CancellationToken ct = default)
    {
        var input = new StackInput
        {
            Name = name,
            EnvironmentId = environmentId,
            ComposeYaml = composeYaml,
            EnvContent = envContent,
            ManagedBy = managedBy,
        };

        var existing = await GetByNameAsync(environmentId, name.Trim(), ct);
        if (existing is null)
        {
            var (created, message, id) = await CreateAsync(input, ct);
            return (created, message, created ? await GetAsync(id, ct) : null, true);
        }

        if (existing.IsGitBacked)
        {
            return (false, "This stack is deployed from a Git repository; its compose file cannot be replaced.", existing, false);
        }

        var (ok, msg) = await UpdateAsync(existing.Id, input, ct);
        return (ok, msg, existing, false);
    }

    public async Task<(bool Ok, string Message, long Id)> CreateAsync(StackInput input, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidName(input.Name))
        {
            return (false, "Invalid stack name (lowercase, a-z 0-9 _ -, must start alphanumeric).", 0);
        }

        var gitError = Validate(input);
        if (gitError is not null)
        {
            return (false, gitError, 0);
        }

        var name = input.Name.Trim();
        if (await _db.Stacks.AnyAsync(s => s.Name == name && s.EnvironmentId == input.EnvironmentId, ct))
        {
            return (false, "A stack with this name already exists in this environment.", 0);
        }

        var stack = new Stack();
        Apply(stack, input);
        _db.Stacks.Add(stack);
        await _db.SaveChangesAsync(ct);
        return (true, "Stack created.", stack.Id);
    }

    public async Task<(bool Ok, string Message)> UpdateAsync(long id, StackInput input, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidName(input.Name))
        {
            return (false, "Invalid stack name (lowercase, a-z 0-9 _ -, must start alphanumeric).");
        }

        var gitError = Validate(input);
        if (gitError is not null)
        {
            return (false, gitError);
        }

        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var name = input.Name.Trim();
        if (await _db.Stacks.AnyAsync(s => s.Id != id && s.Name == name && s.EnvironmentId == input.EnvironmentId, ct))
        {
            return (false, "A stack with this name already exists in this environment.");
        }

        Apply(stack, input);
        // An edited image line is a decision of its own: the override made against the old line goes.
        var notes = stack.IsGitBacked ? Array.Empty<string>() : ReconcileOverrides(stack, stack.ComposeYaml);
        await _db.SaveChangesAsync(ct);
        return (true, notes.Count == 0 ? "Stack saved." : "Stack saved. " + string.Join(" ", notes.Select(n => "Image override dropped, " + n)));
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return false;
        }

        _db.Stacks.Remove(stack); // soft delete
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Deploys the stack with its own default options, as a manual deploy.</summary>
    public Task<(bool Ok, string Output)> DeployAsync(long id, CancellationToken ct = default)
        => DeployAsync(id, DeployRequest.Default, ct);

    /// <summary>
    /// Deploys the stack (<c>compose up -d</c>) with the options of the request (null = the stack's own) and records it in the deploy history with its
    /// trigger and actor. With an ambient output sink (an operation) compose's output is forwarded as it arrives.
    /// </summary>
    public async Task<(bool Ok, string Output)> DeployAsync(long id, DeployRequest request, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var options = request.Options ?? DeployOptions.FromJson(stack.DeployOptionsJson);
        return await RecordedAsync(stack, request, options, async () => stack.IsGitBacked
            ? await GitDeployAsync(stack, options, ct)
            : (await InlineDeployAsync(stack, options, ct), null));
    }

    /// <summary>Pulls newer images and redeploys the stack (manual update). Same paths as deploy, but with a pull.</summary>
    public Task<(bool Ok, string Output)> UpdateAsync(long id, CancellationToken ct = default)
        => UpdateAsync(id, new DeployRequest(Trigger: DeployTrigger.Update), ct);

    /// <summary>An update: pull and <c>up -d</c>, plus the options the request names (not the stack's own defaults: an update stays a pull).</summary>
    public Task<(bool Ok, string Output)> UpdateAsync(long id, DeployRequest request, CancellationToken ct = default)
        => DeployAsync(id, request with { Options = (request.Options ?? DeployOptions.None).Union(new DeployOptions { Pull = true }) }, ct);

    /// <summary>Stores the stack's default deploy options.</summary>
    public async Task<bool> SetDeployOptionsAsync(long id, DeployOptions options, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return false;
        }

        stack.DeployOptionsJson = options.ToJson();
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Runs a deploy and keeps it in the history (start, end, output, commit). The history never changes the result.</summary>
    private async Task<(bool Ok, string Output)> RecordedAsync(
        Stack stack, DeployRequest request, DeployOptions options, Func<Task<((bool Ok, string Output) Result, string? Commit)>> deploy)
    {
        var row = _history is null ? null : await _history.StartAsync(stack, request, options);
        var described = options.Describe();
        if (CommandOutput.Current is { } sink && described.Length > 0)
        {
            try { sink($"Options: {described}\n"); } catch { /* the sink never breaks a deploy */ }
        }

        (bool Ok, string Output) result = (false, "Deploy failed.");
        string? commit = null;
        try
        {
            (result, commit) = await deploy();
            return result;
        }
        catch (Exception ex)
        {
            result = (false, ex is OperationCanceledException ? "Cancelled." : $"Error: {ex.Message}");
            throw;
        }
        finally
        {
            if (_history is not null)
            {
                // MatDock's own stack: the helper container finishes it (after the restart, or in this process when compose changed nothing),
                // and then the row gets its result.
                if (result.Ok && SelfHandover.HandedOver(result.Output))
                {
                    await _history.HandOverAsync(row, result.Output, commit);
                    _self?.NoteHandover();
                }
                else
                {
                    await _history.FinishAsync(row, result.Ok, result.Output, commit);
                }
            }
        }
    }

    public Task<(bool Ok, string Output)> DownAsync(long id, CancellationToken ct = default)
        => DownAsync(id, removeVolumes: false, ct);

    /// <summary><c>compose down</c>: stops and removes the stack's containers (and with <paramref name="removeVolumes"/>
    /// its named volumes). The stack definition stays in MatDock.</summary>
    public Task<(bool Ok, string Output)> DownAsync(long id, bool removeVolumes, CancellationToken ct = default)
        => LifecycleAsync(id, (head, name, path) => StackCommands.Down(head, name, path, removeVolumes, exportsOnStdin: true), null, null, ct, SelfStep.Refuse);

    /// <summary><c>compose restart</c>: restarts the stack's containers without re-creating them.</summary>
    public Task<(bool Ok, string Output)> RestartAsync(long id, CancellationToken ct = default)
        => LifecycleAsync(id, (head, name, path) => StackCommands.Restart(head, name, path, exportsOnStdin: true), "Restarted", "Restart failed", ct, SelfStep.HandOver);

    /// <summary><c>compose pull</c>: fetches newer images; the running containers are not touched.</summary>
    public Task<(bool Ok, string Output)> PullAsync(long id, CancellationToken ct = default)
        => LifecycleAsync(id, (head, name, path) => StackCommands.Pull(head, name, path, exportsOnStdin: true), "Pulled", "Pull failed", ct);

    /// <summary><c>compose stop</c>: stops the stack's containers but keeps them (fast restart).</summary>
    public Task<(bool Ok, string Output)> StopAsync(long id, CancellationToken ct = default)
        => LifecycleAsync(id, (head, name, path) => StackCommands.Stop(head, name, path, exportsOnStdin: true), "Stopped", "Stop failed", ct, SelfStep.Refuse);

    /// <summary><c>compose start</c>: starts the stack's previously-stopped containers.</summary>
    public Task<(bool Ok, string Output)> StartAsync(long id, CancellationToken ct = default)
        => LifecycleAsync(id, (head, name, path) => StackCommands.Start(head, name, path, exportsOnStdin: true), "Started", "Start failed", ct);

    /// <summary>What a step does to the stack that runs MatDock itself.</summary>
    private enum SelfStep
    {
        /// <summary>The same as to any stack (it leaves the containers running).</summary>
        Same,

        /// <summary>It would stop MatDock: refused.</summary>
        Refuse,

        /// <summary>A restart: through the helper container.</summary>
        HandOver,
    }

    private async Task<(bool Ok, string Output)> LifecycleAsync(
        long id, Func<string, string, string, string> build, string? successStatus, string? failureStatus, CancellationToken ct, SelfStep self = SelfStep.Same)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        var prep = await PrepareHostAsync(stack, ct);
        if (!prep.Ok)
        {
            return (false, prep.Message);
        }

        var command = build(prep.Head!, stack.Name, EffectiveComposePath(stack));
        Func<Stream, CancellationToken, Task>? writeStdin = ExportsWriter(stack);
        if (self != SelfStep.Same && await SelfPlaceAsync(stack, prep, ct) is { } hit)
        {
            if (self == SelfStep.Refuse)
            {
                return (false, SelfRefusal);
            }

            if (hit.Target.HandOver() is not { } handover)
            {
                return (false, SelfHandover.NoHandover);
            }

            command = handover.Restart(prep.Head!, stack.Name);
            writeStdin = null;
        }

        return await ExecuteAndPersistAsync(stack, deploy: false, prep, command, writeStdin, ct,
            successStatus: successStatus, failureStatus: failureStatus);
    }

    // ---- Discovered (external) stacks: lifecycle by compose project label (no managed record) ----

    public Task<(bool Ok, string Output)> ProjectStartAsync(DockerEnvironment env, string project, CancellationToken ct = default)
        => ProjectActionAsync(env, project, StackCommands.ProjectStart, ct);

    /// <summary>Goes on with the paused containers of a stack, managed or not: Docker starts no paused one.</summary>
    public Task<(bool Ok, string Output)> UnpauseAsync(DockerEnvironment env, string project, CancellationToken ct = default)
        => ProjectActionAsync(env, project, StackCommands.ProjectUnpause, ct);

    public Task<(bool Ok, string Output)> ProjectStopAsync(DockerEnvironment env, string project, CancellationToken ct = default)
        => ProjectActionAsync(env, project, StackCommands.ProjectStop, ct, SelfStep.Refuse);

    public Task<(bool Ok, string Output)> ProjectRestartAsync(DockerEnvironment env, string project, CancellationToken ct = default)
        => ProjectActionAsync(env, project, StackCommands.ProjectRestart, ct, SelfStep.HandOver);

    /// <summary>
    /// Adopts a discovered (external) compose project into MatDock management: reads the project's compose
    /// file from the host (via its compose labels) and creates a managed <see cref="Stack"/> with that YAML.
    /// Does NOT touch the running containers — it only creates the definition so the stack becomes editable.
    /// </summary>
    public async Task<(bool Ok, string Message)> AdoptAsync(DockerEnvironment env, string project, CancellationToken ct = default)
    {
        if (!StackCommands.IsValidName(project))
        {
            return (false, "Invalid project name.");
        }
        if (!env.IsEnabled)
        {
            return (false, "Environment not available (disabled).");
        }
        if (await _db.Stacks.AnyAsync(s => s.Name == project && s.EnvironmentId == env.Id, ct))
        {
            return (false, "A managed stack with this name already exists in this environment.");
        }

        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var timeout = TimeSpan.FromSeconds(Math.Max(60, _options.SshTimeoutSeconds));

        string labelsJson;
        try
        {
            var (ok, output) = await ExecOnHostAsync(settings, StackCommands.AdoptInspect(head, project), null, timeout, ct, stream: false);
            if (!ok || string.IsNullOrWhiteSpace(output))
            {
                return (false, "Could not find a container for this project to read its compose file.");
            }
            labelsJson = output.Trim();
        }
        catch (Exception ex)
        {
            return (false, DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }

        string? configFiles = null, workingDir = null;
        try
        {
            using var doc = JsonDocument.Parse(labelsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("com.docker.compose.project.config_files", out var cf))
                {
                    configFiles = cf.GetString();
                }
                if (doc.RootElement.TryGetProperty("com.docker.compose.project.working_dir", out var wd))
                {
                    workingDir = wd.GetString();
                }
            }
        }
        catch
        {
            // fall through to the empty check below
        }

        if (string.IsNullOrWhiteSpace(configFiles))
        {
            return (false, "This project has no compose-file label, so it can't be imported automatically. Create it as a new stack instead.");
        }

        if (AdoptPath(configFiles, workingDir) is not { } target)
        {
            return (false, "The compose file named by the project's labels is not a .yml/.yaml file in a project folder, so it is not read.");
        }

        var (path, dir, fileName) = target;

        string yaml;
        try
        {
            var (ok, output) = await ExecOnHostAsync(settings, StackCommands.ReadProjectFile(head, dir, fileName, _options.HelperImage), null, timeout, ct, stream: false);
            if (!ok || string.IsNullOrWhiteSpace(output))
            {
                return (false, $"Could not read the compose file ({path}) from the host.");
            }
            yaml = output;
        }
        catch (Exception ex)
        {
            return (false, DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }

        // The project folder is where compose resolved the relative paths; MatDock's stack folder is another one.
        var projectDir = IsAbsoluteHostPath(workingDir ?? string.Empty) && !workingDir!.Contains("..", StringComparison.Ordinal) ? workingDir : dir;
        var (absolute, changed) = ComposeRelocate.Absolutize(yaml, projectDir.Replace('\\', '/'));
        var env2 = await ReadOptionalFileAsync(settings, head, projectDir, ".env", timeout, ct);

        var (created, message, _) = await CreateAsync(new StackInput
        {
            Name = project,
            EnvironmentId = env.Id,
            ComposeYaml = absolute,
            EnvContent = env2,
        }, ct);
        var notes = (changed > 0 ? $" {changed} relative path(s) now point to {projectDir}." : string.Empty) + (env2 is null ? string.Empty : " Its .env came along.");
        return (created, created ? $"Imported '{project}' as a managed stack.{notes} Review it before deploying." : message);
    }

    /// <summary>A small file of a host folder (read through the helper container), or null when it is not there.</summary>
    private async Task<string?> ReadOptionalFileAsync(SshConnectionSettings settings, string head, string dir, string fileName, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var (ok, output) = await ExecOnHostAsync(settings, StackCommands.ReadProjectFile(head, dir, fileName, _options.HelperImage), null, timeout, ct, stream: false);
            return ok && !string.IsNullOrWhiteSpace(output) ? output : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The compose files below a folder of an environment's host (four levels deep): their path, the name a stack would get (the file's <c>name:</c>, else
    /// its folder), whether such a project runs already and whether MatDock manages a stack of that name.
    /// </summary>
    public async Task<(IReadOnlyList<FoundCompose> Found, string? Error)> ScanFolderAsync(DockerEnvironment env, string folder, CancellationToken ct = default)
    {
        if (ImportFolderProblem(folder) is { } problem)
        {
            return ([], problem);
        }

        if (!env.IsEnabled)
        {
            return ([], "Environment not available (disabled).");
        }

        var root = folder.Trim().TrimEnd('/');
        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var timeout = TimeSpan.FromSeconds(Math.Max(60, _options.SshTimeoutSeconds));
        string listing;
        string projects;
        try
        {
            var (ok, output) = await ExecOnHostAsync(settings, StackCommands.ScanFolder(head, root, _options.HelperImage), null, timeout, ct, stream: false);
            if (!ok && string.IsNullOrWhiteSpace(output))
            {
                return ([], $"The folder {root} could not be read on the host.");
            }

            listing = output;
            projects = (await ExecOnHostAsync(settings, StackCommands.ComposeProjects(head), null, timeout, ct, stream: false)).Output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ([], DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }

        var running = projects.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        var managed = (await _db.Stacks.AsNoTracking().Where(s => s.EnvironmentId == env.Id).Select(s => s.Name).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var found = new List<FoundCompose>();
        foreach (var line in listing.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("/scan/", StringComparison.Ordinal))
            {
                continue;
            }

            var relative = line["/scan/".Length..];
            var fileName = relative[(relative.LastIndexOf('/') + 1)..];
            if (!IsComposeFileName(fileName) || relative.Split('/').Any(p => p is "node_modules" or ".git"))
            {
                continue;
            }

            var dir = relative.Contains('/') ? root + "/" + relative[..relative.LastIndexOf('/')] : root;
            var name = StackCommands.Slugify(dir[(dir.LastIndexOf('/') + 1)..]);
            found.Add(new FoundCompose(root + "/" + relative, dir, fileName, name, running.Contains(name), managed.Contains(name)));
        }

        return (found.OrderBy(f => f.Path, StringComparer.Ordinal).ToList(), null);
    }

    /// <summary>
    /// Takes compose files of a host folder over as stacks (not deployed): each file with its folder's <c>.env</c>, its relative paths pointing to the
    /// original folder (<see cref="ComposeRelocate"/>), named by the file's <c>name:</c> or <paramref name="names"/>. One line per file.
    /// </summary>
    public async Task<IReadOnlyList<(string Path, bool Ok, string Message)>> ImportAsync(DockerEnvironment env, IReadOnlyList<(string Path, string Name)> files, CancellationToken ct = default)
    {
        var results = new List<(string, bool, string)>();
        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var timeout = TimeSpan.FromSeconds(Math.Max(60, _options.SshTimeoutSeconds));
        foreach (var (path, wanted) in files)
        {
            var slash = path.LastIndexOf('/');
            var dir = slash > 0 ? path[..slash] : "/";
            var fileName = path[(slash + 1)..];
            if (ImportFolderProblem(dir) is not null || !IsComposeFileName(fileName))
            {
                results.Add((path, false, "Not a compose file in a project folder."));
                continue;
            }

            var yaml = await ReadOptionalFileAsync(settings, head, dir, fileName, timeout, ct);
            if (yaml is null)
            {
                results.Add((path, false, "The file could not be read."));
                continue;
            }

            var name = StackCommands.IsValidName(wanted) ? wanted : StackCommands.Slugify(ComposeName(yaml) ?? dir[(dir.LastIndexOf('/') + 1)..]);
            var (absolute, changed) = ComposeRelocate.Absolutize(yaml, dir);
            var envContent = await ReadOptionalFileAsync(settings, head, dir, ".env", timeout, ct);
            var (created, message, _) = await CreateAsync(new StackInput { Name = name, EnvironmentId = env.Id, ComposeYaml = absolute, EnvContent = envContent }, ct);
            results.Add((path, created, created
                ? $"'{name}' imported{(changed > 0 ? $", {changed} relative path(s) point to {dir}" : string.Empty)}{(envContent is null ? string.Empty : ", with its .env")}."
                : $"'{name}': {message}"));
        }

        return results;
    }

    /// <summary>Why a folder cannot be scanned or imported from (relative, the root, ".."), or null.</summary>
    public static string? ImportFolderProblem(string? folder)
    {
        var f = folder?.Trim().TrimEnd('/') ?? string.Empty;
        if (!f.StartsWith('/') || f.Length < 2)
        {
            return "An absolute folder on the host, not the root (e.g. /opt/stacks).";
        }

        return f.Split('/').Contains("..") || f.Any(c => c is '\n' or '\r' or '\0') ? "The folder must not contain \"..\"." : null;
    }

    /// <summary>The names compose looks for in a project folder (and their override and environment variants).</summary>
    public static bool IsComposeFileName(string fileName)
        => System.Text.RegularExpressions.Regex.IsMatch(fileName, @"^(docker-)?compose([.][\w.-]+)?\.ya?ml$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
           && !fileName.Contains(".override.", StringComparison.OrdinalIgnoreCase);

    /// <summary>The top-level <c>name:</c> of a compose file, or null.</summary>
    public static string? ComposeName(string yaml)
    {
        var line = yaml.Replace("\r\n", "\n").Split('\n').FirstOrDefault(l => l.StartsWith("name:", StringComparison.Ordinal));
        var value = line?["name:".Length..].Trim().Trim('"', '\'');
        return string.IsNullOrWhiteSpace(value) || value.Contains('$') ? null : value;
    }

    private static bool IsAbsoluteHostPath(string p)
        => p.StartsWith('/') || (p.Length >= 2 && char.IsLetter(p[0]) && p[1] == ':');

    private async Task<(bool Ok, string Output)> ProjectActionAsync(DockerEnvironment env, string project, Func<string, string, string> build, CancellationToken ct,
        SelfStep self = SelfStep.Same)
    {
        if (!StackCommands.IsValidName(project))
        {
            return (false, "Invalid project name.");
        }
        if (!env.IsEnabled)
        {
            return (false, "Environment not available (disabled).");
        }

        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var timeout = TimeSpan.FromSeconds(Math.Max(60, _options.MigrationTimeoutSeconds));
        try
        {
            if (self != SelfStep.Same && await SelfPlaceAsync(env.Id, project, settings, head, ct) is { } hit)
            {
                if (self == SelfStep.Refuse)
                {
                    return (false, SelfRefusal);
                }

                return hit.Target.HandOver() is { } handover
                    ? await ExecOnHostAsync(settings, handover.Restart(head, project), writeStdin: null, timeout, ct)
                    : (false, SelfHandover.NoHandover);
            }

            return await ExecOnHostAsync(settings, build(head, project), writeStdin: null, timeout, ct);
        }
        catch (Exception ex)
        {
            return (false, DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }
    }

    private async Task<(bool Ok, string Output)> InlineDeployAsync(Stack stack, DeployOptions options, CancellationToken ct)
    {
        var prep = await PrepareHostAsync(stack, ct);
        if (!prep.Ok)
        {
            return (false, prep.Message);
        }

        var (self, refusal) = await HandoverOfAsync(stack, prep, ct);
        if (refusal is not null)
        {
            return (false, refusal);
        }

        await LoginRegistriesAsync(prep, ct);

        // The compose file may have changed an image since the override was made: then the compose wins.
        var notes = ReconcileOverrides(stack, stack.ComposeYaml);
        var yaml = StackCommands.FilesOnStdin(stack.ComposeYaml, stack.EnvContent, ImageOverrides.Render(ImageOverrides.Of(stack)), StackSecrets.Exports(stack.SecretsJson));
        var command = StackCommands.Deploy(prep.Head!, stack.Name, options, PinnedOf(stack), self);
        var (ok, output) = await ExecuteAndPersistAsync(stack, deploy: true, prep, command,
            (s, c) => s.WriteAsync(yaml, c).AsTask(), ct,
            beforePersist: s => s.AppMetaJson = BuildAppMetaJson(s.ComposeYaml, null, null));
        return (ok, WithNotes((ok, output), notes));
    }

    private async Task<((bool Ok, string Output) Result, string? Commit)> GitDeployAsync(Stack stack, DeployOptions options, CancellationToken ct)
    {
        // Early exit before cloning if the environment is unavailable.
        var prep = await PrepareHostAsync(stack, ct);
        if (!prep.Ok)
        {
            return ((false, prep.Message), null);
        }

        GitCredentialSecret? secret = null;
        if (stack.GitCredentialId is > 0)
        {
            try
            {
                secret = await _gitCredentials.ResolveAsync(stack.GitCredentialId.Value, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stack {Name}: git credential decrypt failed.", stack.Name);
                return ((false, "Git credentials could not be decrypted (Data Protection key?)."), null);
            }

            if (secret is null)
            {
                return ((false, "The assigned Git credentials were not found."), null);
            }
        }

        string? workDir = null;
        try
        {
            var clone = await _gitRepo.CloneAndScanAsync(stack.GitRepoUrl!, stack.GitReference, secret, ct);
            workDir = clone.WorkDir;
            return (await DeployWorkDirAsync(stack, workDir, options, ct, clone.CommitSha), clone.CommitSha);
        }
        catch (GitOperationException ex)
        {
            stack.LastStatus = "Git error";
            try { await _db.SaveChangesAsync(ct); } catch { /* best effort */ }
            return ((false, ex.Message), null);
        }
        finally
        {
            if (workDir is not null)
            {
                GitRepositoryService.TryDelete(workDir);
            }
        }
    }

    /// <summary>
    /// Deploys a git-backed stack from an ALREADY-cloned working directory (skips the clone). Used by
    /// sync jobs that clone a repo once and deploy many compose files from the same tree. The caller
    /// owns <paramref name="workDir"/> and is responsible for deleting it.
    /// </summary>
    public Task<(bool Ok, string Output)> DeployFromWorkDirAsync(Stack stack, string workDir, bool pull, CancellationToken ct = default)
        => DeployFromWorkDirAsync(stack, workDir, new DeployRequest(new DeployOptions { Pull = pull }, DeployTrigger.Sync), null, ct);

    /// <summary>
    /// <see cref="DeployFromWorkDirAsync(Stack, string, bool, CancellationToken)"/> with a request (null options = the stack's own) and the commit of the
    /// clone, kept in the deploy history.
    /// </summary>
    public Task<(bool Ok, string Output)> DeployFromWorkDirAsync(Stack stack, string workDir, DeployRequest request, string? commitSha, CancellationToken ct = default)
    {
        var options = request.Options ?? DeployOptions.FromJson(stack.DeployOptionsJson);
        return RecordedAsync(stack, request, options, async () => (await DeployWorkDirAsync(stack, workDir, options, ct, commitSha), commitSha));
    }

    private async Task<(bool Ok, string Output)> DeployWorkDirAsync(Stack stack, string workDir, DeployOptions options, CancellationToken ct, string? commitSha = null)
    {
        var prep = await PrepareHostAsync(stack, ct);
        if (!prep.Ok)
        {
            return (false, prep.Message);
        }

        var composePath = EffectiveComposePath(stack);
        var composeFull = RepoFile(workDir, Path.Combine(workDir, composePath.Replace('/', Path.DirectorySeparatorChar)));
        if (composeFull is null || !File.Exists(composeFull))
        {
            stack.LastStatus = "Compose file missing";
            try { await _db.SaveChangesAsync(ct); } catch { /* best effort */ }
            return (false, $"Compose file not found in the repo: {composePath}");
        }

        var composeContent = await File.ReadAllTextAsync(composeFull, ct);
        var (self, refusal) = await HandoverOfAsync(stack, prep, ct);
        if (refusal is not null)
        {
            return (false, refusal);
        }

        await LoginRegistriesAsync(prep, ct);

        // Stream the tar straight into the SSH channel (no full-repo buffer in memory).
        var localDir = workDir;
        // The repo may have changed an image since the override was made: then the repo wins.
        var notes = ReconcileOverrides(stack, composeContent);
        var (envFile, dotEnv) = GitEnvFiles(stack, composePath);
        var command = StackCommands.GitSync(prep.Head!, stack.Name, composePath, options, PinnedOf(stack), ImageOverrides.Render(ImageOverrides.Of(stack)),
            envFile, dotEnv, exportsOnStdin: true, self);
        var exports = StackCommands.ExportsLine(ExportsOf(stack));
        var (ok, output) = await ExecuteAndPersistAsync(stack, deploy: true, prep, command,
            async (s, c) =>
            {
                // The exports line first (the script reads it before the tar), then the tree.
                await s.WriteAsync(exports, c);
                Git.RepoTar.Write(localDir, s);
            },
            ct, beforePersist: s =>
            {
                s.ComposeYaml = composeContent;
                s.AppMetaJson = BuildAppMetaJson(composeContent, localDir, composePath);
            });
        if (ok)
        {
            // The baseline of the next sync: which commit and which files of the compose folder run now.
            stack.GitTreeHash = ComposeTreeHash(workDir, composePath);
            stack.GitLastCommit = commitSha ?? stack.GitLastCommit;
            try { await _db.SaveChangesAsync(ct); } catch (Exception ex) { _logger.LogWarning(ex, "Stack {Name}: the sync baseline was not saved.", stack.Name); }
        }

        return (ok, WithNotes((ok, output), notes));
    }

    /// <summary>
    /// Resolves MatDock app metadata for a stack: the compose <c>x-matdock:</c> block, overlaid by a
    /// <c>matdock.yml|yaml|json</c> sidecar next to the compose (git only), with a file icon resolved to a
    /// data URL. Returns JSON for storage, or null when there is no app metadata. Never throws.
    /// </summary>
    private string? BuildAppMetaJson(string composeYaml, string? workDir, string? composePath)
    {
        AppMetadata? meta;
        try
        {
            meta = AppMetadataParser.FromCompose(composeYaml);

            if (workDir is not null && composePath is not null)
            {
                var composeFull = Path.Combine(workDir, composePath.Replace('/', Path.DirectorySeparatorChar));
                var dir = Path.GetDirectoryName(composeFull) ?? workDir;

                foreach (var sidecar in new[] { "matdock.yml", "matdock.yaml", "matdock.json" })
                {
                    var path = RepoFile(workDir, Path.Combine(dir, sidecar));
                    if (path is not null && File.Exists(path))
                    {
                        meta = AppMetadataParser.Merge(meta, AppMetadataParser.FromSidecar(File.ReadAllText(path), sidecar));
                        break;
                    }
                }

                meta = ResolveIconFile(meta, workDir, dir);
            }

            // An unresolved file reference (inline stack, or missing/oversized file) must not render as text.
            if (meta is not null && AppIcons.IsFileName(meta.Icon))
            {
                meta.Icon = null;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "App metadata parse failed.");
            return null;
        }

        return meta is null || meta.IsEmpty ? null : AppMetadataParser.ToJson(meta);
    }

    /// <summary>
    /// <paramref name="path"/> when it is a file inside the clone <paramref name="root"/> that is not reached through a symbolic
    /// link; null otherwise. A repository decides these paths (compose path, sidecar, icon), so a link or a <c>..</c> must not
    /// make MatDock read its own files (the keys, the database) into a stack.
    /// </summary>
    internal static string? RepoFile(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            return null;
        }

        for (var current = full; current.Length > fullRoot.Length; current = Path.GetDirectoryName(current) ?? fullRoot)
        {
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null)
            {
                return null;
            }
        }

        return full;
    }

    private static AppMetadata? ResolveIconFile(AppMetadata? meta, string root, string dir)
    {
        if (meta is null)
        {
            return null;
        }

        try
        {
            if (AppIcons.IsFileName(meta.Icon))
            {
                var path = RepoFile(root, Path.Combine(dir, meta.Icon!.Replace('/', Path.DirectorySeparatorChar)));
                meta.Icon = path is not null && File.Exists(path) ? AppIcons.ToDataUrl(File.ReadAllBytes(path), path) : null;
            }

            if (string.IsNullOrWhiteSpace(meta.Icon))
            {
                foreach (var name in AppIcons.DefaultFileNames)
                {
                    var path = RepoFile(root, Path.Combine(dir, name));
                    if (path is not null && File.Exists(path))
                    {
                        var url = AppIcons.ToDataUrl(File.ReadAllBytes(path), path);
                        if (url is not null)
                        {
                            meta.Icon = url;
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
            // best-effort icon resolution
        }

        return meta;
    }

    /// <summary>Lets compose on the environment check a compose file and its .env (nothing is deployed or kept). Output = compose's words.</summary>
    public Task<(bool Ok, string Output)> CheckComposeAsync(long environmentId, string composeYaml, string? envContent, CancellationToken ct = default)
        => CheckComposeAsync(environmentId, composeYaml, envContent, null, ct);

    /// <summary>The check with the secrets of a stack (as JSON), so compose resolves its variables as a deploy would.</summary>
    public async Task<(bool Ok, string Output)> CheckComposeAsync(long environmentId, string composeYaml, string? envContent, string? secretsJson, CancellationToken ct = default)
    {
        var env = await _environmentService.GetAsync(environmentId, ct);
        if (env is null || !env.IsEnabled)
        {
            return (false, "Environment not available (disabled or deleted).");
        }

        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        var files = StackCommands.FilesOnStdin(composeYaml ?? string.Empty, envContent, null, StackSecrets.Exports(secretsJson));
        try
        {
            return await ExecOnHostAsync(settings, StackCommands.CheckConfig(head), (s, c) => s.WriteAsync(files, c).AsTask(),
                TimeSpan.FromSeconds(Math.Max(30, _options.SshTimeoutSeconds)), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// The compose file an adopt reads, from the labels of the project's containers: the first of <c>config_files</c>, relative ones joined to
    /// <c>working_dir</c> (POSIX and Windows paths). The labels come from whoever started the containers, so only a <c>.yml</c>/<c>.yaml</c> file
    /// in a folder that is not a root of the file system, with no <c>..</c>, is read (its folder is mounted read-only to read it). Null otherwise.
    /// </summary>
    internal static (string Path, string Dir, string FileName)? AdoptPath(string configFiles, string? workingDir)
    {
        var first = configFiles.Split(',')[0].Trim();
        var path = IsAbsoluteHostPath(first) ? first : $"{(workingDir ?? ".").TrimEnd('/', '\\')}/{first}";
        var sep = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
        if (sep <= 0)
        {
            return null;
        }

        var dir = path[..sep];
        var fileName = path[(sep + 1)..];
        var segments = path.Split('/', '\\');
        var isRoot = dir.Length == 0 || dir == "/" || (dir.Length <= 3 && dir.Length >= 2 && dir[1] == ':');
        if (!IsAbsoluteHostPath(dir + "/") || isRoot || segments.Any(x => x == "..")
            || !(fileName.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || fileName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return (path, dir, fileName);
    }

    private sealed record HostPrep(bool Ok, string Message, SshConnectionSettings? Settings, string? Head, TimeSpan Timeout);

    /// <summary>What a stop or a removal of MatDock's own stack answers.</summary>
    public const string SelfRefusal =
        "This stack runs MatDock itself: stopped or removed from here, nobody could start it again. Do it on the host (docker compose stop / down).";

    /// <summary>What a stop, re-creation or scaling of MatDock's own service answers.</summary>
    public const string SelfServiceRefusal =
        "This service is MatDock itself: stopped, re-created or scaled from here, it would stop MatDock. Deploy or update the stack instead "
        + "(MatDock hands its restart to a helper container), or do it on the host.";

    /// <summary>
    /// Where MatDock's own container is when it belongs to <paramref name="stack"/> (its compose project on the stack's environment), else null. The
    /// answer per environment is kept (one <c>docker inspect</c> per environment and connection); an unclear failure is asked again next time.
    /// </summary>
    private async Task<SelfHit?> SelfPlaceAsync(Stack stack, HostPrep prep, CancellationToken ct)
        => await SelfPlaceAsync(stack.EnvironmentId, stack.Name, prep.Settings!, prep.Head!, ct);

    /// <summary>MatDock's container in a stack: its compose project and service, and the MatDock it is (this one, or the one behind a bridge).</summary>
    private sealed record SelfHit(SelfPlace Place, SelfTarget Target);

    private async Task<SelfHit?> SelfPlaceAsync(long environmentId, string project, SshConnectionSettings settings, string head, CancellationToken ct)
    {
        if (_self is null || await _self.TargetAsync(environmentId, settings, ct) is not { } target)
        {
            return null;
        }

        var id = target.Id;

        var key = SelfContainer.PlaceKey(environmentId, settings);
        if (!_self.TryGetPlace(key, out var place))
        {
            try
            {
                var (ok, output) = await ExecOnHostAsync(settings, SelfHandover.Inspect(head, id), null, TimeSpan.FromSeconds(30), ct, stream: false);
                place = SelfContainer.ParsePlace(ok, output, out var certain);
                if (certain)
                {
                    _self.SetPlace(key, place);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not tell whether MatDock runs on environment {Env}.", environmentId);
                return null;
            }
        }

        return place is not null && place.Project.Length > 0 && string.Equals(place.Project, project, StringComparison.Ordinal) ? new SelfHit(place, target) : null;
    }

    /// <summary>Whether the stack runs MatDock itself (for the page: a mark, and no stop or removal).</summary>
    public async Task<bool> IsSelfAsync(Stack stack, CancellationToken ct = default)
    {
        if (_self is null)
        {
            return false;
        }

        var prep = await PrepareHostAsync(stack, ct);
        return prep.Ok && await SelfPlaceAsync(stack, prep, ct) is not null;
    }

    /// <summary>Whether the compose project <paramref name="project"/> on <paramref name="env"/> runs MatDock itself.</summary>
    public async Task<bool> IsSelfProjectAsync(DockerEnvironment env, string project, CancellationToken ct = default)
    {
        if (_self is null || !StackCommands.IsValidName(project))
        {
            return false;
        }

        var settings = _environmentService.BuildSettings(env);
        return await SelfPlaceAsync(env.Id, project, settings, VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost), ct) is not null;
    }

    /// <summary>
    /// Gives the handed-over deploys of MatDock's own stack their result (after its restart): what the helper container left beside the stack's files.
    /// Answers how many are still waiting for it; one older than <paramref name="giveUpAfter"/> ends as failed without a result.
    /// </summary>
    public async Task<int> CompleteHandoversAsync(TimeSpan giveUpAfter, CancellationToken ct = default)
    {
        if (_history is null)
        {
            return 0;
        }

        var waiting = 0;
        foreach (var row in await _history.HandedOverAsync(ct))
        {
            var stack = await _db.Stacks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == row.StackId, ct);
            var prep = stack is null ? null : await PrepareHostAsync(stack, ct);
            string? output = null;
            if (stack is not null && prep is { Ok: true })
            {
                try
                {
                    var (done, said) = await ExecOnHostAsync(prep.Settings!, SelfHandover.ReadResult(stack.Name), null, TimeSpan.FromSeconds(30), ct, stream: false);
                    output = done ? said : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Stack {Name}: the result of the helper container could not be read yet.", row.StackName);
                }
            }

            if (output is not null)
            {
                var firstBreak = output.IndexOf('\n');
                var code = (firstBreak < 0 ? output : output[..firstBreak]).Trim();
                await _history.CompleteHandoverAsync(row, code == "0", firstBreak < 0 ? string.Empty : output[(firstBreak + 1)..].TrimEnd());
            }
            else if (DateTime.UtcNow - row.StartedAt > giveUpAfter)
            {
                await _history.CompleteHandoverAsync(row, false, null);
            }
            else
            {
                waiting++;
            }
        }

        return waiting;
    }

    /// <summary>For MatDock's own stack the handover of its last step (<see cref="SelfHandover"/>), or why it cannot be done here; nothing for any other stack.</summary>
    private async Task<(SelfHandover? Handover, string? Refusal)> HandoverOfAsync(Stack stack, HostPrep prep, CancellationToken ct)
    {
        if (await SelfPlaceAsync(stack, prep, ct) is not { } hit)
        {
            return (null, null);
        }

        return hit.Target.HandOver() is { } handover ? (handover, null) : (null, SelfHandover.NoHandover);
    }

    private async Task<HostPrep> PrepareHostAsync(Stack stack, CancellationToken ct)
    {
        var env = await _environmentService.GetAsync(stack.EnvironmentId, ct);
        if (env is null || !env.IsEnabled)
        {
            return new HostPrep(false, "Environment not available (disabled or deleted).", null, null, default);
        }

        var settings = _environmentService.BuildSettings(env);
        var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
        // compose can pull images / a git tar can be sizeable -> allow a generous timeout.
        var timeout = TimeSpan.FromSeconds(Math.Max(120, _options.MigrationTimeoutSeconds));
        return new HostPrep(true, string.Empty, settings, head, timeout);
    }

    /// <summary>Runs a host command (optionally streaming <paramref name="stdin"/>) and persists the stack
    /// status. A failing DB save never turns a successful host operation into a reported failure.</summary>
    private async Task<(bool Ok, string Output)> ExecuteAndPersistAsync(
        Stack stack, bool deploy, HostPrep prep, string command,
        Func<Stream, CancellationToken, Task>? writeStdin, CancellationToken ct,
        Action<Stack>? beforePersist = null, string? successStatus = null, string? failureStatus = null)
    {
        bool ok;
        string output;
        try
        {
            (ok, output) = await ExecOnHostAsync(prep.Settings!, command, writeStdin, prep.Timeout, ct);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Stack {Name} host op (deploy={Deploy}) failed.", stack.Name, deploy);
            stack.LastStatus = "Error";
            try { await _db.SaveChangesAsync(ct); } catch { /* best effort */ }
            if (deploy) { await _events.PublishAsync(ScheduleEvent.DeployFailed, stack.EnvironmentId, stack.Name, ct); }
            return (false, DockerErrorMessages.IsSshError(ex) ? DockerErrorMessages.DescribeSshError(ex) : $"Error: {ex.Message}");
        }

        beforePersist?.Invoke(stack);
        if (deploy && ok)
        {
            stack.LastDeployedAt = DateTime.UtcNow;
        }
        stack.LastStatus = ok
            ? (successStatus ?? (deploy ? "Deployed" : "Stopped"))
            : (failureStatus ?? (deploy ? "Deploy failed" : "Down failed"));
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) { _logger.LogWarning(ex, "Stack {Name}: status save after host op failed.", stack.Name); }

        if (deploy && !ok) { await _events.PublishAsync(ScheduleEvent.DeployFailed, stack.EnvironmentId, stack.Name, ct); }

        return (ok, string.IsNullOrWhiteSpace(output) ? (ok ? "OK." : "Failed.") : output.Trim());
    }

    /// <summary>
    /// Logs the target host into every enabled registry that has credentials, so private images can be
    /// pulled by the following <c>compose up/pull</c>. Best-effort: a failed login is logged, not fatal
    /// (the image may be public, or served by another registry).
    /// </summary>
    private async Task LoginRegistriesAsync(HostPrep prep, CancellationToken ct)
    {
        IReadOnlyList<RegistryLogin> logins;
        try
        {
            logins = await _registries.GetEnabledLoginsAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load registry credentials for login.");
            return;
        }

        foreach (var reg in logins)
        {
            if (string.IsNullOrWhiteSpace(reg.Username) || string.IsNullOrWhiteSpace(reg.Token))
            {
                continue; // anonymous entry — nothing to log in with
            }

            try
            {
                var command = StackCommands.Login(prep.Head!, reg.Host, reg.Username);
                var token = Encoding.UTF8.GetBytes(reg.Token);
                var (ok, output) = await ExecOnHostAsync(prep.Settings!, command,
                    (s, c) => s.WriteAsync(token, c).AsTask(), TimeSpan.FromSeconds(30), ct, stream: false);
                if (!ok)
                {
                    _logger.LogWarning("docker login {Host} failed: {Output}", reg.Host, output.Trim());
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "docker login {Host} errored.", reg.Host);
            }
        }
    }

    private async Task<(bool Ok, string Output)> ExecOnHostAsync(
        SshConnectionSettings settings, string command,
        Func<Stream, CancellationToken, Task>? writeStdin, TimeSpan timeout, CancellationToken ct, bool stream = true)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        using var client = _hostSessionFactory.Create(settings);
        await client.ConnectAsync(cts.Token);

        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = timeout;

        // With an ambient sink (an API operation) the output is read live and forwarded as it arrives.
        var sink = stream ? CommandOutput.Current : null;
        // The JSON progress of a pull becomes readable lines again (and the download a line per tenth), for the console and the history alike.
        var progress = sink is null ? null : new ComposeProgressLines(sink);
        if (progress is not null)
        {
            cmd.BufferOutput = false;
        }

        var async = cmd.BeginExecute();
        if (writeStdin is not null)
        {
            // SSH.NET 2026: input stream only after BeginExecute opened the channel. The writer streams
            // directly to the channel (e.g. a tar of the repo) so we never buffer the whole payload.
            var input = cmd.CreateInputStream();
            try
            {
                await writeStdin(input, cts.Token);
            }
            finally
            {
                // Always send EOF so the remote `cat`/`tar` unblocks, even if the write failed/timed out.
                input.Close();
            }
        }

        if (progress is null)
        {
            cmd.EndExecute(async);
            return (cmd.ExitStatus == 0, ComposeProgressLines.ConvertAll(cmd.Result ?? string.Empty));
        }

        var output = await PumpOutputAsync(cmd, progress.Write, cts.Token);
        progress.Flush();
        cmd.EndExecute(async);
        return (cmd.ExitStatus == 0, ComposeProgressLines.ConvertAll(output));
    }

    /// <summary>Reads a command's (merged) output until it ends, forwarding every chunk to <paramref name="sink"/>.
    /// A command that hangs past the timeout is disposed (process killed / channel closed) so the read ends.</summary>
    private static async Task<string> PumpOutputAsync(IHostCommand cmd, Action<string> sink, CancellationToken ct)
    {
        var all = new StringBuilder();
        using var abort = ct.Register(cmd.Dispose);
        try
        {
            using var reader = new StreamReader(cmd.OutputStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            var buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
            {
                var chunk = new string(buffer, 0, read);
                all.Append(chunk);
                try { sink(chunk); } catch { /* a failing sink never breaks the command */ }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException && ct.IsCancellationRequested)
        {
            // aborted by the timeout above; EndExecute reports the failure
        }

        return all.ToString();
    }

    /// <summary>
    /// A sync of a Git stack (schedule, webhook, "Sync now"): asks the repository for its newest commit; with no new commit nothing happens. With one, the
    /// clone's compose folder is compared with what the last deploy ran (<see cref="Stack.GitTreeHash"/>): only a change there deploys. With
    /// <paramref name="force"/> it deploys anyway.
    /// </summary>
    public async Task<GitSyncResult> SyncGitAsync(long id, DeployRequest request, bool force = false, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return new GitSyncResult(GitSyncOutcome.Failed, "Stack not found.");
        }

        if (!stack.IsGitBacked)
        {
            return new GitSyncResult(GitSyncOutcome.Failed, "The stack is not deployed from a Git repository.");
        }

        GitCredentialSecret? secret = null;
        if (stack.GitCredentialId is > 0)
        {
            try
            {
                secret = await _gitCredentials.ResolveAsync(stack.GitCredentialId.Value, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new GitSyncResult(GitSyncOutcome.Failed, "Git credentials could not be decrypted (Data Protection key?).");
            }
        }

        if (!force)
        {
            var head = await _gitRepo.GetRemoteHeadShaAsync(stack.GitRepoUrl!, stack.GitReference, secret, ct);
            if (head is not null && string.Equals(head, stack.GitLastCommit, StringComparison.OrdinalIgnoreCase))
            {
                return new GitSyncResult(GitSyncOutcome.Skipped, $"No new commits ({Short(head)}).", head);
            }
        }

        string? workDir = null;
        try
        {
            var clone = await _gitRepo.CloneAndScanAsync(stack.GitRepoUrl!, stack.GitReference, secret, ct);
            workDir = clone.WorkDir;
            var hash = ComposeTreeHash(workDir, EffectiveComposePath(stack));
            if (!force && stack.GitTreeHash is not null && string.Equals(hash, stack.GitTreeHash, StringComparison.Ordinal))
            {
                stack.GitLastCommit = clone.CommitSha ?? stack.GitLastCommit;
                await _db.SaveChangesAsync(ct);
                return new GitSyncResult(GitSyncOutcome.Skipped, $"New commit {Short(clone.CommitSha)}, but nothing changed in the compose file's folder.", clone.CommitSha);
            }

            var (ok, output) = await DeployFromWorkDirAsync(stack, workDir, request, clone.CommitSha, ct);
            return new GitSyncResult(ok ? GitSyncOutcome.Deployed : GitSyncOutcome.Failed, output, clone.CommitSha);
        }
        catch (GitOperationException ex)
        {
            return new GitSyncResult(GitSyncOutcome.Failed, ex.Message);
        }
        finally
        {
            if (workDir is not null)
            {
                GitRepositoryService.TryDelete(workDir);
            }
        }
    }

    /// <summary>The newest commit of a Git stack's branch in the repository (a cheap lookup, no clone); null when it cannot be read.</summary>
    public async Task<string?> RemoteHeadAsync(long id, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is not { IsGitBacked: true })
        {
            return null;
        }

        try
        {
            var secret = stack.GitCredentialId is > 0 ? await _gitCredentials.ResolveAsync(stack.GitCredentialId.Value, ct) : null;
            return await _gitRepo.GetRemoteHeadShaAsync(stack.GitRepoUrl!, stack.GitReference, secret, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Stack {Name}: the newest commit could not be read.", stack.Name);
            return null;
        }
    }

    private static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "?" : sha[..Math.Min(8, sha.Length)];

    /// <summary>
    /// A hash of the files in the folder of the compose file inside a clone (relative path and content of each, in a fixed order; <c>.git</c> left out):
    /// equal hashes mean a deploy would ship the same files for this stack.
    /// </summary>
    public static string ComposeTreeHash(string workDir, string composePath)
    {
        var folder = Path.GetFullPath(workDir);
        var slash = composePath.LastIndexOf('/');
        if (slash > 0)
        {
            folder = RepoFile(workDir, Path.Combine(workDir, composePath[..slash].Replace('/', Path.DirectorySeparatorChar))) ?? folder;
        }

        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        if (Directory.Exists(folder))
        {
            var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => (Full: f, Rel: Path.GetRelativePath(folder, f).Replace('\\', '/')))
                .Where(f => !f.Rel.StartsWith(".git/", StringComparison.Ordinal) && f.Rel != ".git")
                .OrderBy(f => f.Rel, StringComparer.Ordinal);
            foreach (var (full, rel) in files)
            {
                sha.AppendData(Encoding.UTF8.GetBytes(rel + "\n"));
                sha.AppendData(File.ReadAllBytes(full));
                sha.AppendData([0]);
            }
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>What the commands of a stack hand to compose as environment variables: its secrets, and for a Git stack its variables (they override the
    /// repository's <c>.env</c>). Null when there are none.</summary>
    private static string? ExportsOf(Stack stack) => StackSecrets.Exports(stack.SecretsJson, stack.IsGitBacked ? stack.EnvContent : null);

    /// <summary>Writes the exports line (<see cref="StackCommands.ExportsLine"/>) as the stdin of a command.</summary>
    private static Func<Stream, CancellationToken, Task> ExportsWriter(Stack stack)
    {
        var line = StackCommands.ExportsLine(ExportsOf(stack));
        return (s, c) => s.WriteAsync(line, c).AsTask();
    }

    /// <summary>
    /// The env file of a Git stack (<see cref="Stack.GitEnvFile"/>) and the repository's <c>.env</c>, both beside the compose file and relative to the
    /// repository root; (null, null) without an env file.
    /// </summary>
    internal static (string? EnvFile, string? DotEnv) GitEnvFiles(Stack stack, string composePath)
    {
        var file = stack.GitEnvFile is { } raw && !raw.TrimStart().StartsWith('/') ? VolumeFileCommands.NormalizeRelPath(raw) : null;
        if (string.IsNullOrEmpty(file))
        {
            return (null, null);
        }

        var slash = composePath.LastIndexOf('/');
        var dir = slash > 0 ? composePath[..slash] + "/" : string.Empty;
        var envFile = VolumeFileCommands.NormalizeRelPath(dir + file);
        var dotEnv = dir + ".env";
        return StackCommands.IsSafeEnvFilePath(envFile) && StackCommands.IsSafeEnvFilePath(dotEnv) ? (envFile, dotEnv) : (null, null);
    }

    /// <summary>Repo-relative compose file path for the stack (validated at save time). Defaults to
    /// <c>docker-compose.yml</c> for inline stacks and when the git path is empty.</summary>
    private static string EffectiveComposePath(Stack stack)
    {
        if (!stack.IsGitBacked)
        {
            return "docker-compose.yml";
        }

        var norm = VolumeFileCommands.NormalizeRelPath(stack.GitComposePath);
        return string.IsNullOrEmpty(norm) ? "docker-compose.yml" : norm;
    }

    private static void Apply(Stack stack, StackInput input)
    {
        stack.Name = input.Name.Trim();
        stack.EnvironmentId = input.EnvironmentId;
        if (input.ManagedBy is not null)
        {
            stack.ManagedBy = string.IsNullOrWhiteSpace(input.ManagedBy) ? null : input.ManagedBy.Trim();
        }

        if (input.Tags is not null)
        {
            stack.Tags = TagService.Join(TagService.Parse(input.Tags));
        }

        if (input.Icon is not null)
        {
            stack.Icon = string.IsNullOrWhiteSpace(input.Icon) ? null : input.Icon.Trim();
        }

        var repo = string.IsNullOrWhiteSpace(input.GitRepoUrl) ? null : input.GitRepoUrl.Trim();
        stack.GitRepoUrl = repo;

        if (repo is null)
        {
            // Inline stack: keep the editor YAML + .env, clear any git source.
            stack.GitReference = null;
            stack.GitComposePath = null;
            stack.GitCredentialId = null;
            stack.GitEnvFile = null;
            stack.GitSyncCron = null;
            stack.ComposeYaml = input.ComposeYaml ?? string.Empty;
            stack.EnvContent = string.IsNullOrWhiteSpace(input.EnvContent) ? null : input.EnvContent;
        }
        else
        {
            // Git-backed: ComposeYaml is a cache filled on deploy; don't overwrite from the (hidden) editor.
            // The repo carries its own .env, so MatDock does not manage one.
            stack.GitReference = string.IsNullOrWhiteSpace(input.GitReference) ? null : input.GitReference.Trim();
            stack.GitComposePath = string.IsNullOrWhiteSpace(input.GitComposePath) ? null : input.GitComposePath.Trim();
            stack.GitCredentialId = input.GitCredentialId is > 0 ? input.GitCredentialId : null;
            stack.GitEnvFile = string.IsNullOrWhiteSpace(input.GitEnvFile) ? null : input.GitEnvFile.Trim();
            stack.GitSyncCron = string.IsNullOrWhiteSpace(input.GitSyncCron) ? null : input.GitSyncCron.Trim();
            // The repository's .env stays its own; these variables override it (handed to compose at deploy, not written over the file).
            stack.EnvContent = string.IsNullOrWhiteSpace(input.EnvContent) ? null : input.EnvContent;
        }
    }

    /// <summary>The icon and the Git source of an input; null when both are valid.</summary>
    private static string? Validate(StackInput input) => StackIcons.Problem(input.Icon) ?? ValidateGit(input);

    /// <summary>Validates the optional git source. Returns null when valid (or inline).</summary>
    private static string? ValidateGit(StackInput input)
    {
        if (string.IsNullOrWhiteSpace(input.GitRepoUrl))
        {
            return null; // inline stack
        }

        var url = input.GitRepoUrl.Trim();
        if (!Git.GitUrls.IsSupported(url))
        {
            return Git.GitUrls.Requirement;
        }

        // Validate the same (trimmed) value that Apply stores and EffectiveComposePath later normalizes.
        if (!string.IsNullOrWhiteSpace(input.GitComposePath)
            && VolumeFileCommands.NormalizeRelPath(input.GitComposePath.Trim()) is null)
        {
            return "Invalid compose path (no absolute paths or \"..\").";
        }

        if (!string.IsNullOrWhiteSpace(input.GitEnvFile))
        {
            var composePath = VolumeFileCommands.NormalizeRelPath(input.GitComposePath?.Trim()) is { Length: > 0 } path ? path : "docker-compose.yml";
            if (GitEnvFiles(new Stack { GitEnvFile = input.GitEnvFile.Trim() }, composePath).EnvFile is null)
            {
                return "Invalid env file: a path beside the compose file (letters, digits, . _ - and /, no \"..\").";
            }
        }

        if (!string.IsNullOrWhiteSpace(input.GitSyncCron) && !Backups.CronSchedule.IsValid(input.GitSyncCron.Trim()))
        {
            return "Invalid cron for the automatic sync (five fields, e.g. */15 * * * *).";
        }

        return null;
    }

    /// <summary>Puts back the secret variables of a bundle backup (all of them, as JSON).</summary>
    public async Task RestoreSecretsAsync(long id, string json, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is not null)
        {
            stack.SecretsJson = StackSecrets.ToJson(StackSecrets.Parse(json));
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Changes the secret variables of a stack: <paramref name="set"/> adds or replaces (a value as given, empty allowed), <paramref name="remove"/> drops.
    /// Nothing is saved when one name or value is not valid (<see cref="StackSecrets.Problem"/>).
    /// </summary>
    public async Task<(bool Ok, string Message)> SetSecretsAsync(long id, IReadOnlyDictionary<string, string> set, IEnumerable<string> remove, CancellationToken ct = default)
    {
        var stack = await _db.Stacks.FirstOrDefaultAsync(s => s.Id == id, ct);
        if (stack is null)
        {
            return (false, "Stack not found.");
        }

        foreach (var (name, value) in set)
        {
            if (StackSecrets.Problem(name, value) is { } problem)
            {
                return (false, problem);
            }
        }

        var secrets = StackSecrets.Parse(stack.SecretsJson);
        foreach (var name in remove)
        {
            secrets.Remove(name);
        }

        foreach (var (name, value) in set)
        {
            secrets[name] = value;
        }

        stack.SecretsJson = StackSecrets.ToJson(secrets);
        await _db.SaveChangesAsync(ct);
        return (true, secrets.Count == 1 ? "1 secret." : $"{secrets.Count} secrets.");
    }
}
