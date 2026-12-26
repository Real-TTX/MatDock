using MatDock.Core.Apps;
using MatDock.Core.Containers;
using MatDock.Core.Stacks;
using MatDock.Web.Api;
using Xunit;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace MatDock.Tests;

/// <summary>What the YAML reader does with files nobody writes by mistake, and that what MatDock writes reads back as it was.</summary>
public class ComposeYamlTests
{
    private const string Head = "services:\n  web:\n    image: nginx:1\n    volumes: [./data:/data]\n";

    // GHSA-r5w3-c3gf-w53h: with YamlDotNet before 18.1.2 this ends the whole process, not only the test.
    [Theory]
    [InlineData("x-a:\n  ? &a [*a]\n  : 1\n")]
    [InlineData("x-a:\n  ? &a {b: *a}\n  : 1\n")]
    [InlineData("x-a: &a\n  ? *a\n  : 1\n")]
    public void A_key_that_holds_itself_does_not_end_the_process(string extra)
    {
        var yaml = Head + extra;

        Assert.Null(ComposeCheck.Problem(yaml));
        Assert.Null(StacksApi.ValidateComposeYaml(yaml));
        Assert.DoesNotContain(ComposeLint.Check(yaml), f => f.Severity == LintSeverity.Error);
        Assert.NotNull(ComposeVolumes.Read(yaml));
        Assert.Equal("nginx:1", ImageOverrides.ComposeImages(yaml)["web"]);
        Assert.Equal(yaml.Replace("./data:", "/srv/app/data:"), ComposeRelocate.Absolutize(yaml, "/srv/app").Yaml);
        Assert.Null(AppMetadataParser.FromCompose(yaml));
    }

    [Theory]
    [InlineData("[", "]", "1")]
    [InlineData("{a: ", "}", "1")]
    [InlineData("[", "", "")]
    public void Too_deep_a_file_is_an_error_in_the_file(string open, string close, string inner)
    {
        const int depth = 20_000;
        var yaml = Head + "x-a: " + string.Concat(Enumerable.Repeat(open, depth)) + inner + string.Concat(Enumerable.Repeat(close, depth)) + "\n";

        Assert.Throws<YamlException>(() => ComposeYaml.Load(yaml));
        Assert.Equal("YAML error in line 5: The file is nested too deeply.", ComposeCheck.Problem(yaml));
        Assert.Contains("nested too deeply", StacksApi.ValidateComposeYaml(yaml));
        var finding = Assert.Single(ComposeLint.Check(yaml));
        Assert.Equal(("YAML_SYNTAX", 5), (finding.Code, finding.Line));
        Assert.Null(ComposeLint.ApplyFix(yaml, "restart:web"));
        Assert.Null(ComposeVolumes.Read(yaml));
        Assert.False(ImageOverrides.TryComposeImages(yaml, out _));
        Assert.Equal((yaml, 0), ComposeRelocate.Absolutize(yaml, "/srv/app"));
        Assert.Null(AppMetadataParser.FromCompose(yaml));
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Only_the_paths_change_in_a_file_with_anchors_and_merges(string newline)
    {
        var yaml = """
            # head
            x-common: &common
              restart: always   # keep
            services:
              a:
                <<: *common
                image: a:1
                env_file: app.env
                volumes: &v
                  - ./data:/data # why
                  - '../o x:/o'
                  - "./dä 😀:/d"
                command: |
                  echo ./not-a-path

                  echo b
              b:
                <<: [*common, {tty: true}]
                build: .

            """.ReplaceLineEndings(newline);
        var expected = yaml.Replace(" app.env", " /srv/app/app.env").Replace("- ./data:", "- /srv/app/data:").Replace("'../o x:", "'/srv/o x:")
            .Replace("\"./dä 😀:", "\"/srv/app/dä 😀:").Replace("build: .", "build: /srv/app");

        Assert.Equal((expected, 5), ComposeRelocate.Absolutize(yaml, "/srv/app"));
        Assert.Equal((expected, 0), ComposeRelocate.Absolutize(expected, "/srv/app"));
        Assert.Equal(yaml.Replace("    <<: [", "    restart: unless-stopped" + newline + "    <<: ["), ComposeLint.ApplyFix(yaml, "restart:b"));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("true")]
    [InlineData("1_000")]
    [InlineData("0x1F")]
    [InlineData("012")]
    [InlineData("22:22")]
    [InlineData("\tlead")]
    [InlineData("trail\t")]
    [InlineData(" both ")]
    [InlineData("a: b # c")]
    [InlineData("it's \"q\"")]
    [InlineData("two\nlines\n")]
    [InlineData("<<")]
    [InlineData("*a")]
    [InlineData("dä 😀")]
    public void What_a_container_has_is_what_its_compose_file_says(string value)
    {
        var yaml = ComposeFromContainer.Render(new ContainerRunSpec { Image = "nginx:1", Env = ["A=" + value], Command = [value], Labels = ["l=" + value] }, "web").Yaml;

        var web = ComposeYaml.Load(yaml).Documents[0].RootNode["services"]["web"];
        foreach (var node in new[] { web["environment"]["A"], web["command"][0], web["labels"]["l"] })
        {
            var scalar = Assert.IsType<YamlScalarNode>(node);
            Assert.Equal(value, scalar.Value);
            Assert.False(value is "null" or "~" && scalar.Style == ScalarStyle.Plain, "compose would read no value");
        }
    }

    [Fact]
    public void Metadata_keeps_a_name_that_looks_like_nothing()
    {
        var meta = AppMetadataParser.FromCompose(Head + "x-matdock:\n  name: \"null\"\n  icon: \"\\tx\"\n  category: '~'\n");

        Assert.Equal(("null", "\tx", "~"), (meta?.Name, meta?.Icon, meta?.Category));
    }
}
