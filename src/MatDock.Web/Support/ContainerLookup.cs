using MatDock.Core.Containers;
using MatDock.Core.Entities;

namespace MatDock.Web.Support;

/// <summary>The name of a container for a page that was opened with its id: the title says "gitea-db-1", not "9668df8a83d9".</summary>
public static class ContainerLookup
{
    /// <summary>How long a page waits for the list of a slow host before it shows the id.</summary>
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(1.5);

    public static async Task<string> ContainerNameAsync(this HostReadings readings, DockerEnvironment env, string id, CancellationToken ct)
    {
        var fallback = id.Length > 12 && id.All(char.IsAsciiHexDigit) ? id[..12] : id;
        if (id.Length == 0 || !env.IsEnabled || env.Status is EnvironmentStatus.Offline or EnvironmentStatus.Error)
        {
            return fallback;
        }

        try
        {
            var containers = await readings.ContainersAsync(env, ct).WaitAsync(Wait, ct);
            return (containers.FirstOrDefault(c => c.Name == id) ?? containers.FirstOrDefault(c => SameId(c.Id, id)))?.Name ?? fallback;
        }
        catch (TimeoutException)
        {
            return fallback;
        }
    }

    // One of the two may be the short form of the other.
    private static bool SameId(string a, string b)
        => Math.Min(a.Length, b.Length) >= 12 && (a.StartsWith(b, StringComparison.Ordinal) || b.StartsWith(a, StringComparison.Ordinal));
}
