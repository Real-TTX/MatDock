using MatDock.Core.Docker;

namespace MatDock.Core.Volumes;

/// <summary>
/// The commands of a file manager on top of the browser (apiVersion 11): a part of a file (a video that seeks, a PDF), the parts of a large upload appended in
/// order, a zip of files and folders (tar from the helper), a search below a folder, and copying or moving between two volumes. Every path is checked like the
/// others: it must resolve below the root of its volume (<c>readlink -f</c>), and nothing is overwritten.
/// </summary>
public static partial class VolumeFileCommands
{
    /// <summary>The most entries a search returns (one more says that there are more).</summary>
    public const int MaxSearchResults = 500;

    /// <summary>The block size of a part read with <c>dd</c> (it seeks by whole blocks, the rest is cut with <c>tail</c>).</summary>
    private const int RangeBlock = 65536;

    // in_root and above with the root as their second argument: a transfer has two of them, /src and /dst.
    private const string GuardFunctions2 =
        "in_root(){ r=$(readlink -f -- \"$1\" 2>/dev/null) || return 1; case \"$r\" in \"$2\"|\"$2\"/*) return 0;; esac; return 1; }; " +
        "above(){ p=$(dirname -- \"$1\"); while [ ! -e \"$p\" ] && [ ! -L \"$p\" ]; do p=$(dirname -- \"$p\"); done; in_root \"$p\" \"$2\"; }; ";

    // cp -a onto a share (CIFS) cannot keep the owner: "can't preserve ..." alone is no failure, anything else is.
    private const string CopyCheck =
        "ok(){ [ \"$1\" -eq 0 ] && return 0; grep -qv preserve /tmp/e && { cat /tmp/e >&2; return 1; }; [ -s /tmp/e ]; }; ";

    /// <summary>
    /// <paramref name="length"/> bytes of a file from <paramref name="offset"/> on (a Range request): <c>dd</c> seeks to the block, <c>tail</c> and <c>head</c> cut the rest.
    /// </summary>
    public static string ReadRange(string dockerHead, string image, FileTarget target, string relPath, long offset, long length)
        => Head(dockerHead, image, target, readOnly: true, stdin: false)
           + "sh -c " + Guarded(target, GuardSelf,
               "[ -f \"$1\" ] || { echo NOTAFILE >&2; exit 9; }; "
               + $"dd if=\"$1\" bs={RangeBlock} skip=$(( $2 / {RangeBlock} )) 2>/dev/null | tail -c +$(( $2 % {RangeBlock} + 1 )) | head -c \"$3\"")
           + " sh " + ShellQuote(TargetPath(target, relPath)) + " " + Math.Max(0, offset) + " " + Math.Max(0, length);

    /// <summary>
    /// Appends stdin to a file (the parts of a large upload, one after the other); the file is made when it is missing. A link is never written through, a folder
    /// of that name is refused.
    /// </summary>
    public static string Append(string dockerHead, string image, FileTarget target, string relPath)
        => Head(dockerHead, image, target, readOnly: false, stdin: true)
           + "sh -c " + Guarded(target, GuardAbove,
               "[ -L \"$1\" ] && { echo OUTSIDE >&2; exit 13; }; [ -d \"$1\" ] && { echo EXISTS >&2; exit 17; }; cat >> \"$1\"")
           + " sh " + ShellQuote(TargetPath(target, relPath));

    /// <summary>
    /// A tar of <paramref name="names"/> (single names of entries of <paramref name="folderRel"/>) on stdout, for a zip. The folder and every entry must lie in the
    /// volume; a link inside is stored as a link, never followed.
    /// </summary>
    public static string Archive(string dockerHead, string image, string volume, string folderRel, IEnumerable<string> names)
        => Head(dockerHead, image, FileTarget.ForVolume(volume), readOnly: true, stdin: false)
           + "sh -c " + ShellQuote(GuardSelf + "d=\"$1\"; shift; for n in \"$@\"; do in_root \"$d/$n\"" + Outside + "done; cd -- \"$d\" && tar -cf - \"$@\"")
           + " sh " + ShellQuote(ContainerPath(folderRel)) + string.Concat(names.Select(n => " " + ShellQuote("./" + n)));

    /// <summary>
    /// The entries below a folder whose name holds <paramref name="query"/> (case does not matter), at most <see cref="MaxSearchResults"/> + 1 lines in the form of a
    /// listing with the path from the root of the volume as the name. Links are not followed.
    /// </summary>
    public static string Search(string dockerHead, string image, string volume, string relPath, string query)
        => Head(dockerHead, image, FileTarget.ForVolume(volume), readOnly: true, stdin: false)
           + "sh -c " + ShellQuote(GuardSelf
               + "find \"$1\" -mindepth 1 -iname \"*$2*\" 2>/dev/null | head -n " + (MaxSearchResults + 1) + " | while IFS= read -r p; do r=\"${p#/data/}\"; "
               + "if [ -d \"$p\" ] && [ ! -L \"$p\" ]; then printf 'd\\t0\\t%s\\t%s\\n' \"$(stat -c %Y -- \"$p\" 2>/dev/null || echo 0)\" \"$r\"; "
               + "else set -- $(stat -c '%s %Y' -- \"$p\" 2>/dev/null || echo '0 0'); printf 'f\\t%s\\t%s\\t%s\\n' \"$1\" \"$2\" \"$r\"; fi; done")
           + " sh " + ShellQuote(ContainerPath(relPath)) + " " + ShellQuote(SearchText(query));

    /// <summary>
    /// The part a <c>Range</c> header asks for of a file of <paramref name="size"/> bytes: <c>bytes=a-b</c>, <c>bytes=a-</c> or the last n bytes (<c>bytes=-n</c>).
    /// Null serves the whole file (no header, another unit, several parts, a header that cannot be read); a length of 0 is a part that is not in the file (416).
    /// </summary>
    public static (long Offset, long Length)? ParseRange(string? header, long size)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.Trim().StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var spec = header.Trim()[6..].Trim();
        if (spec.Contains(',') || spec.IndexOf('-') is var dash && dash < 0)
        {
            return null;
        }

        var first = spec[..dash].Trim();
        var last = spec[(dash + 1)..].Trim();
        if (first.Length == 0)
        {
            // The last n bytes.
            if (!long.TryParse(last, out var suffix) || suffix < 0)
            {
                return null;
            }

            return suffix == 0 || size == 0 ? (0, 0) : (Math.Max(0, size - suffix), Math.Min(suffix, size));
        }

        if (!long.TryParse(first, out var start) || start < 0)
        {
            return null;
        }

        if (start >= size)
        {
            return (start, 0);
        }

        var end = size - 1;
        if (last.Length > 0)
        {
            if (!long.TryParse(last, out end) || end < start)
            {
                return null;
            }

            end = Math.Min(end, size - 1);
        }

        return (start, end - start + 1);
    }

    /// <summary>The words of a search without the signs of a pattern (<c>* ? [ ] \</c>): what is left is matched as it is.</summary>
    public static string SearchText(string? query)
        => new string((query ?? string.Empty).Where(c => c is not ('*' or '?' or '[' or ']' or '\\') && !char.IsControl(c)).ToArray()).Trim();

    /// <summary>
    /// Copies or moves <paramref name="fromRel"/> of one volume to <paramref name="toRel"/> of another (or the same) in one helper with both mounted (the source
    /// read-only for a copy). The target must not exist; the root of a volume as the source copies what it holds into a folder that is empty or missing. A move
    /// removes the source after a copy that worked.
    /// </summary>
    public static string Transfer(string dockerHead, string image, string fromVolume, string fromRel, string toVolume, string toRel, bool move)
        => VolumeCommands.PathPrefix + dockerHead + " " + HelperContainers.Run + " -v " + ShellQuote(fromVolume) + (move ? ":/src" : ":/src:ro") + " -v " + ShellQuote(toVolume) + ":/dst "
           + ShellQuote(image) + " sh -c " + ShellQuote(TransferScript) + " sh "
           + ShellQuote(fromRel.Length == 0 ? "/src" : "/src/" + fromRel) + " " + ShellQuote(toRel.Length == 0 ? "/dst" : "/dst/" + toRel) + " " + (move ? "move" : "copy");

    private const string TransferScript =
        GuardFunctions2 + CopyCheck +
        "s=\"$1\"; d=\"$2\"; m=\"$3\"; " +
        "in_root \"$s\" /src" + Outside +
        "if [ \"$s\" = /src ]; then " +
        "if [ -e \"$d\" ] || [ -L \"$d\" ]; then in_root \"$d\" /dst; else above \"$d\" /dst; fi" + Outside +
        "[ -d \"$d\" ] && [ -n \"$(ls -A -- \"$d\" 2>/dev/null)\" ] && { echo NOTEMPTY >&2; exit 39; }; " +
        "mkdir -p -- \"$d\" || exit 1; cp -a -- /src/. \"$d\"/ 2>/tmp/e; ok $? || exit 1; " +
        "[ \"$m\" = move ] && find /src -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +; exit 0; " +
        "fi; " +
        "above \"$d\" /dst" + Outside +
        "{ [ -e \"$d\" ] || [ -L \"$d\" ]; } && { echo EXISTS >&2; exit 17; }; " +
        "mkdir -p -- \"$(dirname -- \"$d\")\" || exit 1; cp -a -- \"$s\" \"$d\" 2>/tmp/e; ok $? || exit 1; " +
        "[ \"$m\" = move ] && rm -rf -- \"$s\"; exit 0";
}
