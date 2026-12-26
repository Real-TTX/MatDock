using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Notifications;
using MatDock.Core.Schedules;
using MatDock.Web.Api;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MatDock.Tests;

public class BundleScheduleTests
{
    // ---- frequency/time/weekday <-> cron ------------------------------------------------------

    [Theory]
    [InlineData("daily", "03:00", null, "0 3 * * *")]
    [InlineData("Daily", "23:59", "Monday", "59 23 * * *")]
    [InlineData("weekly", "03:30", "Sunday", "30 3 * * 0")]
    [InlineData("weekly", "4:05", "saturday", "5 4 * * 6")]
    [InlineData("weekly", "00:00", "wed", "0 0 * * 3")]
    [InlineData("weekly", "12:00", "7", "0 12 * * 0")]
    public void Builds_the_cron(string frequency, string time, string? weekday, string expected)
    {
        Assert.True(ScheduleTimes.TryBuildCron(frequency, time, weekday, out var cron, out var error), error);
        Assert.Equal(expected, cron);
        Assert.True(CronSchedule.IsValid(cron));
    }

    [Theory]
    [InlineData("hourly", "03:00", null, "frequency")]
    [InlineData("daily", "24:00", null, "time")]
    [InlineData("daily", "3", null, "time")]
    [InlineData("daily", "03:7", null, "time")]
    [InlineData("weekly", "03:00", "Funday", "weekday")]
    [InlineData("weekly", "03:00", null, "weekday")]
    public void Rejects_invalid_schedules(string frequency, string time, string? weekday, string field)
    {
        Assert.False(ScheduleTimes.TryBuildCron(frequency, time, weekday, out _, out var error));
        Assert.Contains(field, error);
    }

    [Theory]
    [InlineData("0 3 * * *", "daily", "03:00", null)]
    [InlineData("30 3 * * 0", "weekly", "03:30", "Sunday")]
    [InlineData("5 22 * * 5", "weekly", "22:05", "Friday")]
    [InlineData("0 */6 * * *", "custom", null, null)]
    [InlineData("0 3 1 * *", "custom", null, null)]
    [InlineData(null, "custom", null, null)]
    public void Describes_a_cron(string? cron, string frequency, string? time, string? weekday)
        => Assert.Equal((frequency, time, weekday), ScheduleTimes.Describe(cron));

    // ---- API body -> ScheduleInput ------------------------------------------------------------

    [Fact]
    public void Empty_body_takes_the_contract_defaults()
    {
        var (input, error) = BackupsApi.BuildScheduleInput("mattiverse-nightly", null);

        Assert.Null(error);
        Assert.Equal(ScheduleAction.BundleBackup, input!.Action);
        Assert.Equal("0 3 * * *", input.Cron);
        Assert.Equal(7, input.RetentionCount);
        Assert.True(input.StopContainers);
        Assert.True(input.Enabled);
        Assert.Null(input.BundleStack);
    }

    [Fact]
    public void Body_maps_to_the_schedule()
    {
        var (input, error) = BackupsApi.BuildScheduleInput(" weekly-app ", new BackupScheduleBody
        {
            Stack = "mattiverse-app",
            ManagedBy = "mattiverse",
            Frequency = "weekly",
            Time = "02:15",
            Weekday = "Tuesday",
            Retention = 3,
            StopContainers = false,
            Enabled = false,
            TargetId = 4,
        });

        Assert.Null(error);
        Assert.Equal("weekly-app", input!.Name);
        Assert.Equal("15 2 * * 2", input.Cron);
        Assert.Equal("mattiverse-app", input.BundleStack);
        Assert.Equal("mattiverse", input.ManagedBy);
        Assert.Equal(3, input.RetentionCount);
        Assert.False(input.StopContainers);
        Assert.False(input.Enabled);
        Assert.Equal(4, input.BackupTargetId);
    }

    [Theory]
    [InlineData("", null, null)]
    [InlineData("ok", "Bad Stack", null)]
    [InlineData("ok", null, -1)]
    [InlineData("ok", null, 1001)]
    public void Invalid_bodies_are_rejected(string name, string? stack, int? retention)
    {
        var (input, error) = BackupsApi.BuildScheduleInput(name, new BackupScheduleBody { Stack = stack, Retention = retention });
        Assert.Null(input);
        Assert.NotNull(error);
    }

    // ---- stored as a ScheduledTask ------------------------------------------------------------

    private static ScheduleService Schedules(TestDatabase db)
        => new(db.Context, Array.Empty<IScheduleAction>(), new SilentNotifier(), NullLogger<ScheduleService>.Instance);

    [Fact]
    public async Task Bundle_schedule_round_trips_and_ui_saves_keep_the_owner()
    {
        using var db = new TestDatabase();
        var schedules = Schedules(db);
        var (input, _) = BackupsApi.BuildScheduleInput("mattiverse-nightly", new BackupScheduleBody { ManagedBy = "mattiverse", Retention = 5 });
        input!.EnvironmentId = 1;

        var (ok, message, id) = await schedules.CreateAsync(input);
        Assert.True(ok, message);

        var found = await schedules.FindBundleScheduleAsync("mattiverse-nightly");
        Assert.Equal(id, found!.Id);
        Assert.Equal("mattiverse", found.ManagedBy);
        Assert.NotNull(found.NextRunAt);
        var options = ScheduleOptions.Parse(found.OptionsJson);
        Assert.Equal(5, options.RetentionCount);
        Assert.True(options.StopContainers);

        // The Schedules page saves without ManagedBy: the owner stays.
        await schedules.UpdateAsync(id, new ScheduleInput
        {
            Name = "mattiverse-nightly", Trigger = ScheduleTrigger.Cron, Cron = "0 5 * * *", Action = ScheduleAction.BundleBackup,
            EnvironmentId = 1, RetentionCount = 2, BundleStack = "app",
        });
        var updated = await schedules.GetAsync(id);
        Assert.Equal("mattiverse", updated!.ManagedBy);
        Assert.Equal("app", ScheduleOptions.Parse(updated.OptionsJson).BundleStack);

        var dto = System.Text.Json.JsonSerializer.Serialize(BackupsApi.ToScheduleDto(updated), ApiResults.Json);
        Assert.Contains("\"frequency\":\"daily\"", dto);
        Assert.Contains("\"time\":\"05:00\"", dto);
        Assert.Contains("\"retention\":2", dto);
        Assert.Contains("\"stack\":\"app\"", dto);
        Assert.Contains("\"managedBy\":\"mattiverse\"", dto);
    }

    [Fact]
    public async Task Only_bundle_schedules_are_found_by_name()
    {
        using var db = new TestDatabase();
        var schedules = Schedules(db);
        await schedules.CreateAsync(new ScheduleInput { Name = "nightly", Cron = "0 4 * * *", Action = ScheduleAction.PruneImages });

        Assert.Null(await schedules.FindBundleScheduleAsync("nightly"));
        Assert.Empty(await schedules.GetBundleSchedulesAsync());
    }

    [Fact]
    public async Task Bundle_schedule_rejects_an_invalid_stack()
    {
        using var db = new TestDatabase();
        var (ok, _, _) = await Schedules(db).CreateAsync(new ScheduleInput
        {
            Name = "x", Cron = "0 4 * * *", Action = ScheduleAction.BundleBackup, BundleStack = "Not valid",
        });
        Assert.False(ok);
    }

    // ---- which stacks, which bundles to keep -------------------------------------------------

    [Fact]
    public void Schedule_without_stack_covers_the_stacks_of_its_owner()
    {
        var stacks = new[]
        {
            new Stack { Name = "mattiverse-b", EnvironmentId = 1, ManagedBy = "mattiverse" },
            new Stack { Name = "mattiverse-a", EnvironmentId = 1, ManagedBy = "Mattiverse" },
            new Stack { Name = "own", EnvironmentId = 1 },
            new Stack { Name = "mattiverse-c", EnvironmentId = 2, ManagedBy = "mattiverse" },
        };

        Assert.Equal(["mattiverse-a", "mattiverse-b"], BundleBackupAction.SelectStacks(stacks, 1, "mattiverse"));
        Assert.Equal(["mattiverse-a", "mattiverse-b", "own"], BundleBackupAction.SelectStacks(stacks, 1, null));
    }

    private static StackBackup B(long id, int hoursAgo, StackBackupStatus status = StackBackupStatus.Succeeded)
        => new() { Id = id, CreateDate = Now.AddHours(-hoursAgo), Status = status, Kind = StackBackupKind.Scheduled };

    private static readonly DateTime Now = new(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Retention_keeps_the_newest_successful_bundles()
    {
        var bundles = new[] { B(1, 72), B(2, 48), B(3, 24), B(4, 1) };
        Assert.Equal([2, 1], BundleBackupService.SelectForRetention(bundles, keepCount: 2, keepDays: 0, Now));
        Assert.Empty(BundleBackupService.SelectForRetention(bundles, keepCount: 0, keepDays: 0, Now));
    }

    [Fact]
    public void Retention_drops_superseded_failures_and_old_bundles()
    {
        var bundles = new[] { B(1, 30), B(2, 20, StackBackupStatus.Failed), B(3, 10), B(4, 2, StackBackupStatus.Failed) };

        // The failure after the newest success (4) stays visible; the older one (2) is superseded.
        Assert.Equal([2], BundleBackupService.SelectForRetention(bundles, keepCount: 5, keepDays: 0, Now));
        // Older than one day: 1 goes as well.
        Assert.Equal([2, 1], BundleBackupService.SelectForRetention(bundles, keepCount: 5, keepDays: 1, Now));
    }

    // ---- backup plans (apiVersion 10) ---------------------------------------------------------

    [Fact]
    public void An_old_body_sets_no_list_no_volumes_and_no_keep_rules()
    {
        var (input, error) = BackupsApi.BuildScheduleInput("old", new BackupScheduleBody { Stack = "app", Frequency = "weekly", Time = "02:00", Weekday = "Monday" });

        Assert.Null(error);
        Assert.Equal(ScheduleTrigger.Cron, input!.Trigger);
        Assert.Equal("0 2 * * 1", input.Cron);
        Assert.Equal("app", input.BundleStack);
        Assert.Null(input.BundleStacks);
        Assert.Empty(input.BundleVolumes!);
        Assert.Equal((0, 0, 0), (input.KeepDaily, input.KeepWeekly, input.KeepMonthly));
    }

    [Fact]
    public void A_cron_with_a_zone_wins_over_the_frequency()
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out _))
        {
            return; // no zone data (Windows with invariant globalization); the Linux run and the image have it
        }

        var (input, error) = BackupsApi.BuildScheduleInput("plan", new BackupScheduleBody
        {
            Cron = "CRON_TZ=Europe/Berlin  30 2 * * 1-5 ", Frequency = "weekly", Time = "nonsense",
        });

        Assert.Null(error);
        Assert.Equal("CRON_TZ=Europe/Berlin 30 2 * * 1-5", input!.Cron);
        Assert.Equal(ScheduleTrigger.Cron, input.Trigger);
    }

    [Theory]
    [InlineData("61 3 * * *")]
    [InlineData("0 3 * *")]
    [InlineData("CRON_TZ=Mars/Olympus 0 3 * * *")]
    public void An_invalid_cron_is_refused(string cron)
    {
        var (input, error) = BackupsApi.BuildScheduleInput("plan", new BackupScheduleBody { Cron = cron });
        Assert.Null(input);
        Assert.Contains("cron", error);
    }

    [Fact]
    public void A_manual_plan_has_no_cron()
    {
        var (input, error) = BackupsApi.BuildScheduleInput("by-hand", new BackupScheduleBody { Manual = true, Cron = "0 3 * * *" });

        Assert.Null(error);
        Assert.Equal(ScheduleTrigger.Manual, input!.Trigger);
        Assert.Null(input.Cron);
    }

    [Fact]
    public void A_list_of_stacks_wins_over_the_stack_and_volumes_are_taken()
    {
        var (input, error) = BackupsApi.BuildScheduleInput("plan", new BackupScheduleBody
        {
            Stack = "ignored", Stacks = ["matos-a", "matos-b", "matos-a"], Volumes = ["media", " shared "], KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 12,
        });

        Assert.Null(error);
        Assert.Null(input!.BundleStack);
        Assert.Equal(["matos-a", "matos-b"], input.BundleStacks!);
        Assert.Equal(["media", "shared"], input.BundleVolumes!);
        Assert.Equal((7, 4, 12), (input.KeepDaily, input.KeepWeekly, input.KeepMonthly));
        Assert.True(input.SetsPlan);
    }

    [Theory]
    [InlineData("Bad Stack", null, null)]
    [InlineData(null, "bad volume!", null)]
    [InlineData(null, null, -1)]
    [InlineData(null, null, 1001)]
    public void Invalid_plan_fields_are_refused(string? stack, string? volume, int? keepDaily)
    {
        var (input, error) = BackupsApi.BuildScheduleInput("plan", new BackupScheduleBody
        {
            Stacks = stack is null ? null : [stack], Volumes = volume is null ? null : [volume], KeepDaily = keepDaily,
        });
        Assert.Null(input);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task A_plan_round_trips_and_a_save_on_the_page_keeps_its_fields()
    {
        // Europe/Berlin where the zone data is there (Linux, the image); a zone Windows with invariant globalization knows otherwise.
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out _) ? "Europe/Berlin" : "UTC";
        using var db = new TestDatabase();
        var schedules = Schedules(db);
        var (input, _) = BackupsApi.BuildScheduleInput("matos-plan", new BackupScheduleBody
        {
            ManagedBy = "matos", Cron = $"CRON_TZ={zone} 0 3 * * *", Stacks = [], Volumes = ["media"], KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 6, Retention = 2,
        });
        input!.EnvironmentId = 1;
        var (ok, message, id) = await schedules.CreateAsync(input);
        Assert.True(ok, message);

        var stored = ScheduleOptions.Parse((await schedules.GetAsync(id))!.OptionsJson);
        Assert.NotNull(stored.BundleStacks);
        Assert.Empty(stored.BundleStacks);
        Assert.Equal(["media"], stored.BundleVolumes!);
        Assert.Equal((7, 4, 6), (stored.KeepDaily, stored.KeepWeekly, stored.KeepMonthly));

        // The Schedules page knows nothing of the plan fields: a save there keeps them.
        await schedules.UpdateAsync(id, new ScheduleInput
        {
            Name = "matos-plan", Trigger = ScheduleTrigger.Cron, Cron = $"CRON_TZ={zone} 0 4 * * *", Action = ScheduleAction.BundleBackup,
            EnvironmentId = 1, RetentionCount = 3, BundleStack = "typed-on-the-page",
        });
        var task = await schedules.GetAsync(id);
        var kept = ScheduleOptions.Parse(task!.OptionsJson);
        Assert.Empty(kept.BundleStacks!);
        Assert.Null(kept.BundleStack); // the list wins
        Assert.Equal(["media"], kept.BundleVolumes!);
        Assert.Equal((3, 7, 4, 6), (kept.RetentionCount, kept.KeepDaily, kept.KeepWeekly, kept.KeepMonthly));

        task.LastRunOk = true;
        task.LastRunBytes = 1234;
        var json = System.Text.Json.JsonSerializer.Serialize(BackupsApi.ToScheduleDto(task, running: true), ApiResults.Json);
        Assert.Contains("\"stacks\":[]", json);
        Assert.Contains("\"volumes\":[\"media\"]", json);
        Assert.Contains($"\"timeZone\":\"{zone}\"", json);
        Assert.Contains("\"frequency\":\"daily\"", json);
        Assert.Contains("\"time\":\"04:00\"", json);
        Assert.Contains("\"keepDaily\":7", json);
        Assert.Contains("\"keepWeekly\":4", json);
        Assert.Contains("\"keepMonthly\":6", json);
        Assert.Contains("\"manual\":false", json);
        Assert.Contains("\"lastRunOk\":true", json);
        Assert.Contains("\"lastRunBytes\":1234", json);
        Assert.Contains("\"running\":true", json);
        Assert.DoesNotContain("\"nextRunAt\":null", json);

        // Another action drops the plan fields.
        await schedules.UpdateAsync(id, new ScheduleInput { Name = "matos-plan", Cron = "0 4 * * *", Action = ScheduleAction.PruneImages });
        var other = ScheduleOptions.Parse((await schedules.GetAsync(id))!.OptionsJson);
        Assert.Null(other.BundleStacks);
        Assert.Null(other.BundleVolumes);
        Assert.Equal(0, other.KeepDaily);
    }

    [Fact]
    public async Task A_manual_plan_never_runs_on_its_own_and_has_no_next_run()
    {
        using var db = new TestDatabase();
        var schedules = Schedules(db);
        var (input, _) = BackupsApi.BuildScheduleInput("by-hand", new BackupScheduleBody { Manual = true, Stacks = [] });
        input!.EnvironmentId = 1;
        var (ok, message, id) = await schedules.CreateAsync(input);
        Assert.True(ok, message);

        var task = await schedules.GetAsync(id);
        Assert.Equal(ScheduleTrigger.Manual, task!.Trigger);
        Assert.Null(task.Cron);
        Assert.Null(task.NextRunAt);
        Assert.Equal(0, await schedules.RunDueAsync());

        var json = System.Text.Json.JsonSerializer.Serialize(BackupsApi.ToScheduleDto(task), ApiResults.Json);
        Assert.Contains("\"manual\":true", json);
        Assert.Contains("\"nextRunAt\":null", json);
        Assert.Contains("\"timeZone\":\"UTC\"", json);
        Assert.Contains("\"running\":false", json);
    }

    [Fact]
    public void A_paused_schedule_shows_no_next_run()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(BackupsApi.ToScheduleDto(new ScheduledTask
        {
            Name = "paused", Action = ScheduleAction.BundleBackup, Trigger = ScheduleTrigger.Cron, Cron = "0 3 * * *", Enabled = false,
            NextRunAt = DateTime.UtcNow.AddHours(3),
        }), ApiResults.Json);
        Assert.Contains("\"nextRunAt\":null", json);
        Assert.Contains("\"stacks\":null", json);
        Assert.Contains("\"volumes\":[]", json);
        Assert.Contains("\"lastRunBytes\":null", json);
    }

    [Fact]
    public void The_schedule_list_says_what_a_plan_backs_up()
    {
        Assert.Equal("All stacks", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions()));
        Assert.Equal("Stack app", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions { BundleStack = "app" }));
        Assert.Equal("Stacks a, b", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions { BundleStack = "x", BundleStacks = ["a", "b"] }));
        Assert.Equal("Volume media", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions { BundleStacks = [], BundleVolumes = ["media"] }));
        Assert.Equal("Stack a + volumes m, n", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions { BundleStacks = ["a"], BundleVolumes = ["m", "n"] }));
        Assert.Equal("Nothing", MatDock.Web.Support.ScheduleView.BundleWhat(new ScheduleOptions { BundleStacks = [] }));
    }

    private sealed class SilentNotifier : INotificationService
    {
        public Task NotifyBackupResultAsync(string title, string summary, bool success, CancellationToken ct = default) => Task.CompletedTask;
        public Task<(bool Ok, string Message)> SendTestAsync(NotificationTarget target, CancellationToken ct = default) => Task.FromResult((true, "ok"));

        public Task<bool> ReachesAnyoneAsync(CancellationToken ct = default) => Task.FromResult(true);
        public Task<(bool Ok, string Message)> NotifyAsync(string subject, string body, CancellationToken ct = default) => Task.FromResult((true, "ok"));
    }
}
