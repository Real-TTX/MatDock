using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace MatDock.Core.Stacks;

/// <summary>
/// The YAML reader for text from a user or a repository. A few lines can stand for billions of nodes (an alias of a list of aliases …), and YamlDotNet walks
/// all of them, for example to compare keys. This refuses such a text while it is read, before anything is built from it. What compose refuses anyway goes the
/// same way: a list or a map as a key, a part that holds itself, an alias before its anchor.
/// </summary>
internal sealed class BoundedYamlParser(string yaml) : IParser
{
    /// <summary>As deep as YamlDotNet's own nodes go; its deserializer has no limit and gets slower with every level.</summary>
    private const int MaxDepth = 100;

    /// <summary>What the aliases of a text may add to it, in nodes. A large compose file with shared parts adds some thousand.</summary>
    private const int MaxAliased = 100_000;

    /// <summary>A long text counts as one more node per line and per so many characters: it is copied where an alias stands.</summary>
    private const int CharactersPerNode = 100;

    /// <summary>The longest key: YAML's own limit for one that is written without a '?'. Messages repeat it.</summary>
    private const int MaxKey = 1024;

    /// <summary>The longest tag, written out: a prefix of the file (%TAG) stands in every tag that uses it.</summary>
    private const int MaxTag = 256;

    private readonly Parser _parser = new(new StringReader(yaml));
    private readonly Dictionary<AnchorName, Part> _anchors = [];
    private readonly Stack<Part> _open = [];
    private int _aliased;

    /// <summary>The end of the last node.</summary>
    private Mark _read = Mark.Empty;

    public ParsingEvent? Current => _parser.Current;

    /// <exception cref="YamlException">The text is no YAML, or one of those this refuses.</exception>
    public bool MoveNext()
    {
        if (!_parser.MoveNext())
        {
            return false;
        }

        switch (_parser.Current)
        {
            case DocumentStart:
                _anchors.Clear();
                break;
            case AnchorAlias alias:
                Add(alias, Aliased(alias));
                break;
            case Scalar scalar:
                Add(scalar, new Part { Size = 1 + scalar.Value.Length / CharactersPerNode + scalar.Value.AsSpan().Count('\n') }, scalar.Anchor);
                break;
            case SequenceStart sequence:
                Open(sequence, new Part { IsCollection = true, IsOpen = true, IsFlow = sequence.Style == SequenceStyle.Flow, Start = sequence.Start });
                break;
            case MappingStart mapping:
                Open(mapping, new Part { IsCollection = true, IsOpen = true, IsMap = true, IsFlow = mapping.Style == MappingStyle.Flow, Start = mapping.Start });
                break;
            case SequenceEnd or MappingEnd:
                var closed = _open.Pop();
                closed.IsOpen = false;
                if (_open.TryPeek(out var parent))
                {
                    parent.Size += closed.Size;
                }

                break;
        }

        return true;
    }

    /// <summary>The error for a text that YamlDotNet gives up on without a place: a list in brackets without its end, or a tag or character that is none.</summary>
    public YamlException Unreadable(Exception reason)
    {
        var flow = reason is InvalidOperationException ? _open.FirstOrDefault(part => part.IsFlow) : null;
        var at = flow?.Start ?? _read;
        return new YamlException(at, at, flow is null
            ? "What comes after this cannot be read (a tag or a character that is not valid?)."
            : $"The '{(flow.IsMap ? '{' : '[')}' has no end, or a line in it is not indented.");
    }

    private Part Aliased(AnchorAlias alias)
    {
        if (!_anchors.TryGetValue(alias.Value, out var part))
        {
            throw Refused(alias, $"The anchor '{alias.Value}' is not defined above this line (a value that starts with '*' needs quotes).");
        }

        if (part.IsOpen)
        {
            throw Refused(alias, $"'*{alias.Value}' stands inside the part that is itself named '&{alias.Value}'.");
        }

        _aliased += part.Size;
        return _aliased <= MaxAliased ? part : throw Refused(alias, "The aliases make the file too large.");
    }

    private void Open(NodeEvent start, Part part)
    {
        Add(start, part, start.Anchor);
        _open.Push(part);
    }

    /// <summary>A node at the place the reader is at: checks it and counts it to the list or map it stands in (one that opens is counted when it closes).</summary>
    private void Add(ParsingEvent at, Part part, AnchorName anchor = default)
    {
        _read = at.End;
        if (_open.Count >= MaxDepth)
        {
            throw Refused(at, "The file is nested too deeply.");
        }

        if (at is NodeEvent { Tag: { IsEmpty: false } tag } && tag.Value.Length > MaxTag)
        {
            throw Refused(at, "The tag is too long.");
        }

        if (_open.TryPeek(out var parent))
        {
            if (parent.IsMap && (parent.IsAtKey = !parent.IsAtKey))
            {
                if (part.IsCollection)
                {
                    throw Refused(at, "A list or a map cannot be a key" + (part.IsFlow && at is not AnchorAlias ? " (a value that starts with '{' or '[' needs quotes)." : "."));
                }

                if (at is Scalar { Value.Length: > MaxKey })
                {
                    throw Refused(at, "The key is too long.");
                }
            }

            parent.Size += part.IsOpen ? 0 : part.Size;
        }

        if (!anchor.IsEmpty)
        {
            _anchors[anchor] = part;
        }
    }

    private static YamlException Refused(ParsingEvent at, string message) => new(at.Start, at.End, message);

    /// <summary>A node of the text and what it stands for.</summary>
    private sealed class Part
    {
        /// <summary>Its nodes with all aliases written out.</summary>
        public int Size { get; set; } = 1;

        public bool IsCollection { get; init; }

        public bool IsMap { get; init; }

        /// <summary>Written in brackets.</summary>
        public bool IsFlow { get; init; }

        public Mark Start { get; init; }

        /// <summary>Its end is not read yet.</summary>
        public bool IsOpen { get; set; }

        /// <summary>In a map: the last node read in it is a key.</summary>
        public bool IsAtKey { get; set; }
    }
}
