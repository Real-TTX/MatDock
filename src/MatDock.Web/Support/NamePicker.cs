namespace MatDock.Web.Support;

/// <summary>
/// Names to tick (volumes, stacks) instead of typing them from memory. A name that was chosen and is not there any more stays in the list, ticked, so a save
/// does not lose it.
/// </summary>
/// <param name="Field">The name each ticked box posts its value under.</param>
/// <param name="Noun">What is listed, in the singular ("volume").</param>
/// <param name="Error">Why the list could not be read; the chosen names are shown all the same.</param>
/// <param name="Empty">What to say when there is nothing to tick.</param>
public sealed record NamePicker(string Field, string Noun, string Icon, IReadOnlyList<NamePicker.Choice> Choices, string? Error = null, string? Empty = null)
{
    public sealed record Choice(string Name, bool Ticked, bool Found);

    /// <summary>The names that are there and the chosen ones that are not, by name; without a list (<paramref name="there"/> null) nothing is said to be missing.</summary>
    public static IReadOnlyList<Choice> From(IEnumerable<string>? there, IEnumerable<string> chosen)
    {
        var ticked = chosen.Select(n => n.Trim()).Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        var found = there?.ToHashSet(StringComparer.Ordinal);
        return (found ?? []).Union(ticked).Order(StringComparer.OrdinalIgnoreCase).Select(n => new Choice(n, ticked.Contains(n), found?.Contains(n) != false)).ToList();
    }
}
