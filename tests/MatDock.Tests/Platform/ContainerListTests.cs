using System.Net;
using System.Text.Json;
using Xunit;

namespace MatDock.Tests.Platform;

/// <summary>The containers list finds what needs a look: unhealthy, restarting and failed ones are problems, a container that was stopped is not.</summary>
public sealed class ContainerListTests : IClassFixture<ContainerListTests.Site>
{
    public sealed class Site : IDisposable
    {
        public Site()
        {
            App = new MatDockFactory();
            App.AddLocalEnvironment("list-host");
            Add("fine", "running", "Up 2 hours (healthy)");
            Add("sick", "running", "Up 2 hours (unhealthy)");
            Add("looping", "restarting", "Restarting (1) 4 seconds ago");
            Add("failed", "exited", "Exited (1) 2 days ago");
            Add("asleep", "exited", "Exited (0) 2 days ago");
        }

        public MatDockFactory App { get; }

        public void Dispose() => App.Dispose();

        private void Add(string name, string state, string status)
            => App.Hosts.Containers.Add(JsonSerializer.Serialize(new { ID = name.PadRight(12, '0'), Names = name, Image = "nginx:1.27", State = state, Status = status, Labels = string.Empty, Ports = string.Empty }));
    }

    private readonly Site _site;

    public ContainerListTests(Site site) => _site = site;

    [Theory]
    [InlineData("", "asleep failed fine looping sick")]
    [InlineData("?Status=problems", "failed looping sick")]
    [InlineData("?Status=running", "fine sick")]
    [InlineData("?Status=stopped", "asleep failed")]
    public async Task The_filter_knows_the_problems_and_the_count_leads_to_them(string query, string expected)
    {
        var browser = _site.App.Browser();
        var login = await browser.GetStringAsync("/Account/Login");
        Assert.Equal(HttpStatusCode.Redirect, (await SignIn.PostLocalFormAsync(browser, "/Account/Login", login)).StatusCode);

        var html = await browser.GetStringAsync("/Containers" + query);

        Assert.Equal(expected.Split(' '), new[] { "asleep", "failed", "fine", "looping", "sick" }.Where(n => html.Contains($"aria-label=\"Select {n}\"", StringComparison.Ordinal)));
        Assert.Equal(query != "?Status=problems", html.Contains("3 problems</a>", StringComparison.Ordinal));
    }
}
