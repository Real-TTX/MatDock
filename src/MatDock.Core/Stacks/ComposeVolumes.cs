using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace MatDock.Core.Stacks;

/// <summary>
/// The data of a compose file, told apart by whose it is. Compose makes most volumes for the stack alone, as <c>&lt;stack&gt;_&lt;name&gt;</c>: the
/// same file under another stack name gets others. One with a <c>name:</c> of its own, an <c>external</c> one, one on a device (a share, a folder of the host)
/// or one of a volume plugin is the same data for every stack that uses the file, and so is a folder of the host that a service writes to.
/// </summary>
/// <param name="Own">The names in the file of those that compose makes for the stack alone.</param>
/// <param name="Shared">The names in the file of all others, also of those with something this does not know: when in doubt they are shared.</param>
/// <param name="Folders">What the services mount and may write to outside the folder of the stack, as it stands in the file; also what a variable names.</param>
/// <param name="ContainerNames">The names the file gives its containers itself: only one stack of a host can have them.</param>
public sealed record ComposeVolumes(IReadOnlySet<string> Own, IReadOnlyList<string> Shared, IReadOnlyList<string> Folders, IReadOnlyList<string> ContainerNames)
{
    /// <summary>Null when the file cannot be read, or takes a part of itself from elsewhere (<c>include</c>, <c>extends</c> with a file).</summary>
    /// <param name="path">Where the file is in the folder of the stack: in a repository it may be deeper, and <c>../data</c> is still the stack's own then.</param>
    public static ComposeVolumes? Read(string yaml, string path = "")
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(yaml));
            return stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode root ? Read(root, path.Count(c => c == '/')) : null;
        }
        catch (YamlException)
        {
            return null;
        }
    }

    private static ComposeVolumes? Read(YamlMappingNode root, int depth)
    {
        var services = Child(root, "services") as YamlMappingNode;
        if (Child(root, "include") is not null || Child(root, "<<") is not null || services is not null && Child(services, "<<") is not null)
        {
            return null;
        }

        var folders = new List<string>();
        var containers = new List<string>();
        foreach (var service in services?.Children.Values.OfType<YamlMappingNode>() ?? [])
        {
            if (Merged(service, "extends") is YamlMappingNode extends && Child(extends, "file") is not null)
            {
                return null;
            }

            folders.AddRange(List(Merged(service, "volumes")).Select(mount => WritesTo(mount, depth)).OfType<string>());
            folders.AddRange(List(Merged(service, "volumes_from")).Select(Text).OfType<string>()
                .Where(from => from.StartsWith("container:", StringComparison.Ordinal) && !IsReadOnly(from)));
            if (Text(Merged(service, "container_name")) is { Length: > 0 } name)
            {
                containers.Add(name);
            }
        }

        var volumes = (Child(root, "volumes") as YamlMappingNode)?.Children.ToLookup(v => IsOwn(v.Value), v => Text(v.Key) ?? string.Empty);
        return new ComposeVolumes(volumes?[true].ToHashSet(StringComparer.Ordinal) ?? [], volumes?[false].ToList() ?? [], folders, containers);
    }

    private static bool IsOwn(YamlNode volume) => volume switch
    {
        YamlScalarNode { Value: null or "" or "~" or "null" } => true,
        YamlMappingNode map => map.Children.All(option => (option.Key as YamlScalarNode)?.Value switch
        {
            "labels" => true,
            // A plugin keeps the data where its own options say (mountpoint, sshcmd, remote …), whatever the volume is called.
            "driver" => option.Value is YamlScalarNode { Value: null or "" or "~" or "null" or "local" },
            "driver_opts" => option.Value is YamlMappingNode options && Child(options, "device") is null && Child(options, "<<") is null,
            "external" => option.Value is YamlScalarNode { Value: "false" },
            var key => key?.StartsWith("x-", StringComparison.Ordinal) == true,
        }),
        _ => false,
    };

    /// <summary>The place outside the stack that a mount of a service writes to; null when it is read only, a volume or a folder of the stack.</summary>
    private static string? WritesTo(YamlNode mount, int depth)
    {
        if (mount is YamlMappingNode map)
        {
            var source = Text(Merged(map, "source") ?? Merged(map, "src"));
            return source is null || Text(Merged(map, "type")) is "image" or "npipe" or "tmpfs" || bool.TryParse(Text(Merged(map, "read_only")), out var readOnly) && readOnly
                || !IsOutside(source, depth) ? null : source;
        }

        var text = Text(mount) ?? string.Empty;
        var colon = IsDrive(text) ? text.IndexOf(':', 2) : text.IndexOf(':');
        if (colon < 0)
        {
            return text.Contains('$') ? text : null; // only a path in the container: a volume without a name
        }

        // A default in a variable may hold colons of its own (${DATA:-/srv/shop}:/data): said as it stands.
        return IsReadOnly(text) || !IsOutside(text[..colon], depth) ? null : text[..colon].Contains('$') ? text : text[..colon];
    }

    /// <summary>The options behind the last colon say <c>ro</c>.</summary>
    private static bool IsReadOnly(string mount) => mount[(mount.LastIndexOf(':') + 1)..].Split(',').Contains("ro");

    /// <summary>
    /// A source of a mount that is neither the name of a volume nor below the folder of the stack (the file is <paramref name="depth"/> folders down in it),
    /// or that a variable names (nobody knows then).
    /// </summary>
    private static bool IsOutside(string source, int depth)
    {
        if (source.Contains('$') || source.StartsWith('~') || IsDrive(source))
        {
            return true;
        }

        if (source.StartsWith('/'))
        {
            return !IsOfTheSystem(ComposeRelocate.Join("/", source));
        }

        return source.Split('/').Any(part => (depth += part switch { "" or "." => 0, ".." => -1, _ => 1 }) < 0);
    }

    /// <summary>Sockets, devices and settings of the host: every container may have them, they are nobody's data.</summary>
    private static bool IsOfTheSystem(string path)
        => path is "/etc/localtime" or "/etc/timezone" || path.EndsWith(".sock", StringComparison.Ordinal)
           || new[] { "/dev", "/lib/modules", "/proc", "/run", "/sys", "/var/run" }.Any(p => path == p || path.StartsWith(p + "/", StringComparison.Ordinal));

    /// <summary><c>C:\data</c>, <c>C:/data</c>: a folder of a Windows host.</summary>
    private static bool IsDrive(string text) => text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/';

    private static string? Text(YamlNode? node) => (node as YamlScalarNode)?.Value;

    /// <summary>The entries of a list; something else than a list is not known.</summary>
    private static IEnumerable<YamlNode> List(YamlNode? node) => node switch
    {
        null or YamlScalarNode { Value: null or "" or "~" or "null" } => [],
        YamlSequenceNode list => list.Children,
        _ => throw new YamlException("Not a list."),
    };

    /// <summary>A setting, also when it comes from a shared part of the file (<c>&lt;&lt;: *common</c>).</summary>
    private static YamlNode? Merged(YamlMappingNode map, string key, int depth = 0)
        => depth > 20 ? throw new YamlException("A part of the file holds itself.")
            : Child(map, key) ?? Child(map, "<<") switch
            {
                YamlMappingNode from => Merged(from, key, depth + 1),
                YamlSequenceNode several => several.Children.OfType<YamlMappingNode>().Select(from => Merged(from, key, depth + 1)).FirstOrDefault(found => found is not null),
                _ => null,
            };

    private static YamlNode? Child(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
}
