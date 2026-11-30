using System.Text.Json;
using MatDock.Core.Entities;
using MatDock.Core.Updates;
using MatDock.Web.Api;
using Xunit;

namespace MatDock.Tests;

/// <summary>The update overview as the API answers it (apiVersion 12): every image the last look compared, with its digests and why it could not be compared.</summary>
public class UpdateOverviewViewTests
{
    [Fact]
    public void A_row_names_its_images_with_their_notes()
    {
        var env = new DockerEnvironment { Name = "local" };
        var row = new UpdateOverviewRow(null, env, "matos-matdrive", EffectiveUpdatePolicy.Default,
            new StackUpdatePlan([new PlannedUpdate("web", "ghcr.io/real-ttx/matdrive:latest", "sha256:4f1c2a9e0b1d", PlannedKind.Digest)], null),
            new DateTime(2026, 11, 30, 11, 58, 0, DateTimeKind.Utc), [],
            Images:
            [
                new ImageUpdateStatus("web", "ghcr.io/real-ttx/matdrive:latest", "sha256:0123456789abcdef0123", "sha256:4f1c2a9e0b1d22334455", true, null),
                new ImageUpdateStatus("db", "postgres:17", "sha256:aaaa", null, false, "The registry asks to wait: too many requests (a rate limit). The next look tries again."),
            ]);

        var json = JsonSerializer.SerializeToElement(UpdateOverview.View(row), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var images = json.GetProperty("images");

        Assert.Equal(2, images.GetArrayLength());
        Assert.Equal("sha256:0123456789ab", images[0].GetProperty("localDigest").GetString());
        Assert.Equal("sha256:4f1c2a9e0b1d", images[0].GetProperty("registryDigest").GetString());
        Assert.True(images[0].GetProperty("updateAvailable").GetBoolean());
        Assert.Contains("too many requests", images[1].GetProperty("note").GetString());
        Assert.Equal(JsonValueKind.Null, images[1].GetProperty("registryDigest").ValueKind);
    }

    [Fact]
    public void A_row_that_was_never_looked_at_has_no_images()
    {
        var row = new UpdateOverviewRow(null, new DockerEnvironment { Name = "local" }, "x", EffectiveUpdatePolicy.Default, null, null, []);
        var json = JsonSerializer.SerializeToElement(UpdateOverview.View(row), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(JsonValueKind.Null, json.GetProperty("images").ValueKind);
    }
}
