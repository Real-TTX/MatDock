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
    private int _failed;

    private AppPause(BackupJournal journal, IHostSessionFactory hosts, SshConnectionSettings settings, string head)
        => (_journal, _hosts, _settings, _head) = (journal, hosts, settings, head);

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

    /// <summary>Starts everything again that was stopped. Never throws; the names of those that did not start (the recovery keeps trying) come back as a warning.</summary>
    public async Task<string?> StartAsync()
    {
        var left = Enumerable.Reverse(_stopped).ToList();
        _stopped.Clear();
        for (var attempt = 0; left.Count > 0 && attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            }

            try
            {
                // A session of its own: the one of a long backup may be gone by now.
                using var client = _hosts.Create(_settings);
                await client.ConnectAsync(CancellationToken.None);
                foreach (var item in left.ToList())
                {
                    var (started, gone) = ContainerQuiesce.StartOne(client, _head, item.Container.Id);
                    if (started || gone)
                    {
                        left.Remove(item);
                        await _journal.DoneAsync(item.Step);
                    }
                }
            }
            catch (Exception)
            {
                // Tried again, in the end by the recovery.
            }
        }

        if (left.Count == 0)
        {
            return null;
        }

        await _journal.LeaveAsync(left.Select(l => l.Step).ToList());
        return $"Could not be started again yet: {string.Join(", ", left.Select(l => l.Container.Name))}. MatDock keeps trying.";
    }

    /// <summary>Not to be started now (their data is not whole yet): the recovery does it.</summary>
    public async Task LeaveAsync()
    {
        await _journal.LeaveAsync(_stopped.Select(s => s.Step).ToList());
        _stopped.Clear();
    }

    /// <summary>The containers were made again by a deploy (or stay stopped on purpose): nothing is started.</summary>
    public async Task LetGoAsync()
    {
        await _journal.DoneAsync(_stopped.Select(s => s.Step).ToList());
        _stopped.Clear();
    }
}
