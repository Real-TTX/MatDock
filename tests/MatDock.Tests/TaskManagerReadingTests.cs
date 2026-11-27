using MatDock.Core.Containers;
using MatDock.Core.Docker;
using Xunit;

namespace MatDock.Tests;

/// <summary>What the Task Manager of MatOS reads from MatDock: the network and disk I/O of a container, the uptime of the host.</summary>
public class TaskManagerReadingTests
{
    [Theory]
    [InlineData("1.2kB / 3.4MB", 1200L, 3400000L)]
    [InlineData("0B / 4.1MB", 0L, 4100000L)]
    [InlineData("12.5MiB / 1GiB", 13107200L, 1073741824L)]
    [InlineData("  7GB/ 0B ", 7000000000L, 0L)]
    public void PairBytes_reads_both_sides(string pair, long first, long second)
        => Assert.Equal((first, second), MemoryText.PairBytes(pair));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--")]
    [InlineData("-- / --")]
    public void PairBytes_is_null_where_nothing_is_a_size(string? pair)
        => Assert.Equal((null, null), MemoryText.PairBytes(pair));

    [Fact]
    public void ApplyStats_merges_network_and_block_io()
    {
        var containers = ContainerService.ParseContainers("{\"ID\":\"abc123\",\"Names\":\"web-1\",\"Image\":\"nginx\",\"State\":\"running\",\"Status\":\"Up\",\"Labels\":\"\"}").ToList();

        ContainerService.ApplyStats(containers,
            "{\"ID\":\"abc123\",\"CPUPerc\":\"80.0%\",\"MemPerc\":\"1%\",\"MemUsage\":\"10MiB / 1GiB\",\"NetIO\":\"1.5MB / 300kB\",\"BlockIO\":\"2GB / 0B\"}\nNCPU=8");

        var c = containers.Single();
        Assert.Equal(1500000L, c.NetRxBytes);
        Assert.Equal(300000L, c.NetTxBytes);
        Assert.Equal(2000000000L, c.BlockReadBytes);
        Assert.Equal(0L, c.BlockWriteBytes);
        Assert.Equal(10, c.CpuOfHost);
    }

    [Fact]
    public void ApplyStats_without_io_leaves_it_unknown()
    {
        var containers = ContainerService.ParseContainers("{\"ID\":\"abc123\",\"Names\":\"web-1\",\"Image\":\"nginx\",\"State\":\"running\",\"Status\":\"Up\",\"Labels\":\"\"}").ToList();

        ContainerService.ApplyStats(containers, "{\"ID\":\"abc123\",\"CPUPerc\":\"1%\",\"MemPerc\":\"1%\",\"MemUsage\":\"10MiB / 1GiB\"}");

        Assert.Null(containers.Single().NetRxBytes);
        Assert.Null(containers.Single().BlockWriteBytes);
    }

    [Fact]
    public void Parse_reads_the_uptime_of_the_host()
    {
        Assert.Equal(356_521L, HostStats.Parse("CORES=4\nUPTIME=356521.84\n").UptimeSeconds);
        Assert.Null(HostStats.Parse("CORES=4\nUPTIME=\n").UptimeSeconds);
    }

    [Fact]
    public void The_commands_ask_for_the_uptime()
    {
        Assert.Contains("UPTIME=$(cut -d' ' -f1 /proc/uptime", HostStats.BuildCommand("docker"));
        Assert.Contains("/proc/uptime", HostStats.BuildCommandInContainer("docker", "alpine"));
    }
}
