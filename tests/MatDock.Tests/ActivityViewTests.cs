using System.Reflection;
using MatDock.Web.Infrastructure;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Xunit;

namespace MatDock.Tests;

/// <summary>The activity log in words.</summary>
public sealed class ActivityViewTests
{
    [Theory]
    [InlineData("Stacks / Edit · SaveDeploy", "gitea", "Deployed stack gitea")]
    [InlineData("Images · Remove", "nginx:1.27", "Deleted image nginx:1.27")]
    [InlineData("Images · Remove", "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "Deleted image 0123456789ab")]
    [InlineData("Containers · Stop", "web-1", "Stopped container web-1")]
    [InlineData("Schedules · Delete", "12", "Deleted schedule #12")]
    [InlineData("Schedules · Delete", null, "Deleted schedule")]
    [InlineData("Environments / Detail · Cleanup", "3", "Cleaned up an environment")]
    [InlineData("Backups / Restore", "gitea_data", "Restored a backup: gitea_data")]
    [InlineData("Stacks / Image", "gitea", "Changed the image of a service of stack gitea")]
    [InlineData("Stacks / Image · Reset", "gitea", "Went back to the compose file's image in stack gitea")]
    [InlineData("Stacks / Update · Pin", "gitea", "Pinned or unpinned a service of stack gitea")]
    [InlineData("PUT /api/v1/environments/local", null, "PUT /api/v1/environments/local")]
    [InlineData("Somewhere · Else", "x", "Somewhere · Else x")]
    public void A_line_says_what_was_done(string action, string? target, string expected) => Assert.Equal(expected, ActivityView.Words(action, target));

    /// <summary>A new handler needs its words (or a place among the harmless ones), else the log shows its route.</summary>
    [Fact]
    public void Every_change_a_page_can_make_has_words()
    {
        const string Root = "MatDock.Web.Pages";
        var unnamed = typeof(ActivityView).Assembly.GetTypes()
            .Where(t => typeof(PageModel).IsAssignableFrom(t) && !t.IsAbstract && t.Namespace?.StartsWith(Root, StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.Name.StartsWith("OnPost", StringComparison.Ordinal))
                .Select(m => (
                    Page: t.Namespace![Root.Length..].Replace('.', '/') + "/" + t.Name[..^"Model".Length],
                    Handler: m.Name["OnPost".Length..].Replace("Async", string.Empty, StringComparison.Ordinal))))
            .Where(h => !ActivityPageFilter.Harmless.Contains(h) && h.Page is not ("/Account/Login" or "/Account/Logout" or "/Setup" or "/Error")
                // Their verb is what the form asks for (below).
                && h.Handler is not ("Action" or "ContainerAction"))
            .Select(h => ActivityPageFilter.Describe(h.Page) + (h.Handler.Length == 0 ? string.Empty : " · " + h.Handler))
            .Where(action => ActivityView.Known(action) is null)
            .Concat(Enum.GetNames<MatDock.Core.Containers.ContainerAction>().SelectMany(a => new[] { "Containers", "Containers / ContainerDetail", "Containers / Stack", "Stacks" }.Select(p => $"{p} · {a}"))
                .Concat(Enum.GetNames<MatDock.Web.Pages.Containers.StackModel.StackVerb>().Select(v => "Containers / Stack · " + v))
                .Where(action => ActivityView.Known(action) is null))
            .Order(StringComparer.Ordinal).ToList();
        Assert.True(unnamed.Count == 0, string.Join("\n", unnamed));
    }
}
