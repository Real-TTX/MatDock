using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatDock.Web.Controls;

/// <summary>
/// A list shown for another environment than the switcher's (<c>?EnvId=</c>, <see cref="EnvSelection.View"/>) stays with it: its search form carries the
/// environment along, and its actions too, so that "Remove stopped containers" means the containers on the screen.
/// </summary>
[HtmlTargetElement("form")]
public sealed class EnvViewFormTagHelper : TagHelper
{
    // After the form tag helper of ASP.NET Core, which writes the action.
    public override int Order => 0;

    [HtmlAttributeNotBound]
    [ViewContext]
    public ViewContext ViewContext { get; set; } = default!;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (EnvSelection.View(ViewContext.HttpContext) is not { } env)
        {
            return;
        }

        var action = output.Attributes["action"]?.Value?.ToString() ?? string.Empty;
        if (string.Equals(output.Attributes["method"]?.Value?.ToString(), "get", StringComparison.OrdinalIgnoreCase))
        {
            if (action.Length == 0)
            {
                output.PostContent.AppendHtml($"<input type=\"hidden\" name=\"{EnvSelection.Parameter}\" value=\"{env}\" />");
            }

            return;
        }

        // Only the handlers of this page: the sign-out of the menu and the forms of other pages go their own way.
        var path = action.Split('?')[0];
        if (path.Length > 0 && string.Equals(path.TrimEnd('/'), ViewContext.HttpContext.Request.Path.Value?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
            && !action.Contains(EnvSelection.Parameter + "=", StringComparison.OrdinalIgnoreCase))
        {
            output.Attributes.SetAttribute("action", $"{action}{(action.Contains('?') ? '&' : '?')}{EnvSelection.Parameter}={env}");
        }
    }
}

/// <summary>After an action of such a list the browser goes back to the list of the same environment.</summary>
public sealed class EnvViewFilter : IAsyncAlwaysRunResultFilter
{
    public Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        if (HttpMethods.IsPost(request.Method)
            && context.Result is RedirectToPageResult { PageName: null } redirect
            && request.Query.TryGetValue(EnvSelection.Parameter, out var env) && long.TryParse(env, out var id)
            && redirect.RouteValues?.ContainsKey(EnvSelection.Parameter) != true)
        {
            redirect.RouteValues = new RouteValueDictionary(redirect.RouteValues) { [EnvSelection.Parameter] = id };
        }

        return next();
    }
}
