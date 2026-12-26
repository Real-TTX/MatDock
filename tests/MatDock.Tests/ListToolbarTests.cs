using MatDock.Web.Controls;
using MatDock.Web.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace MatDock.Tests;

/// <summary>The toolbar every list shares: what it says, the addresses of its links, the sort of an address (also an old one) and the way back after an action.</summary>
public sealed class ListToolbarTests
{
    private static ToolbarModel Toolbar(string? search = null, string? status = null, ListSort? sort = null, string? view = null, int total = 7, int matching = 7)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/Stacks";
        return new ToolbarModel(context)
        {
            Id = "stacks",
            Noun = "stack",
            Search = search,
            Filters = [new("Status", "Status", [new("running", "Running"), new("stopped", "Stopped")], status)],
            Sorts = [new("Name", "Name"), new("Cpu", "CPU")],
            Sort = sort ?? new("Name", false),
            View = view,
            Total = total,
            Matching = matching,
        };
    }

    [Fact]
    public void Without_a_choice_the_address_of_the_list_is_plain()
    {
        var toolbar = Toolbar();

        Assert.Equal("/Stacks", toolbar.UrlOfThis);
        Assert.Equal((0, false, "7 stacks"), (toolbar.ActiveFilters, toolbar.SortActive, toolbar.CountText));
    }

    [Fact]
    public void Every_link_keeps_what_it_does_not_change()
    {
        var toolbar = Toolbar("a b", "running", new("Cpu", true), "gallery", matching: 2);

        Assert.Equal("/Stacks?view=gallery&Q=a%20b&Status=running&SortKey=Cpu&Dir=desc", toolbar.UrlOfThis);
        Assert.Equal("/Stacks?view=gallery&Q=a%20b&SortKey=Cpu&Dir=desc", toolbar.UrlWithout("Status"));
        Assert.Equal("/Stacks?view=gallery&Q=a%20b&Status=running", toolbar.UrlWithout(ToolbarModel.SortParameter)); // with its direction
        Assert.Equal("/Stacks?Q=a%20b&Status=running&SortKey=Cpu&Dir=desc", toolbar.UrlWith(ToolbarModel.ViewParameter, ""));
        Assert.Equal("/Stacks?view=gallery&SortKey=Cpu&Dir=desc", toolbar.UrlOfAll);
        Assert.Equal("2 of 7 stacks", toolbar.CountText);
    }

    [Fact]
    public void A_list_without_anything_needs_no_tools_but_an_empty_result_does()
    {
        Assert.False(Toolbar(total: 0, matching: 0).Visible);
        Assert.True(Toolbar("x", total: 0, matching: 0).Visible);
        Assert.True(Toolbar(status: "running", total: 0, matching: 0).Visible);
    }

    [Theory]
    [InlineData("Cpu", "desc", "Cpu", true)]
    [InlineData("cpu", null, "Cpu", false)]
    [InlineData("CpuDesc", null, "Cpu", true)] // a link from before
    [InlineData("CpuAsc", null, "Cpu", false)]
    [InlineData(null, "desc", "Name", true)]
    [InlineData("DropTable", "desc", "Name", false)]
    public void The_address_says_the_sort_also_in_the_old_words(string? key, string? direction, string expected, bool descending)
    {
        var context = new DefaultHttpContext();
        context.Request.QueryString = QueryString.Create(new Dictionary<string, string?> { ["SortKey"] = key, ["Dir"] = direction }.Where(p => p.Value is not null));

        Assert.Equal(new ListSort(expected, descending), ListSort.Read(context.Request, ["Name", "Cpu"]));
    }

    [Fact]
    public async Task After_an_action_the_list_comes_back_as_it_was()
    {
        var result = new RedirectToPageResult(null, new { EnvId = 3 });

        await RunAsync(result, "?Q=web&Status=running&EnvId=9&op=abc&handler=Remove&page=/Users/Index&Refresh=true");

        Assert.Equal(["EnvId", "Q", "Status"], result.RouteValues!.Keys.Order());
        Assert.Equal((3, "web"), (result.RouteValues["EnvId"], result.RouteValues["Q"])); // what the handler says wins
    }

    [Fact]
    public async Task A_redirect_to_another_page_takes_nothing_along()
    {
        var result = new RedirectToPageResult("/Stacks/Edit", new { id = 3 });

        await RunAsync(result, "?Q=web");

        Assert.Equal(["id"], result.RouteValues!.Keys);
    }

    private static Task RunAsync(IActionResult result, string list)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = "POST";
        http.Request.QueryString = QueryString.Create(ListReturnFilter.Parameter, list);
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var executing = new ResultExecutingContext(action, [], result, new object());
        return new ListReturnFilter().OnResultExecutionAsync(executing, () => Task.FromResult(new ResultExecutedContext(action, [], result, new object())));
    }
}
