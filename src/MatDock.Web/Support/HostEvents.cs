using MatDock.Core.Docker;

namespace MatDock.Web.Support;

/// <summary>
/// The important events of a host over the last day. Docker keeps only its last <see cref="DockerEvents.DaemonKeeps"/> events, and on a host that is read
/// over its Docker API alone MatDock's own helper containers push the others out within minutes: what was read once is kept here until it is a day old.
/// </summary>
/// <param name="Events">Newest first.</param>
/// <param name="SinceUtc">From here on they are all there; what happened before may be missing.</param>
/// <param name="OldestUtc">The oldest event Docker itself still had, important or not: it forgets them in order, so of the later ones none is missing.</param>
/// <param name="NewestUtc">The newest event of the last reading, important or not: the next one follows on it without a gap when it still has it.</param>
public sealed record HostEvents(IReadOnlyList<DockerEvent> Events, DateTime SinceUtc, DateTime OldestUtc, DateTime NewestUtc)
{
    public static readonly TimeSpan Keep = TimeSpan.FromHours(24);

    /// <summary>More are not kept; the time they reach back to is then the one from which on all are there.</summary>
    public const int Most = 1000;

    /// <summary>What is known after <paramref name="read"/>, everything Docker still has, on top of what was known <paramref name="before"/>.</summary>
    /// <remarks>How many events there are says nothing: a full Docker may answer with fewer, and one that was started again has forgotten all of them.</remarks>
    public static HostEvents After(HostEvents? before, IReadOnlyList<DockerEvent> read, string helperImage, DateTime nowUtc)
    {
        var start = nowUtc - Keep;
        var oldest = read.Count > 0 ? read.Min(e => e.TimeUtc) : nowUtc;
        var follows = before is not null && before.NewestUtc >= oldest && before.SinceUtc < oldest;
        var since = follows ? before!.SinceUtc : oldest;
        var events = EventView.Worth(read, helperImage).Concat(before?.Events.Where(e => e.TimeUtc < oldest) ?? []).Where(e => e.TimeUtc >= start)
            .OrderByDescending(e => e.TimeUtc).ToList();
        if (events.Count > Most)
        {
            events.RemoveRange(Most, events.Count - Most);
            since = events[^1].TimeUtc > since ? events[^1].TimeUtc : since;
        }

        return new HostEvents(
            events,
            since,
            oldest,
            read.Count > 0 ? read.Max(e => e.TimeUtc) : before?.NewestUtc ?? DateTime.MinValue);
    }
}
