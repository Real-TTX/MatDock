using MatDock.Core.Entities;
using MatDock.Core.Updates;
using MatDock.Web.Support;
using Xunit;

namespace MatDock.Tests;

/// <summary>The words every page shares: sizes, spans, times and states (<see cref="Ui"/>, <see cref="UserClock"/>, <see cref="StatusView"/>).</summary>
public sealed class UiWordsTests
{
    [Theory]
    [InlineData(null, "–")]
    [InlineData(0L, "0 B")]
    [InlineData(812L, "812 B")]
    [InlineData(1024L, "1 KiB")]
    [InlineData(1500000L, "1.4 MiB")]
    [InlineData(24117248L, "23 MiB")]
    [InlineData(1048575L, "1 MiB")] // not "1024 KiB"
    [InlineData(1503238553L, "1.4 GiB")]
    public void A_size_has_one_spelling(long? bytes, string text) => Assert.Equal(text, Ui.Size(bytes));

    [Theory]
    [InlineData(null, "–")]
    [InlineData("187MB", "178 MiB")]
    [InlineData("23.4MiB / 7.6GiB", "23 MiB / 7.6 GiB")]
    [InlineData("2.1GB (40%)", "2 GiB (40%)")]
    [InlineData("0B", "0 B")]
    [InlineData("N/A", "N/A")]
    public void The_sizes_of_docker_are_written_like_ours(string? docker, string text) => Assert.Equal(text, Ui.DockerSize(docker));

    [Theory]
    [InlineData("About an hour ago", "1 h ago")]
    [InlineData("3 days ago", "3 d ago")]
    [InlineData("Less than a second", "1 s")]
    [InlineData("2 weeks", "2 weeks")]
    [InlineData("", "–")]
    public void The_spans_of_docker_are_written_like_ours(string docker, string text) => Assert.Equal(text, Ui.DockerAge(docker));

    [Theory]
    [InlineData(20, "just now")]
    [InlineData(4 * 60, "4 min ago")]
    [InlineData(3 * 3600 + 59, "3 h ago")]
    [InlineData(2 * 86400, "2 d ago")]
    [InlineData(-90, "in 1 min")]
    [InlineData(-5 * 3600, "in 5 h")]
    public void A_time_near_now_is_a_span(int secondsAgo, string text)
    {
        var now = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(text, Ui.AgoText(now.AddSeconds(-secondsAgo), now));
    }

    [Fact]
    public void A_time_after_a_week_is_the_date_and_its_tooltip_the_full_time()
    {
        var then = new DateTime(2026, 1, 5, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal("2026-01-05", Ui.AgoText(then, then.AddDays(7)));

        UserClock.Use("Europe/Berlin");
        try
        {
            Assert.Contains("title=\"2026-01-05 13:00\"", Ui.Ago(then).ToString());
            Assert.Equal("2026-01-05 13:00:00", UserClock.DockerStamp("2026-01-05T12:00:00.123456789Z", seconds: true));
            Assert.Equal("–", UserClock.DockerStamp("0001-01-01T00:00:00Z"));
        }
        finally
        {
            UserClock.Use(null);
        }
    }

    [Fact]
    public void A_count_and_a_name_read_as_words()
    {
        Assert.Equal("1 backup", Ui.Count(1, "backup"));
        Assert.Equal("0 backups", Ui.Count(0, "backup"));
        Assert.Equal("2 repositories", Ui.Count(2, "repository", "repositories"));
        Assert.Equal("web", Ui.NameOr("web", "Stack"));
        Assert.Equal("Stack", Ui.NameOr(" ", "Stack"));
    }

    [Theory]
    [InlineData("running", "Up 3 hours (healthy)", "Running", "3 h", StatusView.Ok)]
    [InlineData("running", "Up 3 hours (unhealthy)", "Unhealthy", "3 h", StatusView.Bad)]
    [InlineData("exited", "Exited (0) 2 days ago", "Stopped", null, StatusView.Plain)]
    [InlineData("exited", "Exited (143) 2 days ago", "Stopped", null, StatusView.Plain)] // stopped by a signal, not failed
    [InlineData("exited", "Exited (1) 2 days ago", "Error", "exit code 1", StatusView.Bad)]
    [InlineData("paused", "Up 3 hours (Paused)", "Paused", null, StatusView.Warn)]
    public void A_container_has_one_word_and_one_colour(string state, string status, string word, string? detail, string tone)
    {
        var view = StatusView.Container(state, status);
        Assert.Equal((word, detail, tone, status), (view.Word, view.Detail, view.Tone, view.Title));
    }

    [Theory]
    [InlineData(2, 2, true, "Running", StatusView.Ok)]
    [InlineData(1, 2, true, "Partial 1/2", StatusView.Warn)]
    [InlineData(0, 2, true, "Stopped", StatusView.Plain)]
    [InlineData(0, 0, true, "Not deployed", StatusView.Plain)]
    [InlineData(0, 0, false, "Unknown", StatusView.Plain)] // its environment did not answer: nobody knows
    public void A_stack_is_as_whole_as_its_containers(int running, int total, bool known, string word, string tone)
    {
        var view = StatusView.Stack(running, total, known);
        Assert.Equal((word, tone), (view.Word, view.Tone));
    }

    [Fact]
    public void A_paused_stack_is_not_called_stopped()
        => Assert.Equal(("Paused", StatusView.Warn), (StatusView.Stack(0, 2, paused: true).Word, StatusView.Stack(0, 2, paused: true).Tone));

    [Fact]
    public void A_disabled_environment_says_so_whatever_its_last_check_said()
    {
        Assert.Equal("Disabled", StatusView.Environment(new DockerEnvironment { Name = "a", IsEnabled = false, Status = EnvironmentStatus.Offline }).Word);
        Assert.Equal("Not checked yet", StatusView.Environment(new DockerEnvironment { Name = "a", IsEnabled = true }).Word);
    }

    [Fact]
    public void The_number_in_the_menu_counts_the_stacks_of_the_environments_the_user_sees()
    {
        var cache = new UpdateCheckCache();
        var update = new StackUpdatePlan([new PlannedUpdate("web", "app:1", "app:2", PlannedKind.Version)], null);
        cache.SetPlan(1, "shop", update);
        cache.SetPlan(1, "blog", new StackUpdatePlan([], null)); // up to date
        cache.SetPlan(2, "wiki", update);

        Assert.Equal(1, cache.PendingStacks(new HashSet<long> { 1 }));
        Assert.Equal(2, cache.PendingStacks(new HashSet<long> { 1, 2 }));
        Assert.Equal(0, cache.PendingStacks(new HashSet<long>()));
    }
}
