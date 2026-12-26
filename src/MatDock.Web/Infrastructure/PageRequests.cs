namespace MatDock.Web.Infrastructure;

/// <summary>Which requests are a person opening a page in the browser (those get an error page, see Program.cs).</summary>
public static class PageRequests
{
    /// <summary>What is not a page: the APIs and the platform contract, MCP, sockets, webhooks, the endpoints of the pages' scripts, the toolkit, probes.</summary>
    private static readonly PathString[] Other =
        ["/api", "/mcp", "/webhooks", "/terminal/ws", "/logs/ws", "/ui", "/metrics", "/healthz", "/matui", "/css", "/js", "/img", "/lib"];

    public static bool IsPage(HttpContext context)
        => context.Request.Headers.Accept.Any(a => a?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true)
           && !Path.HasExtension(context.Request.Path.Value)
           && !Other.Any(o => context.Request.Path.StartsWithSegments(o));
}
