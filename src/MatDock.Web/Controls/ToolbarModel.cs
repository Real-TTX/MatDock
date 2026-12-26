using MatDock.Web.Support;

namespace MatDock.Web.Controls;

public sealed record FilterOption(string Value, string Label);

/// <summary>One filter of a list. In the dialog it is a select whose first option (<see cref="AllLabel"/>) means "no filter".</summary>
public sealed record FilterField(string Name, string Label, IReadOnlyList<FilterOption> Options, string? Selected)
{
    /// <summary>The text of the empty option; null when one of the <see cref="Options"/> is the default (<see cref="Default"/>).</summary>
    public string? AllLabel { get; init; } = "All";

    /// <summary>The value that applies when nothing is chosen: it is no filter in effect and gets no chip.</summary>
    public string Default { get; init; } = string.Empty;

    /// <summary>A filter only a link sets (the volume of the backups): a chip shows it and takes it away, the dialog does not offer it.</summary>
    public bool LinkOnly { get; init; }

    public bool Active => !string.IsNullOrEmpty(Selected) && Selected != Default;

    public string SelectedLabel => Options.FirstOrDefault(o => o.Value == Selected)?.Label ?? Selected ?? string.Empty;
}

/// <summary>
/// The toolbar of a list (<c>_Toolbar</c>, rules LIST-02 and LIST-03): the search is a field, Filter and Sort are buttons that open a dialog, then the
/// count and the switch of the views. All their fields belong to ONE GET form, so every dialog sends the complete state, and the chips and the ways back
/// are links to the same list without one of them. The names in the address (Q, Status, SortKey …) are those the list always had.
/// </summary>
public sealed class ToolbarModel(HttpContext context)
{
    public const string SearchParameter = "Q";
    public const string SortParameter = "SortKey";
    public const string ViewParameter = "view";

    /// <summary>The start of the ids of the toolbar (one page can have several lists).</summary>
    public required string Id { get; init; }

    /// <summary>What the list holds, for "7 stacks" and "1 stack".</summary>
    public required string Noun { get; init; }

    /// <summary>The plural when it is not the noun with an s.</summary>
    public string? Nouns { get; init; }

    public string? Search { get; init; }

    /// <summary>The list (a CSS selector) whose rows are all in the page: typing hides the others at once (matdock.js). Null: the server searches, on Enter.</summary>
    public string? FilterList { get; init; }

    public IReadOnlyList<FilterField> Filters { get; init; } = [];

    /// <summary>What the list can be sorted by (the key in the address and its text).</summary>
    public IReadOnlyList<FilterOption> Sorts { get; init; } = [];

    public ListSort Sort { get; init; }

    /// <summary>The view shown, "list" or "gallery"; null: the list has one view only.</summary>
    public string? View { get; init; }

    /// <summary>How many there are, before the search and the filters.</summary>
    public required int Total { get; init; }

    /// <summary>How many are left (with <see cref="FilterList"/>: before the search, the page counts that one itself).</summary>
    public required int Matching { get; init; }

    /// <summary>What stands out in the list behind the count, a link that filters for it ("2 problems").</summary>
    public (string Text, string Url)? Notice { get; set; }

    /// <summary>Seconds after which the count is read again, with the live region of the list.</summary>
    public int? Live { get; init; }

    /// <summary>The list can be empty because of what the dialog starts with (the time window of the events): the toolbar stays.</summary>
    public bool Always { get; init; }

    public string Plural => Nouns ?? Noun + "s";

    public bool SearchActive => !string.IsNullOrWhiteSpace(Search);

    public int ActiveFilters => Filters.Count(f => f.Active);

    public bool SortActive => Sorts.Count > 0 && (Sort.Key != Sorts[0].Value || Sort.Descending);

    /// <summary>A list without anything in it needs no tools (LIST-11).</summary>
    public bool Visible => Always || Total > 0 || SearchActive || ActiveFilters > 0;

    public string CountText => Matching == Total ? Ui.Count(Total, Noun, Plural) : $"{Matching} of {Ui.Count(Total, Noun, Plural)}";

    /// <summary>What the form carries besides its own fields: the view and the environment the address names.</summary>
    public IEnumerable<KeyValuePair<string, string>> Kept
    {
        get
        {
            if (View is not null && View != "list")
            {
                yield return new(ViewParameter, View);
            }

            if (EnvSelection.View(context) is { } env)
            {
                yield return new(EnvSelection.Parameter, env.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }
    }

    /// <summary>The list as it is, but with <paramref name="name"/> set to another value ("" = without it).</summary>
    public string UrlWith(string name, string value) => Url(n => n != name, new(name, value));

    /// <summary>The list as it is, without one of its tools.</summary>
    public string UrlWithout(string name) => Url(n => n != name);

    /// <summary>The list with its search and sort, without any filter.</summary>
    public string UrlWithoutFilters => Url(n => Filters.All(f => f.Name != n));

    /// <summary>The whole list, in the view and the sort chosen.</summary>
    public string UrlOfAll => Url(n => n != SearchParameter && Filters.All(f => f.Name != n));

    /// <summary>The list as it is.</summary>
    public string UrlOfThis => Url(_ => true);

    private string Url(Func<string, bool> keep, KeyValuePair<string, string>? set = null)
    {
        var pairs = Kept.ToList();
        if (SearchActive)
        {
            pairs.Add(new(SearchParameter, Search!));
        }

        pairs.AddRange(Filters.Where(f => f.Active).Select(f => new KeyValuePair<string, string>(f.Name, f.Selected!)));
        if (SortActive)
        {
            pairs.Add(new(SortParameter, Sort.Key));
            if (Sort.Descending)
            {
                pairs.Add(new(ListSort.DirectionParameter, ListSort.Down));
            }
        }

        var query = pairs.Where(p => keep(p.Key == ListSort.DirectionParameter ? SortParameter : p.Key)).ToList();
        if (set is { Value.Length: > 0 } added)
        {
            query.Add(added);
        }

        return context.Request.Path + string.Concat(query.Select((p, i) => $"{(i == 0 ? '?' : '&')}{p.Key}={Uri.EscapeDataString(p.Value)}"));
    }
}
