namespace MatDock.Core.Docker;

/// <summary>
/// The short-lived containers MatDock starts itself: the readings of a host, the work on a volume, a scan, a handover. They all carry a label, so the
/// events of an engine can tell them from the containers of its owner (<see cref="DockerEvents.WithoutHelpers"/>).
/// </summary>
public static class HelperContainers
{
    public const string Label = "matdock.helper";

    /// <summary>The label as an argument of <c>docker run</c>.</summary>
    public const string LabelArgument = "--label " + Label + "=1";

    /// <summary>The start of every such run: it removes itself when it ends.</summary>
    public const string Run = "run --rm " + LabelArgument;

    /// <summary>The label as a further column of <c>docker ps --format</c>, behind a tab: empty for the containers of the owner.</summary>
    public const string Column = "\\t{{.Label \"" + Label + "\"}}";

    /// <summary>Takes the helpers out of lines <c>name&lt;TAB&gt;…</c> that end with <see cref="Column"/>.</summary>
    /// <returns>The other lines, and the names of the helpers.</returns>
    public static (string Others, IReadOnlySet<string> Names) Split(string output)
    {
        var lines = output.Split('\n').ToLookup(l => l.TrimEnd('\r').Split('\t') is { Length: > 2 } parts && parts[2].Length > 0);
        return (string.Join('\n', lines[false]), lines[true].Select(l => l.Split('\t')[0]).ToHashSet(StringComparer.Ordinal));
    }
}
