using System.Globalization;

namespace MatDock.Core.Backups;

/// <summary>
/// How many backups a schedule keeps (per stack, and per volume, of its own backups). Every number 0 = off; all of them 0 = keep everything.
/// <see cref="KeepLast"/>, <see cref="KeepDaily"/>, <see cref="KeepWeekly"/> and <see cref="KeepMonthly"/> are restic's <c>forget --keep-*</c>:
/// a backup stays when one of them keeps it. <see cref="KeepDays"/> (the Schedules page's "older than N days") removes what is older on its own.
/// Days, weeks and months are counted in <see cref="Zone"/> (the schedule's <c>CRON_TZ</c>, else UTC).
/// </summary>
public sealed record RetentionPolicy(int KeepLast, int KeepDaily = 0, int KeepWeekly = 0, int KeepMonthly = 0, int KeepDays = 0, TimeZoneInfo? Zone = null)
{
    /// <summary>Whether one of the keep-* rules is on (then a succeeded backup none of them keeps goes).</summary>
    public bool HasKeepRules => KeepLast > 0 || KeepDaily > 0 || KeepWeekly > 0 || KeepMonthly > 0;
}

/// <summary>One backup as retention sees it.</summary>
public sealed record RetentionItem(long Id, DateTime CreatedUtc, bool Succeeded);

/// <summary>The pure rule of retention, for bundles and volume archives alike.</summary>
public static class BackupRetention
{
    /// <summary>
    /// The ids that go, newest first: the succeeded backups no keep-* rule keeps (when one is on); everything older than <see cref="RetentionPolicy.KeepDays"/>
    /// days; and failed attempts that a newer succeeded backup replaced. Only succeeded backups fill the buckets of the day, week and month: of each of
    /// the <c>KeepDaily</c> most recent days that have one, its newest stays (the same per ISO week, Monday first, and per month).
    /// </summary>
    public static IReadOnlyList<long> Select(IEnumerable<RetentionItem> items, RetentionPolicy policy, DateTime nowUtc)
    {
        var ordered = items.OrderByDescending(b => b.CreatedUtc).ThenByDescending(b => b.Id).ToList();
        var succeeded = ordered.Where(b => b.Succeeded).ToList();
        var doomed = new HashSet<long>();

        if (policy.HasKeepRules)
        {
            var zone = policy.Zone ?? TimeZoneInfo.Utc;
            var keep = new HashSet<long>();
            foreach (var b in succeeded.Take(Math.Max(0, policy.KeepLast)))
            {
                keep.Add(b.Id);
            }

            KeepNewestPerBucket(succeeded, policy.KeepDaily, b => Local(b, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), keep);
            KeepNewestPerBucket(succeeded, policy.KeepWeekly, b =>
            {
                var day = Local(b, zone);
                return $"{ISOWeek.GetYear(day)}-W{ISOWeek.GetWeekOfYear(day):00}";
            }, keep);
            KeepNewestPerBucket(succeeded, policy.KeepMonthly, b => Local(b, zone).ToString("yyyy-MM", CultureInfo.InvariantCulture), keep);

            foreach (var b in succeeded.Where(b => !keep.Contains(b.Id)))
            {
                doomed.Add(b.Id);
            }
        }

        if (policy.KeepDays > 0)
        {
            var cutoff = nowUtc.AddDays(-policy.KeepDays);
            foreach (var old in ordered.Where(b => b.CreatedUtc < cutoff))
            {
                doomed.Add(old.Id);
            }
        }

        if (succeeded.FirstOrDefault() is { } newest)
        {
            foreach (var failed in ordered.Where(b => !b.Succeeded && b.CreatedUtc < newest.CreatedUtc))
            {
                doomed.Add(failed.Id);
            }
        }

        return ordered.Where(b => doomed.Contains(b.Id)).Select(b => b.Id).ToList();
    }

    /// <summary>The time zone of a schedule's cron (<c>CRON_TZ=…</c>), UTC without one (or for a schedule without a cron).</summary>
    public static TimeZoneInfo ZoneOf(string? cron)
        => string.IsNullOrWhiteSpace(cron) ? TimeZoneInfo.Utc : CronSchedule.Split(cron).Zone ?? TimeZoneInfo.Utc;

    /// <summary>Walks from the newest to the oldest and keeps the first (newest) of each bucket, until <paramref name="count"/> buckets are kept.</summary>
    private static void KeepNewestPerBucket(IReadOnlyList<RetentionItem> newestFirst, int count, Func<RetentionItem, string> bucket, HashSet<long> keep)
    {
        if (count <= 0)
        {
            return;
        }

        string? last = null;
        var kept = 0;
        foreach (var b in newestFirst)
        {
            var key = bucket(b);
            if (key == last)
            {
                continue;
            }

            last = key;
            keep.Add(b.Id);
            if (++kept >= count)
            {
                return;
            }
        }
    }

    private static DateTime Local(RetentionItem b, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(b.CreatedUtc, DateTimeKind.Utc), zone);
}
