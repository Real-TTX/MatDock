using System.Net;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatDock.Web.Controls;

/// <summary>
/// The pill of a state (<see cref="StatusView"/>) with its small addition behind it. <c>compact</c> leaves the addition to the tooltip, for places without room.
/// <code>&lt;status-pill of="@StatusView.Enabled(c.Enabled)" /&gt;</code>
/// </summary>
[HtmlTargetElement("status-pill", TagStructure = TagStructure.WithoutEndTag)]
public class StatusPillTagHelper : TagHelper
{
    public StatusView? Of { get; set; }

    public bool Compact { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (Of is null)
        {
            output.SuppressOutput();
            return;
        }

        output.TagName = "span";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", "md-status");
        var title = Of.Title is { Length: > 0 } t ? $" title=\"{WebUtility.HtmlEncode(t)}\"" : string.Empty;
        var detail = Compact || string.IsNullOrEmpty(Of.Detail) ? string.Empty : $"<small class=\"mat-muted\">{WebUtility.HtmlEncode(Of.Detail)}</small>";
        output.Content.SetHtmlContent($"<span class=\"mat-pill {Of.Tone}\"{title}>{WebUtility.HtmlEncode(Of.Word)}</span>{detail}");
    }
}
