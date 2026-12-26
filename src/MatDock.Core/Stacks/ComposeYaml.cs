using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace MatDock.Core.Stacks;

/// <summary>Reads the text of a compose file into its nodes. The text comes from a user or a repository: whatever is wrong with it is a <see cref="YamlException"/>.</summary>
public static class ComposeYaml
{
    /// <exception cref="YamlException">The text is no YAML, or nests deeper than the reader follows (about 100 levels).</exception>
    public static YamlStream Load(string yaml)
    {
        var stream = new YamlStream();
        var parser = new Parser(new StringReader(yaml));
        try
        {
            stream.Load(parser);
        }
        catch (InvalidOperationException)
        {
            // YamlDotNet says so with an exception of its own kind, without the place.
            var at = parser.Current;
            throw new YamlException(at?.Start ?? Mark.Empty, at?.End ?? Mark.Empty, "The file is nested too deeply.");
        }

        return stream;
    }
}
