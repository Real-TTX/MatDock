using MatDock.Core.Backups;
using MatDock.Core.Entities;
using MatDock.Core.Schedules;
using Xunit;

namespace MatDock.Tests;

/// <summary>Retention of a backup plan: keep last N and the newest per day, ISO week and month (restic's forget), the age limit, failed attempts.</summary>
public class BackupRetentionTests
{
    private static readonly DateTime Now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    /// <summary>One succeeded backup a day at 03:00 UTC for <paramref name="days"/> days back from today (ids 1 = today, 2 = yesterday …).</summary>
    private static List<RetentionItem> Daily(int days)
        => Enumerable.Range(0, days).Select(i => new RetentionItem(i + 1, Now.Date.AddHours(3).AddDays(-i), true)).ToList();

    private static HashSet<long> Kept(IReadOnlyList<RetentionItem> items, RetentionPolicy policy)
    {
        var doomed = BackupRetention.Select(items, policy, Now).ToHashSet();
        return items.Where(i => !doomed.Contains(i.Id)).Select(i => i.Id).ToHashSet();
    }

    [Fact]
    public void Everything_stays_when_every_number_is_zero()
        => Assert.Empty(BackupRetention.Select(Daily(40), new RetentionPolicy(0), Now));

    [Fact]
    public void Keep_last_keeps_the_newest()
        => Assert.Equal([1L, 2L, 3L], Kept(Daily(10), new RetentionPolicy(3)).Order());

    [Fact]
    public void Keep_daily_keeps_the_newest_of_each_day()
    {
        // Two a day: the later one of each day stays.
        var items = Enumerable.Range(0, 5).SelectMany(i => new[]
        {
            new RetentionItem(i * 2 + 1, Now.Date.AddDays(-i).AddHours(20), true),
            new RetentionItem(i * 2 + 2, Now.Date.AddDays(-i).AddHours(8), true),
        }).ToList();

        Assert.Equal([1L, 3L, 5L], Kept(items, new RetentionPolicy(0, KeepDaily: 3)).Order());
    }

    [Fact]
    public void Days_without_a_backup_do_not_count()
    {
        // Backups only every third day: three daily buckets reach back six days.
        var items = Daily(12).Where(i => (i.Id - 1) % 3 == 0).ToList();
        Assert.Equal([1L, 4L, 7L], Kept(items, new RetentionPolicy(0, KeepDaily: 3)).Order());
    }

    [Fact]
    public void Keep_weekly_counts_iso_weeks_from_monday()
    {
        // 2026-11-29 is a Sunday: today and the six days before it are one ISO week (Monday 2026-11-23).
        var kept = Kept(Daily(21), new RetentionPolicy(0, KeepWeekly: 2));
        Assert.Equal([1L, 8L], kept.Order());
    }

    [Fact]
    public void Keep_monthly_keeps_the_newest_of_each_month()
    {
        var kept = Kept(Daily(70), new RetentionPolicy(0, KeepMonthly: 3));
        // Today (29 Nov), 31 Oct (29 days back) and 30 Sep (60 days back).
        Assert.Equal([1L, 30L, 61L], kept.Order());
    }

    [Fact]
    public void The_rules_add_up()
    {
        var kept = Kept(Daily(70), new RetentionPolicy(2, KeepDaily: 4, KeepWeekly: 3, KeepMonthly: 3));
        Assert.Equal([1L, 2L, 3L, 4L, 8L, 15L, 30L, 61L], kept.Order());
    }

    [Fact]
    public void Days_are_counted_in_the_zone_of_the_schedule()
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out _))
        {
            return; // no zone data (Windows with invariant globalization); the Linux run and the image have it
        }

        // 23:30 UTC is already the next day in Berlin (00:30), 22:30 UTC is not (23:30): in UTC one day, in Berlin two.
        var items = new List<RetentionItem>
        {
            new(1, new DateTime(2026, 11, 28, 23, 30, 0, DateTimeKind.Utc), true),
            new(2, new DateTime(2026, 11, 28, 22, 30, 0, DateTimeKind.Utc), true),
        };
        var berlin = BackupRetention.ZoneOf("CRON_TZ=Europe/Berlin 30 0 * * *");
        Assert.NotEqual(TimeZoneInfo.Utc, berlin);

        Assert.Equal([1L], Kept(items, new RetentionPolicy(0, KeepDaily: 2)).Order());
        Assert.Equal([1L, 2L], Kept(items, new RetentionPolicy(0, KeepDaily: 2, Zone: berlin)).Order());
        Assert.Equal(TimeZoneInfo.Utc, BackupRetention.ZoneOf("0 3 * * *"));
        Assert.Equal(TimeZoneInfo.Utc, BackupRetention.ZoneOf(null));
    }

    [Fact]
    public void Failed_attempts_count_for_no_bucket_and_go_once_a_newer_one_succeeded()
    {
        var items = new List<RetentionItem>
        {
            new(1, Now.AddHours(-1), true),
            new(2, Now.AddHours(-2), false),
            new(3, Now.AddDays(-1), false),
            new(4, Now.AddDays(-2), true),
        };

        // The failed attempt of yesterday does not take the daily bucket: the success of two days ago stays.
        Assert.Equal([1L, 4L], Kept(items, new RetentionPolicy(0, KeepDaily: 3)).Order());

        // Failed attempts newer than the last success stay (they say what went wrong).
        var failedLast = new List<RetentionItem> { new(5, Now, false), new(6, Now.AddDays(-1), true) };
        Assert.Empty(BackupRetention.Select(failedLast, new RetentionPolicy(0), Now));
    }

    [Fact]
    public void The_age_limit_works_as_before_also_beside_the_keep_rules()
    {
        Assert.Equal([1L, 2L, 3L], Kept(Daily(10), new RetentionPolicy(0, KeepDays: 3)).Order());
        // keep-daily 7 would keep a week, the age limit cuts it to three days.
        Assert.Equal([1L, 2L, 3L], Kept(Daily(10), new RetentionPolicy(0, KeepDaily: 7, KeepDays: 3)).Order());
    }

    [Fact]
    public void The_bundle_retention_of_before_is_unchanged()
    {
        var bundles = Daily(5).Select(i => new StackBackup { Id = i.Id, CreateDate = i.CreatedUtc, Status = StackBackupStatus.Succeeded }).ToList();
        bundles.Add(new StackBackup { Id = 99, CreateDate = Now.AddDays(-30), Status = StackBackupStatus.Running });
        Assert.Equal([3L, 4L, 5L], BundleBackupService.SelectForRetention(bundles, keepCount: 2, keepDays: 0, Now));
        Assert.Equal([2L, 3L, 4L, 5L], BundleBackupService.SelectForRetention(bundles, new RetentionPolicy(0, KeepWeekly: 1), Now));
    }

    [Fact]
    public void A_schedule_policy_takes_its_numbers_and_the_zone_of_its_cron()
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out _))
        {
            return; // no zone data (Windows with invariant globalization); the Linux run and the image have it
        }

        var task = new ScheduledTask { Cron = "CRON_TZ=Europe/Berlin 0 3 * * *" };
        var policy = BundleBackupAction.PolicyOf(task, new ScheduleOptions { RetentionCount = 2, KeepDaily = 7, KeepWeekly = 4, KeepMonthly = 6, RetentionDays = 0 });
        Assert.Equal((2, 7, 4, 6, 0), (policy.KeepLast, policy.KeepDaily, policy.KeepWeekly, policy.KeepMonthly, policy.KeepDays));
        Assert.NotEqual(TimeZoneInfo.Utc, policy.Zone);
    }
}
