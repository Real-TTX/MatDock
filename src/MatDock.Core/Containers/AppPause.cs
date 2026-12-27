using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Execution;
using MatDock.Core.Ssh;

namespace MatDock.Core.Containers;

/// <summary>
/// An app held still as a whole for a backup or a restore: every running container of its stack, and any other that uses its volumes, is stopped once and
/// started again at the end. Each is in the <see cref="BackupJournal"/> before it is stopped, so a MatDock that ends in between starts them later.
/// </summary>
public sealed class AppPause
{
    private readonly BackupJournal _journal;
    private readonly IHostSessionFactory _hosts;
    private readonly SshConnectionSettings _settings;
    private readonly string _head;
    private readonly List<(DockerContainer Container, BackupStep Step)> _stopped = [];
    private readonly HashSet<string> _early = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _over = new();
    private readonly SemaphoreSlim _starting = new(1, 1);
    private int _failed;

    private AppPause(BackupJournal journal, IHostSessionFactory hosts, SshConnectionSettings settings, string head)
        => (_journal, _hosts, _settings, _head) = (journal, hosts, settings, head);

    /// <summary>The containers that were stopped.</summary>
    public IReadOnlyList<string> Names { get; private set; } = [];

    /// <summary>MatDock itself is one of them; it keeps running.</summary>
    public bool SelfKept { get; private set; }

    /// <summary>Docker did not say which containers run.</summary>
    public bool Unknown { get; private set; }

    /// <summary>Nothing of the app ran any more.</summary>
    public bool Complete => !Unknown && !SelfKept && _failed == 0;

    /// <summary>Why the app was not completely still, or null.</summary>
    public string? Problem => Complete ? null
        : Unknown ? "The containers could not be determined"
        : SelfKept ? "MatDock itself is part of it and keeps running"
        : $"{_failed} container(s) could not be stopped";

    /// <summary>Stops the app. Whatever happens in here, the result can be started again.</summary>
    public static async Task<AppPause> StopAsync(BackupJournal journal, IHostSessionFactory hosts, SshConnectionSettings settings, string head, long environmentId,
        string? project, IReadOnlyList<string> volumes, SelfTarget? self, int timeoutSeconds, CancellationToken ct)
    {
        var pause = new AppPause(journal, hosts, settings, head);
        using var client = hosts.Create(settings);
        await client.ConnectAsync(ct);
        var running = ContainerQuiesce.FindRunning(client, head, project, volumes, timeoutSeconds);
        if (running is null)
        {
            pause.Unknown = true;
            return pause;
        }

        pause.SelfKept = self is not null && running.Any(c => self.Is(c.Id));
        var others = running.Where(c => self is null || !self.Is(c.Id)).ToList();
        var steps = await journal.OpenAsync(environmentId, BackupStepKind.StartContainer, others.Select(c => c.Id));
        pause._stopped.AddRange(others.Zip(steps));
        pause.Names = others.Select(c => c.Name).ToList();
        foreach (var container in others)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            // One that did not answer in time may still stop a moment later: it is started again like the others.
            if (!ContainerQuiesce.Stop(client, head, container.Id))
            {
                pause._failed++;
            }
        }

        if (ct.IsCancellationRequested)
        {
            await pause.StartAsync();
            ct.ThrowIfCancellationRequested();
        }

        return pause;
    }

    /// <summary>
    /// The app is down for this long at most: after that it starts again, whatever the backup still does. Counted from the first stop; zero = no limit.
    /// Not for a restore, whose data must not be used half.
    /// </summary>
    public void LimitTo(TimeSpan limit)
    {
        if (limit > TimeSpan.Zero && _stopped.Count > 0)
        {
            _ = StartEarlyAsync(limit - (DateTime.UtcNow - StoppedUtc));
        }
    }

    /// <summary>When the limit started the app while the backup still ran; from then on its data may have changed.</summary>
    public DateTime? EndedEarlyUtc { get; private set; }

    public DateTime StoppedUtc { get; } = DateTime.UtcNow;

    /// <summary>
    /// From here on the containers belong to their user again: a MatDock that ends before the backup does must not start one that was stopped on purpose since.
    /// One that does not start is tried on by the recovery, not only at the end of the backup.
    /// </summary>
    private async Task StartEarlyAsync(TimeSpan wait)
    {
        try
        {
            await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, _over.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        await _starting.WaitAsync();
        try
        {
            if (!_over.IsCancellationRequested)
            {
                EndedEarlyUtc = DateTime.UtcNow;
                var ids = Enumerable.Reverse(_stopped).Select(s => s.Container.Id).ToList();
                var failed = await ContainerQuiesce.StartAllAsync(_hosts, _settings, _head, ids);
                _early.UnionWith(ids.Where(id => !failed.ContainsKey(id)));
                await _journal.SettleAsideAsync([.. _stopped.Where(s => _early.Contains(s.Container.Id)).Select(s => s.Step)],
                    [.. _stopped.Where(s => !_early.Contains(s.Container.Id)).Select(s => s.Step)]);
            }
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>
    /// Starts everything again that was stopped and looks whether it stays up. Never throws; the names of those that do not run (the recovery keeps trying)
    /// come back as a warning.
    /// </summary>
    public async Task<string?> StartAsync()
    {
        _over.Cancel();
        await _starting.WaitAsync();
        try
        {
            var all = Enumerable.Reverse(_stopped).ToList();
            _stopped.Clear();
            var due = all.Where(s => !_early.Contains(s.Container.Id)).ToList();
            var givenUp = new List<string>();
            if (EndedEarlyUtc is not null && due.Count > 0)
            {
                // The recovery had these since the limit: what it settled is not started once more, somebody may have stopped it on purpose since.
                var open = await _journal.StillOpenAsync(due.Select(s => s.Step).ToList());
                foreach (var (container, step) in due.Where(s => !open.Contains(s.Step.Id)))
                {
                    if (BackupJournal.GivenUp.TryRemove(step.Id, out var why))
                    {
                        givenUp.Add(ContainerQuiesce.Named(container.Name, why));
                    }
                }

                due.RemoveAll(s => !open.Contains(s.Step.Id));
            }

            var failed = await ContainerQuiesce.StartAllAsync(_hosts, _settings, _head, due.Select(s => s.Container.Id).ToList());
            await _journal.DoneAsync(all.Where(s => !failed.ContainsKey(s.Container.Id)).Select(s => s.Step).ToList());
            var left = all.Where(s => failed.ContainsKey(s.Container.Id)).ToList();
            await _journal.LeaveAsync(left.Select(l => l.Step).ToList());
            string?[] problems =
            [
                left.Count == 0 ? null
                    : $"Could not be started again yet: {string.Join(", ", left.Select(l => ContainerQuiesce.Named(l.Container.Name, failed[l.Container.Id])))}. MatDock keeps trying.",
                givenUp.Count == 0 ? null : $"Could not be started again: {string.Join(", ", givenUp)}. Start them by hand.",
            ];
            return problems.All(p => p is null) ? null : string.Join(" ", problems.Where(p => p is not null));
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>Not to be started now (their data is not whole yet): the recovery does it.</summary>
    public async Task LeaveAsync()
    {
        _over.Cancel();
        await _journal.LeaveAsync(_stopped.Select(s => s.Step).ToList());
        _stopped.Clear();
    }

    /// <summary>The containers were made again by a deploy (or stay stopped on purpose): nothing is started.</summary>
    public async Task LetGoAsync()
    {
        _over.Cancel();
        await _journal.DoneAsync(_stopped.Select(s => s.Step).ToList());
        _stopped.Clear();
    }
}
