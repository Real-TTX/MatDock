using MatDock.Web.Controls;

namespace MatDock.Web.Support;

/// <summary>One way to sort a list: its key (in the address), the text in the sort dialog and what the items are compared by.</summary>
public sealed record SortChoice<T>(string Key, string Label, Func<T, IComparable?> Value);

/// <summary>What a list is sorted by. The address names it as <c>SortKey=Name&amp;Dir=desc</c>; an older link has both in one (<c>SortKey=NameDesc</c>).</summary>
public readonly record struct ListSort(string Key, bool Descending)
{
    public const string DirectionParameter = "Dir";
    public const string Up = "asc";
    public const string Down = "desc";

    /// <summary>The sort the address asks for; the first of <paramref name="keys"/> when it names none of them.</summary>
    public static ListSort Read(HttpRequest request, IEnumerable<string> keys)
        => Read(request.Query[ToolbarModel.SortParameter].ToString(), request.Query[DirectionParameter].ToString(), keys);

    internal static ListSort Read(string? sortKey, string? direction, IEnumerable<string> keys)
    {
        var all = keys as IReadOnlyList<string> ?? keys.ToList();
        foreach (var key in all)
        {
            if (string.Equals(sortKey, key, StringComparison.OrdinalIgnoreCase))
            {
                return new(key, string.Equals(direction, Down, StringComparison.OrdinalIgnoreCase));
            }

            if (string.Equals(sortKey, key + "Asc", StringComparison.OrdinalIgnoreCase) || string.Equals(sortKey, key + "Desc", StringComparison.OrdinalIgnoreCase))
            {
                return new(key, sortKey!.EndsWith("Desc", StringComparison.OrdinalIgnoreCase));
            }
        }

        // Only the direction: the list as it is always sorted, the other way round.
        return new(all[0], string.IsNullOrEmpty(sortKey) && string.Equals(direction, Down, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>Search and sort of a list that is read completely: the same behaviour on every such page.</summary>
public static class ListView
{
    /// <summary>The sorts of a list; the first one is how it is sorted without a choice.</summary>
    public static IReadOnlyList<SortChoice<T>> Sorts<T>(params (string Field, Func<T, IComparable?> Value)[] fields)
        => fields.Select(f => new SortChoice<T>(f.Field, f.Field, f.Value)).ToList();

    /// <summary>The same for a list whose key in the address is not the text of the dialog.</summary>
    public static IReadOnlyList<SortChoice<T>> Sorts<T>(params (string Key, string Label, Func<T, IComparable?> Value)[] fields)
        => fields.Select(f => new SortChoice<T>(f.Key, f.Label, f.Value)).ToList();

    public static ListSort Read<T>(HttpRequest request, IReadOnlyList<SortChoice<T>> sorts) => ListSort.Read(request, sorts.Select(s => s.Key));

    /// <summary>What the sort dialog of the toolbar offers.</summary>
    public static IReadOnlyList<FilterOption> Options<T>(IReadOnlyList<SortChoice<T>> sorts) => sorts.Select(s => new FilterOption(s.Key, s.Label)).ToList();

    /// <summary>The items that contain the search text (case ignored) in one of the fields, in the chosen sort.</summary>
    public static List<T> Apply<T>(IEnumerable<T> items, string? search, IReadOnlyList<SortChoice<T>> sorts, ListSort sort, params Func<T, string?>[] searchFields)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            items = items.Where(item => searchFields.Any(field => field(item)?.Contains(text, StringComparison.OrdinalIgnoreCase) == true));
        }

        return Order(items, sorts, sort).ToList();
    }

    /// <summary>The items in the chosen sort; equal ones stay in the order they came in.</summary>
    public static IEnumerable<T> Order<T>(IEnumerable<T> items, IReadOnlyList<SortChoice<T>> sorts, ListSort sort)
    {
        var by = sorts.FirstOrDefault(s => s.Key == sort.Key) ?? sorts[0];
        return sort.Descending ? items.OrderByDescending(by.Value, ByValue) : items.OrderBy(by.Value, ByValue);
    }

    /// <summary>The toolbar of a short list the server searches: one search field and the sort dialog.</summary>
    public static ToolbarModel Toolbar<T>(HttpContext context, string noun, string? q, IReadOnlyList<SortChoice<T>> sorts, int total, int matching, string? nouns = null)
        => new(context)
        {
            Id = "list",
            Noun = noun,
            Nouns = nouns,
            Search = q,
            Sorts = Options(sorts),
            Sort = Read(context.Request, sorts),
            Total = total,
            Matching = matching,
        };

    private static readonly IComparer<IComparable?> ByValue = Comparer<IComparable?>.Create((a, b) => (a, b) switch
    {
        (null, null) => 0,
        (null, _) => -1,
        (_, null) => 1,
        (string x, string y) => string.Compare(x, y, StringComparison.OrdinalIgnoreCase),
        _ => a.CompareTo(b),
    });
}
