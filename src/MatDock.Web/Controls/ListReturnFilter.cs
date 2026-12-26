using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.WebUtilities;

namespace MatDock.Web.Controls;

/// <summary>
/// After an action on a list the browser goes back to the list as it was: matdock.js sends the query of the page along (<c>?list=</c>), and what the
/// handler did not set itself is taken from there. Only ever the same page: the names that would lead to another one are left out.
/// </summary>
public sealed class ListReturnFilter : IAsyncAlwaysRunResultFilter
{
    public const string Parameter = "list";

    // What names a page or a handler, and what was for that one visit only.
    private static readonly HashSet<string> NotKept = new(StringComparer.OrdinalIgnoreCase) { "page", "area", "handler", "op", "refresh", Parameter };

    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsPost(request.Method)
            && context.Result is RedirectToPageResult { PageName: null } redirect
            && request.Query.TryGetValue(Parameter, out var list))
        {
            var values = new RouteValueDictionary(redirect.RouteValues);
            foreach (var (name, value) in QueryHelpers.ParseQuery(list))
            {
                if (!NotKept.Contains(name) && !values.ContainsKey(name))
                {
                    values[name] = value.ToString();
                }
            }

            redirect.RouteValues = values;
        }

        return next();
    }
}
