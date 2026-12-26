using System.Text.RegularExpressions;
using MatDock.Core.Docker;

namespace MatDock.Core.Volumes;

/// <summary>
/// The commands of a restore that can go back. The archive is unpacked into a hidden folder of the volume while the data of today stays untouched
/// (<see cref="Stage"/>); then both change places by renaming (<see cref="Swap"/>), which is quick and needs no second transfer. Until <see cref="Finish"/>
/// the data from before is still there, and <see cref="Undo"/> puts it back from whatever point the restore had reached, also twice.
/// <para><c>.matdock-new-ID</c> the unpacked archive; <c>.matdock-old-ID.part</c> the old data while it is moved (the rest is still at its place);
/// <c>.matdock-old-ID</c> all of it, so everything else in the volume is new.</para>
/// </summary>
public static partial class VolumeSwapCommands
{
    [GeneratedRegex(@"^[0-9a-f]{12}\z")]
    private static partial Regex IdRegex();

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    // Every entry of the current folder, hidden ones too, but not the folders of a restore.
    private const string Entries = "for e in * .[!.]* ..?*; do { [ -e \"$e\" ] || [ -L \"$e\" ]; } || continue; case \"$e\" in .matdock-new-*|.matdock-old-*) continue;; esac; ";

    // The owner and the mode of the volume itself; a share that knows neither keeps its own.
    private static string Attributes(string from, string to)
        => $"chown \"$(stat -c %u:%g \"{from}\")\" \"{to}\" 2>/dev/null || true; chmod \"$(stat -c %a \"{from}\")\" \"{to}\" 2>/dev/null || true; ";

    /// <summary>Unpacks stdin next to the data of the volume.</summary>
    public static string Stage(string volume, string image, string id, string dockerHead, string helper)
    {
        VolumeCommands.EnsureValid(volume, image);
        if (!VolumeCommands.IsValidVolumeName(helper))
        {
            throw new ArgumentException($"Invalid container name: '{helper}'.", nameof(helper));
        }

        var folder = "/to/.matdock-new-" + Checked(id);
        return VolumeCommands.PathPrefix + $"{dockerHead} {HelperContainers.Run} -i --log-driver none --name '{helper}' -v '{volume}':/to '{image}' sh -c "
            + VolumeFileCommands.ShellQuote($"mkdir \"{folder}\" && exec tar -C \"{folder}\" -xf -");
    }

    /// <summary>The old data out of the way, the new one to its place. Fails at the first thing that does not work; then <see cref="Undo"/>.</summary>
    public static string Swap(string volume, string image, string id, string dockerHead)
        => Run(volume, image, id, dockerHead,
            "set -e; cd /to; [ -d \"$N\" ]; mkdir \"$O.part\"; " + Attributes(".", "$O.part")
            + Entries + "mv -- \"$e\" \"$O.part/\"; done; mv \"$O.part\" \"$O\"; "
            + "cd \"$N\"; " + Entries + "mv -- \"$e\" ../; done; cd /to; " + Attributes("$N", ".") + "rm -rf \"$N\"");

    /// <summary>Back to the data from before the restore.</summary>
    public static string Undo(string volume, string image, string id, string dockerHead)
        => Run(volume, image, id, dockerHead,
            "set -e; cd /to; if [ -d \"$O\" ]; then " + Entries + "rm -rf -- \"$e\"; done; mv \"$O\" \"$O.part\"; fi; "
            + "if [ -d \"$O.part\" ]; then cd \"$O.part\"; " + Entries + "mv -- \"$e\" ../; done; cd /to; " + Attributes("$O.part", ".") + "rmdir \"$O.part\"; fi; "
            + "rm -rf \"$N\"");

    /// <summary>The restore is good: the data from before goes.</summary>
    public static string Finish(string volume, string image, string id, string dockerHead)
        => Run(volume, image, id, dockerHead, "cd /to && rm -rf \"$O\" \"$O.part\" \"$N\"");

    /// <summary>How much the volume holds, in KiB (<c>du -sk</c>).</summary>
    public static string Used(string volume, string image, string dockerHead)
    {
        VolumeCommands.EnsureValid(volume, image);
        return VolumeCommands.PathPrefix + $"{dockerHead} {HelperContainers.Run} --log-driver none -v '{volume}':/data:ro '{image}' du -sk /data";
    }

    private static string Run(string volume, string image, string id, string dockerHead, string script)
    {
        VolumeCommands.EnsureValid(volume, image);
        return VolumeCommands.PathPrefix + $"{dockerHead} {HelperContainers.Run} --log-driver none -v '{volume}':/to '{image}' sh -c "
            + VolumeFileCommands.ShellQuote($"N=.matdock-new-{Checked(id)}; O=.matdock-old-{Checked(id)}; " + script);
    }

    private static string Checked(string id)
        => IdRegex().IsMatch(id ?? string.Empty) ? id! : throw new ArgumentException($"Invalid restore id: '{id}'.", nameof(id));
}
