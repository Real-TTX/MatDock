using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using MatDock.Core.Volumes;

namespace MatDock.Tests;

/// <summary>The file manager of MatOS (apiVersion 11): ranges, the listing with times, the commands of a zip, a search and a transfer, the tar that becomes a zip.</summary>
public class VolumeFileManagerTests
{
    private const string Head = "docker";
    private const string Image = "busybox:1.37";

    [Theory]
    [InlineData("bytes=0-99", 1000, 0, 100)]
    [InlineData("bytes=500-", 1000, 500, 500)]
    [InlineData("bytes=900-5000", 1000, 900, 100)]
    [InlineData("bytes=-200", 1000, 800, 200)]
    [InlineData("bytes=-5000", 1000, 0, 1000)]
    [InlineData("BYTES=10-10", 1000, 10, 1)]
    public void A_range_is_the_part_of_the_file_it_names(string header, long size, long offset, long length)
        => Assert.Equal((offset, length), VolumeFileCommands.ParseRange(header, size));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("items=0-1")]
    [InlineData("bytes=0-1,5-9")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=9-3")]
    public void A_range_that_cannot_be_read_serves_the_whole_file(string? header)
        => Assert.Null(VolumeFileCommands.ParseRange(header, 1000));

    [Fact]
    public void A_range_after_the_end_is_not_satisfiable()
    {
        Assert.Equal(0, VolumeFileCommands.ParseRange("bytes=1000-", 1000)!.Value.Length);
        Assert.Equal(0, VolumeFileCommands.ParseRange("bytes=-0", 1000)!.Value.Length);
    }

    [Fact]
    public void The_listing_has_the_time_and_reads_an_older_line_too()
    {
        var entries = VolumeFileService.ParseListing("f\t12\t1764500000\tb file.txt\nd\t0\t1764400000\tphotos\nx\t1\t2\tjunk\nf\t5\told.txt\n");
        Assert.Equal(["photos", "b file.txt", "old.txt"], entries.Select(e => e.Name).ToArray());
        Assert.True(entries[0].IsDirectory);
        Assert.Equal(1764400000, entries[0].Modified);
        var file = entries.Single(e => e.Name == "b file.txt");
        Assert.Equal(12, file.Size);
        Assert.Equal(1764500000, file.Modified);
        Assert.Equal(0, entries.Single(e => e.Name == "old.txt").Modified);
        Assert.DoesNotContain(entries, e => e.Name == "junk");
    }

    [Fact]
    public void A_stat_has_the_time()
    {
        Assert.Equal(new VolumeFileEntry("a", false, 42, 1764500000), VolumeFileService.ParseStat("f 42 1764500000\n", "a"));
        Assert.Equal(new VolumeFileEntry("d", true, 0, 7), VolumeFileService.ParseStat("d 0 7", "d"));
        Assert.Equal(new VolumeFileEntry("old", false, 9, 0), VolumeFileService.ParseStat("f 9", "old"));
    }

    [Fact]
    public void The_listing_takes_size_and_time_from_one_stat()
    {
        var command = VolumeFileCommands.List(Head, Image, "data", "a b");
        Assert.Contains("stat -L -c", command);
        Assert.Contains("'/data/a b'", command);
    }

    [Fact]
    public void A_part_of_a_file_seeks_by_block_and_is_guarded()
    {
        var command = VolumeFileCommands.ReadRange(Head, Image, FileTarget.ForVolume("media"), "films/a'b.mp4", 70000, 1024);
        Assert.StartsWith(VolumeCommands.PathPrefix + "docker run --rm --label matdock.helper=1 -v 'media':/data:ro", command);
        Assert.Contains("dd if=", command);
        Assert.Contains("in_root", command);
        Assert.EndsWith(" sh '/data/films/a'\\''b.mp4' 70000 1024", command);
    }

    [Fact]
    public void An_appended_part_is_written_never_through_a_link()
    {
        var command = VolumeFileCommands.Append(Head, Image, FileTarget.ForVolume("v"), "up/big.iso");
        Assert.Contains("docker run --rm --label matdock.helper=1 -i -v 'v':/data ", command);
        Assert.Contains("[ -L \"$1\" ] && { echo OUTSIDE", command);
        Assert.Contains("cat >> \"$1\"", command);
    }

    [Fact]
    public void A_zip_names_each_entry_below_its_folder()
    {
        var command = VolumeFileCommands.Archive(Head, Image, "v", "docs", ["a.txt", "-rf x"]);
        Assert.Contains("-v 'v':/data:ro", command);
        Assert.Contains("tar -cf - \"$@\"", command);
        Assert.EndsWith(" sh '/data/docs' './a.txt' './-rf x'", command);
    }

    [Theory]
    [InlineData("holiday*", "holiday")]
    [InlineData(" [a]?b\\ ", "ab")]
    [InlineData("Ünïcode name", "Ünïcode name")]
    public void A_search_takes_its_words_without_the_signs_of_a_pattern(string query, string text)
        => Assert.Equal(text, VolumeFileCommands.SearchText(query));

    [Fact]
    public void A_search_passes_its_words_as_an_argument()
    {
        var command = VolumeFileCommands.Search(Head, Image, "v", "", "it's");
        Assert.Contains("-iname \"*$2*\"", command);
        Assert.Contains("head -n " + (VolumeFileCommands.MaxSearchResults + 1), command);
        Assert.EndsWith(" sh '/data' 'it'\\''s'", command);
    }

    [Fact]
    public void A_copy_mounts_its_source_read_only_and_a_move_does_not()
    {
        var copy = VolumeFileCommands.Transfer(Head, Image, "a", "x/y", "b", "z", move: false);
        Assert.Contains("-v 'a':/src:ro -v 'b':/dst ", copy);
        Assert.EndsWith(" sh '/src/x/y' '/dst/z' copy", copy);
        Assert.Contains("EXISTS", copy);
        Assert.Contains("grep -qv preserve", copy);

        var move = VolumeFileCommands.Transfer(Head, Image, "a", "", "b", "", move: true);
        Assert.Contains("-v 'a':/src -v 'b':/dst ", move);
        Assert.EndsWith(" sh '/src' '/dst' move", move);
        Assert.Contains("NOTEMPTY", move);
    }

    [Fact]
    public async Task A_tar_becomes_a_zip_without_its_links()
    {
        using var tar = new MemoryStream();
        await using (var writer = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
        {
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.Directory, "./docs/"));
            var file = new PaxTarEntry(TarEntryType.RegularFile, "./docs/a.txt") { DataStream = new MemoryStream(Encoding.UTF8.GetBytes("hello")) };
            await writer.WriteEntryAsync(file);
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.SymbolicLink, "./docs/passwd") { LinkName = "/etc/passwd" });
            await writer.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "./../evil.txt") { DataStream = new MemoryStream([1]) });
        }

        tar.Position = 0;
        using var output = new MemoryStream();
        await VolumeFileService.TarToZipAsync(tar, output, CancellationToken.None);
        output.Position = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);
        Assert.Equal(["docs/", "docs/a.txt"], zip.Entries.Select(e => e.FullName).ToArray());
        using var reader = new StreamReader(zip.GetEntry("docs/a.txt")!.Open());
        Assert.Equal("hello", await reader.ReadToEndAsync());
    }
}
