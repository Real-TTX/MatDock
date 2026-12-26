using MatDock.Core.Stacks;
using Xunit;

namespace MatDock.Tests;

/// <summary>Which volumes of a compose file are the stack's alone (another stack name gives others) and which every stack with the file would share.</summary>
public class ComposeVolumesTests
{
    [Theory]
    [InlineData("db:")]
    [InlineData("db: {}")]
    [InlineData("db: {driver: local, labels: {a: b}, x-note: hi}")]
    [InlineData("db: {external: false}")]
    [InlineData("db: {driver_opts: {type: tmpfs}}")]
    public void Made_by_compose(string volume)
    {
        var volumes = ComposeVolumes.Read($"volumes:\n  {volume}\n")!;
        Assert.Equal(["db"], volumes.Own);
        Assert.Empty(volumes.Shared);
    }

    [Theory]
    [InlineData("db: {name: shop_db}")]
    [InlineData("db: {name: \"$VOLUME\"}")]
    [InlineData("db: {external: true}")]
    [InlineData("db: {external: {name: shop_db}}")]
    [InlineData("db: {external: \"$SHARED\"}")]
    [InlineData("db: {driver_opts: {type: cifs, device: //nas/shop}}")]
    [InlineData("db: {driver: local-persist, driver_opts: {mountpoint: /srv/shop}}")]
    [InlineData("db: {driver: rclone}")]
    [InlineData("db: {driver: \"$DRIVER\"}")]
    [InlineData("db: {something_new: 1}")]
    [InlineData("db: other")]
    public void Shared_or_not_known(string volume)
    {
        var volumes = ComposeVolumes.Read($"volumes:\n  {volume}\n")!;
        Assert.Empty(volumes.Own);
        Assert.Equal(["db"], volumes.Shared);
    }

    [Theory]
    [InlineData("volumes: [a")]
    [InlineData("- a")]
    [InlineData("")]
    [InlineData("include: [other.yml]\nservices: {}")]
    [InlineData("x-base: &base {volumes: {data: {name: shared}}}\n<<: *base\nservices: {}")]
    [InlineData("services: {db: {extends: {file: other.yml, service: db}}}")]
    [InlineData("services: {db: {volumes: ./data}}")]
    [InlineData("services: {db: &db {<<: *db}}")]
    public void A_file_that_does_not_tell(string yaml) => Assert.Null(ComposeVolumes.Read(yaml));

    [Theory]
    [InlineData("/srv/app:/data", "/srv/app")]
    [InlineData("/srv/app:/data:z", "/srv/app")]
    [InlineData("/run/../srv/app:/data", "/run/../srv/app")]
    [InlineData("~/app:/data", "~/app")]
    [InlineData("../app:/data", "../app")]
    [InlineData("./a/../../app:/data", "./a/../../app")]
    [InlineData("C:/app:/data", "C:/app")]
    [InlineData("\"${DATA:-/srv}/app:/data\"", "${DATA:-/srv}/app:/data")]
    [InlineData("{type: bind, source: /srv/app, target: /data}", "/srv/app")]
    [InlineData("{type: bind, source: /srv/app, target: /data, read_only: false}", "/srv/app")]
    public void A_folder_of_the_host_a_service_writes_to(string mount, string folder)
        => Assert.Equal([folder], ComposeVolumes.Read($"services:\n  app:\n    volumes:\n      - {mount}\n")!.Folders);

    [Theory]
    [InlineData("db:/data")]
    [InlineData("/cache")]
    [InlineData("./data:/data")]
    [InlineData("./a/../b:/data")]
    [InlineData("/srv/app:/data:ro")]
    [InlineData("/srv/app:/data:z,ro")]
    [InlineData("\"${DATA:-/srv}:/data:ro\"")]
    [InlineData("/var/run/docker.sock:/var/run/docker.sock")]
    [InlineData("/etc/localtime:/etc/localtime")]
    [InlineData("{type: bind, source: /srv/app, target: /data, read_only: true}")]
    [InlineData("{type: bind, source: ./data, target: /data}")]
    [InlineData("{type: volume, source: db, target: /data}")]
    [InlineData("{type: tmpfs, target: /data}")]
    public void A_mount_that_no_other_stack_writes_to(string mount)
        => Assert.Empty(ComposeVolumes.Read($"services:\n  app:\n    volumes:\n      - {mount}\n")!.Folders);

    [Theory]
    [InlineData("../content", "deploy/compose.yml", false)]
    [InlineData("../../content", "deploy/app/compose.yml", false)]
    [InlineData("../../content", "deploy/compose.yml", true)]
    [InlineData("../content", "compose.yml", true)]
    [InlineData("/srv/app", "deploy/compose.yml", true)]
    public void A_folder_of_the_repository_beside_the_one_of_the_file_is_the_stacks_own(string source, string path, bool outside)
    {
        Assert.Equal(outside ? [source] : [], ComposeVolumes.Read($"services: {{app: {{volumes: [\"{source}:/data\"]}}}}", path)!.Folders);
        Assert.Equal(outside ? [source] : [], ComposeVolumes.Read($"services: {{app: {{volumes: [{{type: bind, source: {source}, target: /data}}]}}}}", path)!.Folders);
    }

    [Fact]
    public void What_the_services_have_from_a_shared_part_counts_too()
    {
        var compose = ComposeVolumes.Read("""
            x-base: &base
              volumes: ["/srv/base:/data"]
            services:
              one: {<<: *base, container_name: shop-one}
              two: {<<: [{restart: always}, *base]}
              own: {<<: *base, volumes: ["db:/data"], volumes_from: [one, "container:other", "container:third:ro"]}
            """)!;

        Assert.Equal(["/srv/base", "/srv/base", "container:other"], compose.Folders);
        Assert.Equal(["shop-one"], compose.ContainerNames);
    }

    [Fact]
    public void A_file_without_volumes_has_none() => Assert.Empty(ComposeVolumes.Read("services: {}")!.Own);
}
