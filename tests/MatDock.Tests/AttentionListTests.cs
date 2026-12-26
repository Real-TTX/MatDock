using MatDock.Core.Containers;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests;

/// <summary>The dashboard's "Needs attention": what counts, in which order, and what does not.</summary>
public class AttentionListTests
{
    private static DockerEnvironment Env(long id = 1, string name = "box", EnvironmentStatus status = EnvironmentStatus.Online)
        => new() { Id = id, Name = name, IsEnabled = true, Status = status, LastCheckMessage = status == EnvironmentStatus.Online ? null : "No route to host" };

    private static DockerContainer Container(string name, string state, string status, string? project = "shop")
        => new() { Id = name, Name = name, State = state, Status = status, Project = project };

    private static AttentionHost Host(params DockerContainer[] containers) => new(Env(), new HostStats(), containers, 90);

    private static IReadOnlyList<AttentionItem> Build(params DockerContainer[] containers) => AttentionList.Build(new AttentionInput([Host(containers)]));

    [Fact]
    public void All_is_well_when_everything_runs_or_did_its_work()
        => Assert.Empty(Build(Container("web", "running", "Up 3 hours (healthy)"), Container("migrate", "exited", "Exited (0) 2 hours ago"),
            Container("tool", "exited", "Exited (0) 2 hours ago", project: null)));

    [Fact]
    public void An_ill_container_leads_to_its_stack()
    {
        var items = Build(Container("web", "running", "Up 3 hours (unhealthy)"), Container("db", "restarting", "Restarting (1) 5 seconds ago"),
            Container("job", "exited", "Exited (1) 2 hours ago"), Container("killed", "exited", "Exited (137) 2 hours ago"),
            Container("lone", "exited", "Exited (2) 2 hours ago", project: null));

        Assert.Equal(["web is unhealthy", "db keeps restarting", "job stopped with exit code 1", "killed stopped with exit code 137", "lone stopped with exit code 2"], items.Select(i => i.Title));
        Assert.All(items, i => Assert.Equal(AttentionLevel.Error, i.Level));
        Assert.Equal("/Containers/Stack?envId=1&project=shop", items[0].Href);
        Assert.Equal("/Containers/ContainerDetail?envId=1&id=lone", items[^1].Href);
    }

    [Fact]
    public void A_stopped_stack_is_a_note_and_the_last_line()
    {
        // 137 is how a container ends that did not stop in time: no failure of a stack that somebody stopped.
        var note = Assert.Single(Build(Container("web", "exited", "Exited (0) 1 hour ago"), Container("db", "exited", "Exited (137) 1 hour ago")));
        Assert.Equal((AttentionLevel.Note, "1 stack is stopped: shop", "/Stacks?Status=stopped"), (note.Level, note.Title, note.Href));

        // One that ended with an error is told as that, once.
        var failed = Assert.Single(Build(Container("web", "exited", "Exited (1) 1 hour ago")));
        Assert.Equal(AttentionLevel.Error, failed.Level);
    }

    [Fact]
    public void A_paused_stack_is_told_apart_from_a_stopped_one()
    {
        DockerContainer[] all = [Container("a", "paused", "Up 1 hour (Paused)", "wiki"), Container("b", "exited", "Exited (0) 1 hour ago", "wiki"),
            Container("c", "paused", "Up 1 hour (Paused)", "blog"), Container("d", "exited", "Exited (0) 1 hour ago")];

        Assert.Equal([("1 stack is stopped: shop", "/Stacks?Status=stopped"), ("2 stacks are paused: blog, wiki", "/Stacks?Status=paused")], Build(all).Select(i => (i.Title, i.Href!)));
        Assert.Equal(["/Containers?Status=stopped", "/Containers"], AttentionList.Build(new AttentionInput([Host(all)]) { SeesStacks = false }).Select(i => i.Href));
    }

    [Fact]
    public void What_makes_a_running_stack_a_partial_one_is_always_said()
    {
        var web = Container("web", "running", "Up 3 hours");
        foreach (var (state, status, title) in new[]
        {
            ("exited", "Exited (143) 2 hours ago", "1 container is stopped: worker"), ("exited", "Exited (130) 2 hours ago", "1 container is stopped: worker"),
            ("paused", "Up 3 hours (Paused)", "1 container is paused: worker"), ("created", "Created", "1 container is not started: worker"),
        })
        {
            var note = Assert.Single(Build(web, Container("worker", state, status)));
            Assert.Equal((AttentionLevel.Note, title, "/Containers/Stack?envId=1&project=shop"), (note.Level, note.Title, note.Href));

            note = Assert.Single(Build(web, Container("worker", state, status, project: null)));
            Assert.Equal((title, "/Containers/ContainerDetail?envId=1&id=worker"), (note.Title, note.Href));
        }

        var items = Build(web, Container("b", "exited", "Exited (143) 1 hour ago"), Container("a", "exited", "Exited (143) 1 hour ago"),
            Container("d", "paused", "Up 3 hours (Paused)"), Container("c", "paused", "Up 3 hours (Paused)"));
        Assert.Equal([("2 containers are stopped: a, b", "/Containers?Status=stopped"), ("2 containers are paused: c, d", "/Containers")], items.Select(i => (i.Title, i.Href!)));
    }

    [Fact]
    public void The_worst_stands_first_and_a_line_names_its_environment_only_among_several()
    {
        var full = new HostStats { DiskUsedBytes = 95, DiskTotalBytes = 100 };
        var input = new AttentionInput(
        [
            new AttentionHost(Env(), full, [Container("web", "running", "Up 1 hour (unhealthy)"), Container("old", "exited", "Exited (0) 1 day ago", "staging")], 90),
            new AttentionHost(Env(2, "nas", EnvironmentStatus.Offline), new HostStats(), [], 90),
            new AttentionHost(Env(3, "quiet"), full, [], null), // its limit is switched off
        ])
        {
            StackUpdates = 2, HostUpdates = 1, NameEnvironments = true,
        };

        var items = AttentionList.Build(input);
        Assert.Equal(["web is unhealthy", "nas does not answer", "The disk of box is 95% full", "Updates for 2 stacks and 1 host", "1 stack is stopped: staging"], items.Select(i => i.Title));
        Assert.Equal("shop on box", items[0].Text);
        Assert.Equal(("No route to host", "/Environments/Detail?id=2"), (items[1].Text, items[1].Href));
    }

    [Fact]
    public void Failed_runs_are_told_once_and_only_while_they_are_the_last()
    {
        var now = DateTime.UtcNow;
        StackBackup Backup(string stack, StackBackupStatus status, int hoursAgo, long? schedule = null)
            => new() { EnvironmentId = 1, StackName = stack, Status = status, CreateDate = now.AddHours(-hoursAgo), ScheduledTaskId = schedule, Message = "Target full" };
        var input = new AttentionInput([Host()])
        {
            Deploys = [(new Stack { Id = 5, Name = "shop" }, new StackDeployment { Id = 9, Ok = false, Summary = "no such image" }), (new Stack { Id = 6, Name = "fine" }, new StackDeployment { Ok = true })],
            Schedules =
            [
                new ScheduledTask { Id = 3, Name = "Nightly", LastRunAt = now, LastRunOk = false, LastStatus = "Error: target full" },
                new ScheduledTask { Id = 4, Name = "Cut short", LastRunAt = now, LastRunOk = false, LastStatus = "Cancelled by admin" },
                new ScheduledTask { Id = 5, Name = "New" },
            ],
            Backups = [Backup("shop", StackBackupStatus.Failed, 1, schedule: 3), Backup("wiki", StackBackupStatus.Failed, 2), Backup("git", StackBackupStatus.Failed, 9), Backup("git", StackBackupStatus.Succeeded, 1)],
            OpenRestores = [(1, "shop_db")],
        };

        var items = AttentionList.Build(input);
        Assert.Equal(["The last deploy of shop failed", "The restore of volume shop_db was interrupted", "The last run of Nightly failed", "The last backup of wiki failed"], items.Select(i => i.Title));
        Assert.Equal("/Stacks/Deploys?id=5&show=9#log", items[0].Href);
    }
}
