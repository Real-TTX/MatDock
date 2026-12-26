using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace MatDock.Core.Stacks;

/// <summary>Reads the text of a compose file into its nodes. The text comes from a user or a repository: whatever is wrong with it is a <see cref="YamlException"/>.</summary>
public static class ComposeYaml
{
    /// <exception cref="YamlException">The text is no YAML, or one that <see cref="BoundedYamlParser"/> refuses.</exception>
    public static YamlStream Load(string yaml)
    {
        var stream = new YamlStream();
        var parser = new BoundedYamlParser(yaml);
        try
        {
            stream.Load(parser);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // How YamlDotNet says some mistakes: a '[' without its ']', a tag that is none, a character that does not exist.
            throw parser.Unreadable(ex);
        }

        return stream;
    }

    /// <summary>A setting, also when it comes from a shared part of the file (<c>&lt;&lt;: *common</c>). No part holds itself: <see cref="Load"/> refuses that.</summary>
    internal static YamlNode? Merged(YamlMappingNode map, string key)
        => Child(map, key) ?? Child(map, "<<") switch
        {
            YamlMappingNode from => Merged(from, key),
            YamlSequenceNode several => several.Children.OfType<YamlMappingNode>().Select(from => Merged(from, key)).FirstOrDefault(found => found is not null),
            _ => null,
        };

    private static YamlNode? Child(YamlMappingNode map, string key) => map.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;
}
