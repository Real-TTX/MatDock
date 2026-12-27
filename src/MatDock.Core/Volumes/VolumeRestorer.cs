using MatDock.Core.Backups;
using MatDock.Core.Configuration;
using MatDock.Core.Containers;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Core.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MatDock.Core.Volumes;

/// <summary>One archive and the volume it goes into; <paramref name="SizeBytes"/> and <paramref name="Sha256"/> as the backup wrote them down (null: unknown).</summary>
public sealed record RestoreItem(string FileName, string Volume, long? SizeBytes = null, string? Sha256 = null);

/// <summary>What to restore into, and how.</summary>
public sealed record RestorePlan(IReadOnlyList<RestoreItem> Items)
{
    /// <summary>Replace the data of volumes that hold some; without it such a volume stops the restore.</summary>
    public bool Overwrite { get; init; }

    /// <summary>The stack to hold still as a whole while the data changes places, besides whatever uses the volumes.</summary>
    public string? Project { get; init; }

    /// <summary>Hold the containers still (else the data changes under them).</summary>
    public bool StopApp { get; init; }

    /// <summary>The stack a volume that is not there yet is made for (its compose labels).</summary>
    public string? VolumesOf { get; init; }

    public Action<string>? Log { get; init; }
}

/// <summary>How it ended. After a success the app is still stopped (<see cref="Pause"/>): the caller starts or deploys it. After a failure it runs again.</summary>
public sealed record RestoreOutcome(bool Ok, string Message, long Bytes = 0, AppPause? Pause = null);

/// <summary>
/// Restores volumes so that a restore that cannot be finished changes nothing: every archive is unpacked next to the data of today and checked while the app
/// still runs, then the app is held still, old and new change places, and only when that worked for every volume the old data goes
/// (<see cref="VolumeSwapCommands"/>). What is open is in the <see cref="BackupJournal"/>, for a MatDock that ends in between.
/// </summary>
public sealed class VolumeRestorer(
    BackupJournal journal,
    IHostSessionFactory hosts,
    EnvironmentService environments,
    IOptions<MatDockOptions> options,
    ILogger<VolumeRestorer> logger,
    SelfContainer? self = null)
{
    private static readonly TimeSpan SwapTimeout = TimeSpan.FromHours(1);
    private static readonly TimeSpan RemoveTimeout = TimeSpan.FromHours(6);

    private sealed record Staged(RestoreItem Item, string Id, BackupStep Step);

    private sealed class RestoreStopped(string message) : Exception(message);

    public async Task<RestoreOutcome> RunAsync(IBackupStorage storage, RestorePlan plan, DockerEnvironment environment, CancellationToken ct = default)
    {
        if (plan.Items.FirstOrDefault(i => !VolumeCommands.IsValidVolumeName(i.Volume)) is { } invalid)
        {
            return new RestoreOutcome(false, $"Invalid target volume name: '{invalid.Volume}'.");
        }

        if (await journal.BusyAsync(environment.Id, plan.Items.Select(i => i.Volume).ToList(), ct) is { } busy)
        {
            return new RestoreOutcome(false, busy);
        }

        var staged = new List<Staged>();
        AppPause? pause = null;
        IDisposable? exchange = null;
        var replaced = false;
        try
        {
            var settings = environments.BuildSettings(environment);
            var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
            var volumes = plan.Items.Select(i => i.Volume).ToList();
            var me = self is null ? null : await self.TargetAsync(environment.Id, settings, ct);
            using var client = hosts.Create(settings);
            await client.ConnectAsync(ct);

            var running = ContainerQuiesce.FindRunning(client, head, plan.StopApp ? plan.Project : null, volumes, options.Value.SshTimeoutSeconds)
                ?? throw new RestoreStopped("Docker did not say which containers use the data.");
            if (me is not null && running.Any(c => me.Is(c.Id)))
            {
                // Its data exchanged under it would break the running MatDock.
                throw new RestoreStopped("MatDock itself uses this data: restore it on the host while MatDock is stopped.");
            }

            // 1. Everything next to the data of today, checked. The app runs.
            var inPlace = new List<RestoreItem>();
            long bytes = 0;
            foreach (var item in plan.Items)
            {
                ct.ThrowIfCancellationRequested();
                Prepare(client, head, item, plan);
                if (HasRoom(client, head, item, plan.Overwrite))
                {
                    plan.Log?.Invoke($"==> Unpacking {item.Volume} next to its data");
                    bytes += await StageAsync(client, head, storage, item, environment.Id, staged, ct);
                }
                else
                {
                    plan.Log?.Invoke($"==> Checking the archive of {item.Volume} (no room to unpack it next to its data)");
                    await using var source = await storage.OpenReadAsync(item.FileName, ct);
                    using var meter = new TarMeter();
                    bytes += await StreamPump.CopyAsync(source, Stream.Null, Stall, meter, ct);
                    Check(item, meter);
                    inPlace.Add(item);
                }
            }

            ct.ThrowIfCancellationRequested();

            // 2. The app still, then old and new change places. From here on it goes through or back, never half.
            exchange = BackupJournal.Exchange(environment.Id);
            if (plan.StopApp)
            {
                plan.Log?.Invoke("==> Stopping the app");
                pause = await AppPause.StopAsync(journal, hosts, settings, head, environment.Id, plan.Project, volumes, me, options.Value.SshTimeoutSeconds, ct);
                if (pause.Problem is { } problem)
                {
                    throw new RestoreStopped($"The app could not be stopped: {problem}.");
                }
            }

            plan.Log?.Invoke("==> Exchanging the data");
            foreach (var s in staged)
            {
                Must(Run(client, VolumeSwapCommands.Swap(s.Item.Volume, Image, s.Id, head), SwapTimeout), s.Item, "The data could not be exchanged");
            }

            foreach (var item in inPlace)
            {
                replaced = true;
                await using var source = await storage.OpenReadPatientlyAsync(item.FileName);
                using var meter = new TarMeter();
                await ImportAsync(client, VolumeCommands.Import(item.Volume, Image, head, clearFirst: plan.Overwrite), source, item, meter, CancellationToken.None);
            }

            // 3. All of it is there: no way back from here, also after a restart.
            await journal.TurnIntoAsync(staged.Select(s => s.Step).ToList(), BackupStepKind.FinishRestore);
            foreach (var s in staged.ToList())
            {
                staged.Remove(s);
                if (Run(client, VolumeSwapCommands.Finish(s.Item.Volume, Image, s.Id, head), RemoveTimeout).ExitStatus == 0)
                {
                    await journal.DoneAsync(s.Step);
                }
                else
                {
                    await journal.LeaveAsync(s.Step);
                }
            }

            return new RestoreOutcome(true, string.Empty, bytes, pause);
        }
        catch (Exception ex)
        {
            if (ex is not RestoreStopped)
            {
                logger.LogInformation(ex, "Restore of {Volumes} on env {Env} failed.", string.Join(", ", plan.Items.Select(i => i.Volume)), environment.Id);
            }

            var reason = ex switch
            {
                RestoreStopped => ex.Message,
                FileNotFoundException => "The backup file no longer exists at the target.",
                OperationCanceledException => "The restore was stopped.",
                _ => $"Error: {Innermost(ex).Message}",
            };
            return new RestoreOutcome(false, $"{reason} {await GoBackAsync(environment, staged, pause, replaced)}");
        }
        finally
        {
            exchange?.Dispose();
        }
    }

    private string Image => options.Value.HelperImage;

    private TimeSpan Stall => TimeSpan.FromSeconds(Math.Max(30, options.Value.BackupStallSeconds));

    private void Prepare(IHostSession client, string head, RestoreItem item, RestorePlan plan)
    {
        Must(Run(client, VolumeCommands.CreateForStack(item.Volume, plan.VolumesOf, head)), item, "The volume could not be created");
        if (plan.Overwrite)
        {
            return;
        }

        // Fail closed: if emptiness cannot be positively verified, do not risk overwriting data.
        var count = Run(client, VolumeCommands.CountEntries(item.Volume, Image, head));
        if (count.ExitStatus != 0 || !int.TryParse(count.StdOut.Trim(), out var entries))
        {
            throw new RestoreStopped($"Target volume '{item.Volume}' could not be checked - restore aborted: {FirstLine(count.StdErr)}");
        }

        if (entries > 0)
        {
            throw new RestoreStopped($"Target volume '{item.Volume}' already contains data. Enable \"Overwrite\" to overwrite it.");
        }
    }

    /// <summary>
    /// Whether the unpacked archive fits next to the data of today. False: only in its place (the archive is read and checked completely first).
    /// Throws when it does not even fit there: then today's data must stay.
    /// </summary>
    private bool HasRoom(IHostSession client, string head, RestoreItem item, bool overwrite)
    {
        if (item.SizeBytes is not > 0
            || VolumeShares.ParseDiskFree(Run(client, VolumeCommands.DiskFree(item.Volume, Image, head)).StdOut) is not { } disk
            || disk.Free >= item.SizeBytes + item.SizeBytes / 50)
        {
            return true;
        }

        var used = Run(client, VolumeSwapCommands.Used(item.Volume, Image, head), SwapTimeout).StdOut.Split('\t', ' ')[0].Trim();
        if (overwrite && long.TryParse(used, out var kib) && disk.Free + kib * 1024 >= item.SizeBytes + item.SizeBytes / 50)
        {
            return false;
        }

        throw new RestoreStopped($"There is not enough free space for '{item.Volume}': it needs {VolumeMigrationResult.FormatBytes(item.SizeBytes.Value)}, "
            + $"{VolumeMigrationResult.FormatBytes(disk.Free)} are free.");
    }

    private async Task<long> StageAsync(IHostSession client, string head, IBackupStorage storage, RestoreItem item, long environmentId, List<Staged> staged, CancellationToken ct)
    {
        await using var source = await storage.OpenReadAsync(item.FileName, ct);
        var id = VolumeSwapCommands.NewId();
        var helper = VolumeCommands.HelperName("restore");
        var helperStep = await journal.OpenAsync(environmentId, BackupStepKind.RemoveHelper, helper);
        staged.Add(new Staged(item, id, await journal.OpenAsync(environmentId, BackupStepKind.UndoRestore, $"{item.Volume}|{id}")));
        using var meter = new TarMeter();
        try
        {
            return await ImportAsync(client, VolumeSwapCommands.Stage(item.Volume, Image, id, head, helper), source, item, meter, ct);
        }
        finally
        {
            // Gone already when it ended by itself; an aborted one must not write into the volume any more.
            Run(client, VolumeCommands.RemoveHelper(helper, head));
            await journal.DoneAsync(helperStep);
        }
    }

    private async Task<long> ImportAsync(IHostSession client, string command, Stream source, RestoreItem item, TarMeter meter, CancellationToken ct)
    {
        using var import = client.CreateCommand(command);
        import.CommandTimeout = Timeout.InfiniteTimeSpan;
        // SSH.NET 2026: CreateInputStream() requires an open channel, which BeginExecute() opens
        // synchronously — so it must be called AFTER BeginExecute(), never before.
        var running = import.BeginExecute();
        var input = import.CreateInputStream();
        long bytes;
        try
        {
            bytes = await StreamPump.CopyAsync(source, input, Stall, meter, ct);
        }
        catch (IOException) when (import.ExitStatus is > 0 || Ended(import, input, running))
        {
            // tar gave up first (a full disk): its reason says more than the broken pipe.
            throw new RestoreStopped($"'{item.Volume}' could not be unpacked: {FirstLine(import.Error)}.");
        }

        input.Close();
        await Task.Run(() => import.EndExecute(running), CancellationToken.None).WaitAsync(SwapTimeout, CancellationToken.None);
        Check(item, meter);
        // Require an explicit success; null exit status = command killed / channel died = failure.
        if (import.ExitStatus != 0)
        {
            throw new RestoreStopped($"'{item.Volume}' could not be unpacked: {FirstLine(import.Error)}.");
        }

        return bytes;
    }

    private static bool Ended(IHostCommand command, Stream input, IAsyncResult running)
    {
        try
        {
            input.Close();
        }
        catch (Exception)
        {
            // The pipe is broken anyway.
        }

        try
        {
            command.EndExecute(running);
            return command.ExitStatus is > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void Check(RestoreItem item, TarMeter meter)
    {
        if (meter.Problem(item.Sha256, item.SizeBytes) is { } problem)
        {
            throw new RestoreStopped($"The backup of '{item.Volume}' is damaged: {problem}.");
        }
    }

    /// <summary>Puts everything back as it was and says so.</summary>
    private async Task<string> GoBackAsync(DockerEnvironment environment, List<Staged> staged, AppPause? pause, bool replaced)
    {
        var open = new List<Staged>(staged);
        try
        {
            var settings = environments.BuildSettings(environment);
            var head = VolumeCommands.DockerHead(settings.UseSudo, settings.DockerHost);
            using var client = hosts.Create(settings);
            await client.ConnectAsync(CancellationToken.None);
            foreach (var s in staged)
            {
                if (Run(client, VolumeSwapCommands.Undo(s.Item.Volume, Image, s.Id, head), SwapTimeout).ExitStatus == 0)
                {
                    open.Remove(s);
                    await journal.DoneAsync(s.Step);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "A restore on env {Env} could not be taken back yet.", environment.Id);
        }

        if (open.Count > 0)
        {
            // The app stays stopped until its data is whole again; the recovery does both.
            await journal.LeaveAsync(open.Select(o => o.Step).ToList());
            if (pause is not null)
            {
                await pause.LeaveAsync();
            }

            return "The data from before could not be put back yet; MatDock keeps trying.";
        }

        var warning = pause is null ? null : await pause.StartAsync();
        var state = replaced ? "The data of a volume that had no room for both is incomplete: restore it again." : "Nothing was changed.";
        return warning is null ? state : $"{state} {warning}";
    }

    private static void Must((int ExitStatus, string StdOut, string StdErr) result, RestoreItem item, string what)
    {
        if (result.ExitStatus != 0)
        {
            throw new RestoreStopped($"{what} ('{item.Volume}'): {FirstLine(result.StdErr)}.");
        }
    }

    private (int ExitStatus, string StdOut, string StdErr) Run(IHostSession client, string command, TimeSpan? timeout = null)
    {
        using var cmd = client.CreateCommand(command);
        cmd.CommandTimeout = timeout ?? TimeSpan.FromSeconds(Math.Max(60, options.Value.SshTimeoutSeconds));
        var stdout = cmd.Execute();
        return (cmd.ExitStatus ?? -1, stdout ?? string.Empty, cmd.Error ?? string.Empty);
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null)
        {
            ex = ex.InnerException;
        }

        return ex;
    }

    private static string FirstLine(string? text)
        => (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()?.TrimEnd('.') ?? "unknown error";
}
