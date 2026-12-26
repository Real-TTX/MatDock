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

    // GHSA-r5w3-c3gf-w53h: with YamlDotNet before 18.1.2 the first three end the whole process, not only the test. Compose refuses all of these too.
    [Theory]
    [InlineData("x-a:\n  ? &a [*a]\n  : 1\n", 6, "cannot be a key")]
    [InlineData("x-a:\n  ? &a {b: *a}\n  : 1\n", 6, "cannot be a key")]
    [InlineData("x-a: &a\n  ? *a\n  : 1\n", 6, "stands inside")]
    [InlineData("x-a: &a\n  b: [*a]\n", 6, "stands inside")]
    [InlineData("x-a: &a [1]\nx-b:\n  *a : 1\n", 7, "cannot be a key")]
    [InlineData("x-a: {{ name }}\n", 5, "cannot be a key")]
    [InlineData("x-a: *b\nx-b: &b 1\n", 5, "'b' is not defined above")]
    [InlineData("  b:\n    image: a\n    ports: [\"80:80\"\n    restart: always\n", 7, "The '[' has no end")]
    [InlineData("  b:\n    image: a\n    ports: [\n  c:\n    image: a\n", 7, "The '[' has no end")]
    [InlineData("  b:\n    image: a\n    environment: {A: 1\n    restart: always\n", 7, "The '{' has no end")]
    [InlineData("x-a: !![b]\n", 5, "cannot be read")]
    [InlineData("x-a: &a 1\nx-b: *a *a\n", 6, "cannot be read")]
    [InlineData("x-a: [a, !![b] , c]\n", 5, "cannot be read")]
    [InlineData("x-a: \"\\uD800\\uD83D\"\n", 5, "cannot be read")]
    public void What_compose_refuses_is_an_error_in_its_line(string extra, int line, string reason)
        => AssertRefused(Head + extra, line, reason);

    [Fact]
    public void Long_names_and_tags_are_refused()
    {
        AssertRefused($"{Head}x-a:\n  ? {new string('k', 1_025)}\n  : 1\n", 6, "key is too long");
        AssertRefused($"%TAG ! tag:{new string('t', 300)}\n---\n{Head}x-a: !a 1\n", 7, "tag is too long");
        Assert.NotNull(ComposeYaml.Load(Head + "x-a: !reset null\nx-b: !override {a: !!str 1}\n"));
    }

    [Theory]
    [InlineData("80:80\n", null)]
    [InlineData("0.0.0.1:80:80\n80:80", 7)]
    [InlineData("80:80\n0.0.0.1:80:80", 7)]
    [InlineData("0.0.0.1:80:80\n0.0.0.2:80:80", null)]
    [InlineData("0.0.0.1:80:80\n0.0.0.2:80:80\n0.0.0.2:80:80", 8)]
    public void A_port_is_taken_by_the_first_use_before_it(string ports, int? line)
    {
        var yaml = "services:\n  web:\n    image: nginx:1\n    restart: always\n    ports:\n" + string.Concat(ports.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => $"      - {p}\n"));

        Assert.Equal(line, ComposeLint.Check(yaml).SingleOrDefault(f => f.Code == "DUPLICATE_HOST_PORT")?.Line);
    }

    // The time went with the square of the file.
    [Fact]
    public void A_large_file_is_checked_in_a_few_seconds()
    {
        string List(int count, Func<int, string> item) => string.Join(",", Enumerable.Range(0, count).Select(item));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(60_000, ComposeLint.Check($"{Head}volumes: {{{List(60_000, i => "v" + i)}}}\n").Count(f => f.Code == "UNUSED_VOLUME"));
        Assert.Equal(60_000, ComposeLint.Check($"{Head}networks: {{{List(60_000, i => "n" + i)}}}\n").Count(f => f.Code == "UNUSED_NETWORK"));
        Assert.DoesNotContain(ComposeLint.Check($"{Head}    ports: [{List(50_000, i => $"1.{i >> 16}.{i >> 8 & 255}.{i & 255}:1:1")}]\n"), f => f.Code == "DUPLICATE_HOST_PORT");
        Assert.Equal(100_000, ComposeRelocate.Absolutize($"services: {{web: {{volumes: [{List(100_000, _ => "./a:/")}]}}}}\n", "/srv").Changed);
        Assert.NotEmpty(ComposeLint.Check($"{Head}x-a: |\n  ${{{new string('a', 500_000)}\n", []));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"took {watch.Elapsed}");
    }

    [Fact]
    public void A_part_that_several_services_share_is_changed_once()
    {
        const string yaml = "x-v: &v [./data:/data, '../b:/b']\nservices:\n  a:\n    volumes: *v\n    env_file: &env app.env\n  b:\n    volumes: *v\n    env_file: *env\n  c:\n    volumes:\n      - &w ./w:/w\n      - !!str \"./x:/x\"\n      - *w\n";
        const string expected = "x-v: &v [/srv/app/data:/data, '/srv/b:/b']\nservices:\n  a:\n    volumes: *v\n    env_file: &env /srv/app/app.env\n  b:\n    volumes: *v\n    env_file: *env\n  c:\n    volumes:\n      - &w /srv/app/w:/w\n      - !!str \"/srv/app/x:/x\"\n      - *w\n";

        Assert.Equal((expected, 5), ComposeRelocate.Absolutize(yaml, "/srv/app"));
    }

    [Fact]
    public void A_path_that_comes_with_a_merge_is_changed_too()
    {
        const string yaml = "x-a: &a\n  volumes: [./data:/data]\n  env_file: a.env\nx-b: &b {build: {context: ./app}, env_file: b.env}\nservices:\n  a:\n    <<: [*a, *b]\n  b:\n    <<: *b\n    env_file: own.env\n";

        Assert.Equal((yaml.Replace("./data", "/srv/data").Replace("a.env", "/srv/a.env").Replace("./app", "/srv/app").Replace("own.env", "/srv/own.env"), 4), ComposeRelocate.Absolutize(yaml, "/srv"));
    }

    [Fact]
    public void A_path_with_a_backslash_stays_one_and_only_changes_are_counted()
    {
        Assert.Equal(("services: {a: {volumes: [\"/srv/a b\\\\c:/d\"]}}\n", 1), ComposeRelocate.Absolutize("services: {a: {volumes: [./a b\\c:/d]}}\n", "/srv"));

        const string twoLines = "services:\n  a:\n    volumes:\n      - &v\n        ./data:/data\n";
        Assert.Equal((twoLines, 0), ComposeRelocate.Absolutize(twoLines, "/srv"));
    }

    // Each of these kept a core busy for seconds up to hours: the work doubled with every line.
    [Fact]
    public void A_few_lines_that_stand_for_billions_of_nodes_are_refused_at_once()
    {
        var lists = Head + "x-0: &b0 [a, a]\n" + string.Concat(Enumerable.Range(1, 40).Select(i => $"x-{i}: &b{i} [*b{i - 1}, *b{i - 1}]\n"));
        var merges = Head + "x-0: &b0 {a: 1}\n"
            + string.Concat(Enumerable.Range(1, 18).Select(i => $"x-{i}: &b{i}\n  <<: [{string.Join(", ", Enumerable.Repeat($"*b{i - 1}", 9))}]\n"));
        var text = Head + $"x-0: &b0 {new string('a', 1_000_000)}\nx-1: [{string.Join(", ", Enumerable.Repeat("*b0", 10_000))}]\n";
        var watch = System.Diagnostics.Stopwatch.StartNew();

        AssertRefused(lists + "x-k:\n  ? *b40\n  : 1\n", null, "too large");
        AssertRefused(lists + "x-matdock: *b40\n", null, "too large");
        AssertRefused(merges + "  c:\n    <<: *b18\n", null, "too large");
        AssertRefused(text, 6, "too large");
        AssertRefused(Head + $"x-0: &b0 \"{string.Concat(Enumerable.Repeat("a\\n", 49))}\"\nx-matdock: {{name: a, x: [{string.Join(", ", Enumerable.Repeat("*b0", 60_000))}]}}\n", 6, "too large");

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }

    [Theory]
    [InlineData("[")]
    [InlineData("{a: ")]
    [InlineData("- ")]
    public void A_sidecar_file_that_only_opens_is_refused_at_once(string open)
    {
        var yaml = string.Concat(Enumerable.Repeat(open, 100_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Null(AppMetadataParser.FromSidecar(yaml, "matdock.yml"));
        Assert.Null(AppMetadataParser.FromSidecar("name: a\nactions: " + yaml, "matdock.yml"));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Shared_parts_of_a_large_file_are_read()
    {
        var yaml = "x-name: &name LOG\nx-common: &common\n  restart: always\n  volumes: &v [./data:/data]\n  environment: &env {*name : info, TZ: UTC}\nservices:\n"
            + string.Concat(Enumerable.Range(0, 2_000).Select(i => $"  s{i}:\n    <<: *common\n    image: a:{i}\n    environment:\n      <<: *env\n      *name : debug\n"));

        Assert.Null(ComposeCheck.Problem(yaml));
        Assert.Equal(2_000, ImageOverrides.ComposeImages(yaml).Count);
        Assert.Equal("debug", ((YamlScalarNode)ComposeYaml.Load(yaml).Documents[0].RootNode["services"]["s7"]["environment"]["LOG"]).Value);
        Assert.NotNull(ComposeVolumes.Read(yaml));
        Assert.Equal("a", AppMetadataParser.FromSidecar("name: &n a\ncategory: *n\n", "matdock.yml")?.Category);
    }

    [Fact]
    public void An_anchor_that_is_used_again_stands_for_the_last_one_above()
    {
        var root = ComposeYaml.Load("a: &x 1\nb: *x\nc: &x [&x 2, *x]\nd: *x\n--- \ne: &x 3\nf: *x\n");

        Assert.Equal(["1", "2"], new[] { root.Documents[0].RootNode["b"], root.Documents[0].RootNode["d"] }.Select(n => ((YamlScalarNode)n).Value));
        Assert.Equal("3", ((YamlScalarNode)root.Documents[1].RootNode["f"]).Value);
        Assert.Throws<YamlException>(() => ComposeYaml.Load("a: &x 1\n---\nb: *x\n"));
    }

    private static void AssertRefused(string yaml, int? line, string reason)
    {
        var error = Assert.Throws<YamlException>(() => ComposeYaml.Load(yaml));
        Assert.Contains(reason, error.Message);
        Assert.Equal(line ?? error.Start.Line, error.Start.Line);
        Assert.Equal($"YAML error in line {error.Start.Line}: {error.Message}", ComposeCheck.Problem(yaml));
        Assert.Contains(reason, StacksApi.ValidateComposeYaml(yaml));
        var finding = Assert.Single(ComposeLint.Check(yaml));
        Assert.Equal(("YAML_SYNTAX", (int)error.Start.Line), (finding.Code, finding.Line));
        Assert.Null(ComposeLint.ApplyFix(yaml, "restart:web"));
        Assert.Null(ComposeVolumes.Read(yaml));
        Assert.False(ImageOverrides.TryComposeImages(yaml, out _));
        Assert.Equal((yaml, 0), ComposeRelocate.Absolutize(yaml, "/srv/app"));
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
