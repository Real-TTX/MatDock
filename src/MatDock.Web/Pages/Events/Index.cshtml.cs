using System.Globalization;
using MatDock.Core.Configuration;
using MatDock.Core.Docker;
using MatDock.Core.Entities;
using MatDock.Core.Environments;
using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace MatDock.Web.Pages.Events;

/// <summary>
/// What happened on the engines (<c>docker events</c>) in a window of time: containers that started, died or turned unhealthy, images pulled, volumes and
/// networks made and removed. Of the environment chosen in the menu, or of all; filtered by type, by the problems only, by a container, or by text.
/// </summary>
public class IndexModel : PageModel
{
    private readonly EnvironmentService _environments;
    private readonly DockerSystemService _system;
    private readonly HostReadings _readings;
    private readonly string _helperImage;

    private const int PageSize = 50;

    public IndexModel(EnvironmentService environments, DockerSystemService system, HostReadings readings, IOptions<MatDockOptions> options)
    {
        _environments = environments;
        _system = system;
        _readings = readings;
        _helperImage = options.Value.HelperImage;
    }

    [BindProperty(SupportsGet = true)] public int Hours { get; set; } = 24;
    [BindProperty(SupportsGet = true)] public string? Type { get; set; }
    /// <summary>
    /// What to show: empty = what is important (<see cref="EventView.Worth"/>: no health probes, no reads, none of MatDock's own helper containers),
    /// <c>problems</c> of those, or <c>all</c> = every event as Docker reports it.
    /// </summary>
    [BindProperty(SupportsGet = true)] public string? Show { get; set; }
    [BindProperty(SupportsGet = true)] public string? Container { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    [BindProperty(SupportsGet = true, Name = PaginationModel.PageParameter)] public int PageNumber { get; set; } = 1;

    /// <param name="Gone">The object was removed later in this window: there is no page of it any more.</param>
    public sealed record Row(DockerEnvironment Env, EventView View, bool Gone);

    /// <summary>The events of the page, by the day on the user's clock.</summary>
    public IReadOnlyList<IGrouping<DateTime, Row>> Days { get; private set; } = [];
    public int Total { get; private set; }
    public PaginationModel Pagination { get; private set; } = new();
    public IReadOnlyList<HostError> Errors { get; private set; } = [];
    public bool IsAll { get; private set; }

    /// <summary>Of an engine only the events from here on are known: Docker keeps the last ones only. Null when the whole window is known.</summary>
    public DateTime? SinceUtc { get; private set; }

    public ToolbarModel Toolbar => new(HttpContext)
    {
        Id = "events",
        Noun = "event",
        Search = Q,
        Filters =
        [
            // Set by the page of a container ("its events"); the chip says so and takes it away.
            new("Container", "Container", [], Container) { LinkOnly = true },
            new("Hours", "Time", DockerEvents.Windows.Select(h => new FilterOption(h.ToString(CultureInfo.InvariantCulture), h <= 24 ? $"Last {h} h" : $"Last {h / 24} days")).ToList(),
                Hours.ToString(CultureInfo.InvariantCulture)) { AllLabel = null, Default = "24" },
            new("Type", "Type", DockerEvents.Types.Select(t => new FilterOption(t, char.ToUpperInvariant(t[0]) + t[1..])).ToList(), Type),
            new("Show", "Show", [new("problems", "Problems only"), new("all", "Everything")], Show) { AllLabel = "Important" },
        ],
        Total = Total,
        Matching = Total,
        // Nothing in the last 24 hours: the way to a longer time stays.
        Always = true,
    };

    public async Task OnGetAsync()
    {
        var ct = HttpContext.RequestAborted;
        Hours = DockerEvents.Windows.Contains(Hours) ? Hours : 24;
        Type = Type is not null && DockerEvents.Types.Contains(Type) ? Type : null;

        var environments = await _environments.GetEnabledAsync(ct);
        var selected = EnvSelection.Resolve(HttpContext);
        if (selected is { } id && environments.All(e => e.Id != id))
        {
            selected = null;
            EnvSelection.Clear(HttpContext);
        }

        IsAll = selected is null;
        var targets = IsAll ? environments : environments.Where(e => e.Id == selected).ToList();

        // A few hosts at a time, like the container list.
        using var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(targets.Select(async env =>
        {
            await gate.WaitAsync(ct);
            try
            {
                // All that Docker still has: only then its oldest event tells how far back the list is complete. The filters come after it.
                var known = _readings.EventsAsync(env, ct);
                var (read, error) = await _system.GetEventsAsync(env, hours: null, ct: ct, certain: true);
                return (env, read, error, events: error is null ? HostEvents.After(await known, read, _helperImage, DateTime.UtcNow) : await known);
            }
            finally
            {
                gate.Release();
            }
        }));

        Errors = results.Where(r => r.error is not null).Select(r => new HostError(r.env.Id, r.env.Name, r.error!)).ToList();
        Show = Show is "problems" or "all" ? Show : null;
        var start = DateTime.UtcNow.AddHours(-Hours);
        SinceUtc = results.Where(r => r.error is null).Max(r => Since(r.events!)) is { } since && since > start ? since : null;
        var rows = results
            .SelectMany(r =>
            {
                // What Docker has, and what it has forgotten since but MatDock still knows.
                var oldest = r.read.Count > 0 ? r.read.Min(e => e.TimeUtc) : DateTime.MaxValue;
                var forgotten = r.events?.Events.Where(e => e.TimeUtc < oldest) ?? [];
                var events = (Show == "all" ? r.read : EventView.Worth(r.read, _helperImage, Type)).Concat(forgotten).Where(e => e.TimeUtc >= start).ToList();
                var gone = events.Where(e => e.Action is "destroy" or "remove" or "delete" or "untag").Select(e => (e.Type, e.Id)).ToHashSet();
                var asked = events.Where(IsAsked);
                var views = Show == "all" ? asked.Select(EventView.Of) : EventView.Tell(asked);
                return views.Where(v => (Show != "problems" || v.IsProblem) && v.Matches(Q)).Select(v => new Row(r.env, v, gone.Contains((v.Event.Type, v.Event.Id))));
            })
            .OrderByDescending(r => r.View.Event.TimeUtc)
            .ToList();

        Total = rows.Count;
        Pagination = new PaginationModel { Page = PageNumber, PageSize = PageSize, TotalItems = rows.Count };
        Pagination.Normalize();
        Days = rows.Skip((Pagination.Page - 1) * PageSize).Take(PageSize).GroupBy(r => r.View.Event.TimeUtc.ToUserTime().Date).ToList();
    }

    /// <summary>Whether the filters ask for an event of this object.</summary>
    private bool IsAsked(DockerEvent e)
        => (Type is null || e.Type == Type)
           && (string.IsNullOrEmpty(Container) || (e.Type == "container" && (e.Name == Container || e.Id.StartsWith(Container, StringComparison.Ordinal))));

    /// <summary>
    /// From when on none of the events that are asked for is missing, whatever the other filters leave of them. MatDock itself keeps the important ones, for a
    /// day (<see cref="HostEvents"/>); of all the others and of the time before there is only what Docker still has.
    /// </summary>
    private DateTime? Since(HostEvents events)
    {
        if (Show == "all" || Type is "network" or "volume")
        {
            return events.OldestUtc;
        }

        var kept = DateTime.UtcNow - HostEvents.Keep;
        var since = events.SinceUtc > kept ? events.SinceUtc : kept;
        return events.OldestUtc < since ? events.OldestUtc : since;
    }

    public static string DayName(DateTime day)
    {
        var today = DateTime.UtcNow.ToUserTime().Date;
        return day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    public string? LinkOf(Row row) => row.Gone ? null : row.View.Event switch
    {
        { Type: "container" } e => $"/Containers/ContainerDetail?envId={row.Env.Id}&id={Uri.EscapeDataString(e.Id)}",
        { Type: "image", Name: { } name } => $"/Images/Detail?envId={row.Env.Id}&reference={Uri.EscapeDataString(name)}",
        { Type: "volume", Name: { } name } => $"/Volumes/Detail?envId={row.Env.Id}&volume={Uri.EscapeDataString(name)}",
        { Type: "network" } e => $"/Networks/Detail?envId={row.Env.Id}&network={Uri.EscapeDataString(e.Name ?? e.Id)}",
        _ => null,
    };
}
