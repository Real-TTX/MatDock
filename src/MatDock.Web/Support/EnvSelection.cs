namespace MatDock.Web.Support;

/// <summary>
/// The environment the lists show, chosen in the switcher of the menu and kept in a cookie, so it applies across every page; <c>null</c> means "all
/// environments". A link may show one list for another environment (<c>?EnvId=</c>): that is for this page only and leaves the choice alone. The list
/// says so with a chip that leads back (_Layout), and its forms carry the environment along (<see cref="Controls.EnvViewFormTagHelper"/>).
/// Which environments a user may see is decided where they are read (EnvironmentService), never here.
/// </summary>
public static class EnvSelection
{
    public const string Cookie = "matdock.env";
    public const string Parameter = "EnvId";

    private static readonly object ViewKey = new();

    /// <summary>The environment of a list (null = all): the one its address names, else the switcher's. Marks the page as a list of that environment.</summary>
    public static long? Resolve(HttpContext ctx)
    {
        if (Named(ctx) is { } named)
        {
            ctx.Items[ViewKey] = named;
        }

        return Current(ctx);
    }

    /// <summary>The environment a form starts with (null = all): the one the address names, else the switcher's.</summary>
    public static long? Current(HttpContext ctx) => Named(ctx) is { } named ? Positive(named) : Chosen(ctx);

    /// <summary>The switcher's choice (null = all), whatever the address says.</summary>
    public static long? Chosen(HttpContext ctx)
        => ctx.Request.Cookies.TryGetValue(Cookie, out var c) && long.TryParse(c, out var id) ? Positive(id) : null;

    /// <summary>The environment (0 = all) a list was asked for by its address (see <see cref="Resolve"/>); null when it follows the switcher.</summary>
    public static long? View(HttpContext ctx) => ctx.Items.TryGetValue(ViewKey, out var id) ? (long?)id : null;

    /// <summary>What a link of such a list to itself adds to its address (<c>&amp;EnvId=3</c>), empty when the list follows the switcher.</summary>
    public static string Keep(HttpContext ctx) => View(ctx) is { } id ? $"&{Parameter}={id}" : string.Empty;

    /// <summary>
    /// The address of a list that shows <paramref name="env"/>, for the way back from something on it: the plain list when the switcher already shows
    /// it, and only else the list of this one environment.
    /// </summary>
    public static string List(HttpContext ctx, string list, long env, bool refresh = false)
        => list + (Chosen(ctx) is { } chosen && chosen != env, refresh) switch
        {
            (true, true) => $"?{Parameter}={env}&Refresh=true",
            (true, false) => $"?{Parameter}={env}",
            (false, true) => "?Refresh=true",
            _ => string.Empty,
        };

    /// <summary>Resets the choice to "all" when it is the reason a list found no environment (deleted, disabled); an address says nothing about it.</summary>
    public static void Clear(HttpContext ctx)
    {
        if (Named(ctx) is not null)
        {
            return;
        }

        ctx.Response.Cookies.Append(Cookie, "all", new CookieOptions
        {
            Path = "/",
            MaxAge = TimeSpan.FromDays(365),
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
        });
    }

    private static long? Named(HttpContext ctx)
        => ctx.Request.Query.TryGetValue(Parameter, out var q) && long.TryParse(q, out var id) ? id : null;

    private static long? Positive(long id) => id > 0 ? id : null;
}
