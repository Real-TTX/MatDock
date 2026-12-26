using MatDock.Core.Networks;
using Xunit;

namespace MatDock.Tests;

/// <summary>
/// The networks API (apiVersion 14) without Docker: the rules of a new network, the commands it runs (labels, subnet, gateway, internal, disconnect -f) and
/// how it reads <c>docker network inspect</c> (addresses, labels, containers with their IPv4) and the networks of the stopped containers.
/// </summary>
public sealed class NetworkInventoryTests
{
    private const string Inspect = """
        [
          {
            "Name": "bridge", "Id": "f6365043be5a97cc8e282119138ce87e309c284902a4ac6be14b41bf8237fe04", "Scope": "local", "Driver": "bridge",
            "IPAM": {"Driver": "default", "Options": null, "Config": [{"Subnet": "172.17.0.0/16", "Gateway": "172.17.0.1"}]},
            "Internal": false, "Labels": {}, "Containers": {}
          },
          {
            "Name": "media", "Id": "a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1", "Scope": "local", "Driver": "bridge",
            "IPAM": {"Driver": "default", "Options": {}, "Config": [{"Subnet": "fd00::/64"}, {"Subnet": "10.253.250.0/24", "Gateway": "10.253.250.1"}]},
            "Internal": true,
            "Labels": {"matdock.managedBy": "matos", "matdock.description": "Media apps"},
            "Containers": {
              "c2c2": {"Name": "matos-jellyfin-web", "EndpointID": "e1", "MacAddress": "02:42:0a:fd:fa:03", "IPv4Address": "10.253.250.3/24", "IPv6Address": ""},
              "c1c1": {"Name": "matos-arr-app", "EndpointID": "e2", "MacAddress": "02:42:0a:fd:fa:02", "IPv4Address": "10.253.250.2/24", "IPv6Address": ""}
            }
          },
          {
            "Name": "shop_default", "Id": "b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2", "Scope": "local", "Driver": "bridge",
            "IPAM": {"Driver": "default", "Options": null, "Config": null},
            "Internal": false,
            "Labels": {"com.docker.compose.network": "default", "com.docker.compose.project": "shop"},
            "Containers": {}
          }
        ]
        """;

    // ---------------------------------------------------------------- the rules of a new network

    [Theory]
    [InlineData("media")]
    [InlineData("matos-only-jellyfin")]
    [InlineData("a_b.c-1")]
    [InlineData("0net")]
    public void A_new_name_is_lowercase_letters_digits_and_dash_underscore_dot(string name)
        => Assert.True(NetworkCommands.IsValidNewName(name));

    [Theory]
    [InlineData("")]
    [InlineData("Media")]
    [InlineData("-media")]
    [InlineData(".media")]
    [InlineData("me dia")]
    [InlineData("media;rm")]
    [InlineData("media/x")]
    [InlineData("media\n")]
    public void A_new_name_with_anything_else_is_refused(string name)
        => Assert.False(NetworkCommands.IsValidNewName(name));

    [Fact]
    public void A_new_name_is_at_most_63_characters()
    {
        Assert.True(NetworkCommands.IsValidNewName(new string('a', 63)));
        Assert.False(NetworkCommands.IsValidNewName(new string('a', 64)));
    }

    [Fact]
    public void A_good_request_has_no_problem()
    {
        Assert.Null(NetworkInventory.Problem(new NetworkRequest("media", "matos", "Media apps", "10.253.250.0/24", "10.253.250.1", true)));
        Assert.Null(NetworkInventory.Problem(new NetworkRequest("media", "matos", null, null, null, false)));
    }

    [Theory]
    [InlineData(null, "matos", null, null, "name of the network is missing")]
    [InlineData("Media", "matos", null, null, "lowercase letters")]
    [InlineData("media", null, null, null, "managedBy is missing")]
    [InlineData("media", "  ", null, null, "managedBy is missing")]
    [InlineData("media", "mat os", null, null, "managedBy is letters")]
    [InlineData("media", "matos", "10.253.250.0", null, "not an IPv4 network")]
    [InlineData("media", "matos", "10.253.250.5/24", null, "not an IPv4 network")]
    [InlineData("media", "matos", "fd00::/64", null, "not an IPv4 network")]
    [InlineData("media", "matos", "10.253.250.0/24", "10.253.251.1", "inside the subnet")]
    [InlineData("media", "matos", null, "10.253.250.1", "needs a subnet")]
    [InlineData("media", "matos", "10.253.250.0/24", "nonsense", "inside the subnet")]
    public void A_bad_request_says_why(string? name, string? managedBy, string? subnet, string? gateway, string reason)
    {
        var problem = NetworkInventory.Problem(new NetworkRequest(name, managedBy, null, subnet, gateway, false));
        Assert.NotNull(problem);
        Assert.Contains(reason, problem);
    }

    [Fact]
    public void A_description_is_one_line_of_at_most_200_characters()
    {
        Assert.Null(NetworkInventory.Problem(new NetworkRequest("media", "matos", new string('x', 200), null, null, false)));
        Assert.Contains("one line", NetworkInventory.Problem(new NetworkRequest("media", "matos", new string('x', 201), null, null, false)));
        Assert.Contains("one line", NetworkInventory.Problem(new NetworkRequest("media", "matos", "two\nlines", null, null, false)));
    }

    // ---------------------------------------------------------------- the commands

    [Fact]
    public void A_bridge_network_is_made_with_its_labels_subnet_gateway_and_internal()
    {
        var command = NetworkCommands.CreateBridge("media", true, new NetworkIpam("10.253.250.0/24", "10.253.250.1", null, false, null, null),
            [(NetworkCommands.ManagedByLabel, "matos"), (NetworkCommands.DescriptionLabel, "Media's apps")]);
        Assert.EndsWith(
            "docker network create --driver bridge --internal --subnet '10.253.250.0/24' --gateway '10.253.250.1' --label 'matdock.managedBy=matos' --label 'matdock.description=Media'\\''s apps' 'media'",
            command);
    }

    [Fact]
    public void A_bridge_network_without_addresses_lets_Docker_pick_them()
    {
        var command = NetworkCommands.CreateBridge("media", false, null, [(NetworkCommands.ManagedByLabel, "matos")], "sudo -n docker");
        Assert.EndsWith("sudo -n docker network create --driver bridge --label 'matdock.managedBy=matos' 'media'", command);
        Assert.DoesNotContain("--internal", command);
        Assert.DoesNotContain("--subnet", command);
    }

    [Fact]
    public void A_bridge_network_refuses_a_bad_name_bad_addresses_or_a_bad_label()
    {
        Assert.Throws<ArgumentException>(() => NetworkCommands.CreateBridge("$(evil)", false, null, []));
        Assert.Throws<ArgumentException>(() => NetworkCommands.CreateBridge("media", false, new NetworkIpam("10.0.0.0/24", "10.1.0.1", null, false, null, null), []));
        Assert.Throws<ArgumentException>(() => NetworkCommands.CreateBridge("media", false, null, [("bad key; rm", "x")]));
    }

    [Fact]
    public void Every_network_is_inspected_at_once_and_the_containers_say_their_networks()
    {
        Assert.Contains("ids=$(docker network ls -q --no-trunc) || exit 1; if [ -z \"$ids\" ]; then echo '[]'; else docker network inspect $ids; fi",
            NetworkCommands.InspectAll());
        Assert.Contains("docker ps -a --no-trunc --format '{{.Names}}\\t{{.Networks}}\\t{{.Label \"matdock.helper\"}}'", NetworkCommands.ContainerNetworks());
        Assert.Contains("docker container inspect 'web' --format '{{.Name}}{{range $k, $v := .NetworkSettings.Networks}} {{$k}}{{end}}'",
            NetworkCommands.ContainerNetworksOf("web"));
        Assert.Throws<ArgumentException>(() => NetworkCommands.ContainerNetworksOf("a b"));
    }

    [Fact]
    public void Disconnect_with_force_adds_f()
    {
        Assert.Contains("docker network disconnect -f 'media' 'web'", NetworkCommands.Disconnect("media", "web", force: true));
        Assert.Contains("docker network disconnect 'media' 'web'", NetworkCommands.Disconnect("media", "web", force: false));
    }

    // ---------------------------------------------------------------- reading

    [Fact]
    public void Inspect_is_read_with_addresses_labels_and_containers_with_their_ipv4()
    {
        var networks = NetworkInventory.ParseInspect(Inspect);
        Assert.Equal(["bridge", "media", "shop_default"], networks.Select(n => n.Name));

        var bridge = networks[0];
        Assert.True(bridge.BuiltIn);
        Assert.Equal("172.17.0.0/16", bridge.Subnet);
        Assert.Equal("172.17.0.1", bridge.Gateway);
        Assert.False(bridge.InUse);

        var media = networks[1];
        Assert.False(media.BuiltIn);
        Assert.True(media.Internal);
        Assert.Equal("bridge", media.Driver);
        Assert.Equal("local", media.Scope);
        Assert.Equal("10.253.250.0/24", media.Subnet); // the IPv4 one before the IPv6 one
        Assert.Equal("10.253.250.1", media.Gateway);
        Assert.Equal("matos", media.ManagedBy);
        Assert.Equal("Media apps", media.Description);
        Assert.Null(media.ComposeProject);
        Assert.Equal(2, media.Containers.Count);
        Assert.Contains(new NetworkMember("matos-jellyfin-web", "10.253.250.3"), media.Containers);
        Assert.Contains(new NetworkMember("matos-arr-app", "10.253.250.2"), media.Containers);

        var shop = networks[2];
        Assert.Equal("shop", shop.ComposeProject);
        Assert.Null(shop.ManagedBy);
        Assert.Null(shop.Subnet);
        Assert.Null(shop.Gateway);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("{}")]
    public void Nothing_readable_is_no_networks(string json)
        => Assert.Empty(NetworkInventory.ParseInspect(json));

    [Theory]
    [InlineData("Error response from daemon: network 9f9f not found")]
    [InlineData("Error: No such network: 9f9f")]
    [InlineData("Error: No such network: 9f9f\nError response from daemon: network 8e8e not found\n")]
    public void A_network_gone_between_ls_and_inspect_leaves_the_others_usable(string error)
    {
        Assert.True(NetworkInventory.InspectUsable(Inspect, error));
        Assert.True(NetworkInventory.InspectUsable("[]", error));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("", "Error: No such network: 9f9f")]
    [InlineData("not json", "Error: No such network: 9f9f")]
    [InlineData("{}", "Error: No such network: 9f9f")]
    [InlineData(Inspect, "")]
    [InlineData(Inspect, "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?")]
    [InlineData(Inspect, "Error: No such network: 9f9f\npermission denied while trying to connect to the Docker daemon socket")]
    public void Any_other_failure_of_inspect_is_an_error(string stdOut, string error)
        => Assert.False(NetworkInventory.InspectUsable(stdOut, error));

    [Fact]
    public void The_stopped_containers_are_added_without_an_address()
    {
        var members = NetworkInventory.ParseMembers("matos-arr-app\tmedia\nmatos-old-web\tmedia,shop_default\r\nlonely\t\n{\"json\":\"line\"}\n");
        Assert.Equal(["matos-arr-app", "matos-old-web"], members["media"]);
        Assert.Equal(["matos-old-web"], members["shop_default"]);

        var networks = NetworkInventory.Merge(NetworkInventory.ParseInspect(Inspect), members);
        var media = networks.Single(n => n.Name == "media");
        Assert.Equal(["matos-arr-app", "matos-jellyfin-web", "matos-old-web"], media.Containers.Select(c => c.Name));
        Assert.Equal("10.253.250.2", media.Containers[0].Ipv4);
        Assert.Null(media.Containers[2].Ipv4);

        var shop = networks.Single(n => n.Name == "shop_default");
        Assert.True(shop.InUse); // a stopped container keeps the network in use
        Assert.Equal(new NetworkMember("matos-old-web", null), Assert.Single(shop.Containers));
    }

    [Fact]
    public void A_container_says_its_name_and_networks()
    {
        var (dev, devNetworks) = NetworkInventory.ParseContainerNetworks("/matos-dev matos-dev_default matos\n", "x");
        Assert.Equal("matos-dev", dev);
        Assert.Equal(["matos-dev_default", "matos"], devNetworks);
        var (name, networks) = NetworkInventory.ParseContainerNetworks("/lonely\n", "lonely");
        Assert.Equal("lonely", name);
        Assert.Empty(networks);
        Assert.Equal("asked", NetworkInventory.ParseContainerNetworks("", "asked").Name);
    }
}
