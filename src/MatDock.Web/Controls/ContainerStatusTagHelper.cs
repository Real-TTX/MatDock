using MatDock.Web.Support;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatDock.Web.Controls;

/// <summary>
/// The state of a container from Docker's state and status text: "Running" with its uptime, "Error" with the exit code; the full text is the tooltip.
/// <code>&lt;container-status state="@c.State" status="@c.Status" /&gt;</code>
/// </summary>
[HtmlTargetElement("container-status", TagStructure = TagStructure.WithoutEndTag)]
public sealed class ContainerStatusTagHelper : StatusPillTagHelper
{
    public string? State { get; set; }
    public string? Status { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        Of = StatusView.Container(State, Status);
        base.Process(context, output);
    }
}
