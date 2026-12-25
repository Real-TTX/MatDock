using System.Security.Cryptography;

namespace MatDock.Core.Volumes;

/// <summary>Reads along while an archive is copied: its length, its SHA-256 and whether it ends as a tar does (two blocks of zeros).</summary>
public sealed class TarMeter : IDisposable
{
    private const int TailLength = 1024;

    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private string? _sha256;
    private long _zeros;

    public long Length { get; private set; }

    public string Sha256 => _sha256 ??= Convert.ToHexStringLower(_hash.GetHashAndReset());

    /// <summary>A tar is whole blocks of 512 bytes and closes with two empty ones; a cut one does not.</summary>
    public bool EndsAsTar => Length >= TailLength && Length % 512 == 0 && _zeros >= TailLength;

    public void Add(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return;
        }

        _hash.AppendData(data);
        Length += data.Length;
        var last = data.LastIndexOfAnyExcept((byte)0);
        _zeros = last < 0 ? _zeros + data.Length : data.Length - 1 - last;
    }

    /// <summary>What is wrong with the archive that was read, or null. <paramref name="sha256"/> and <paramref name="length"/> are what the backup wrote down (null: an older backup).</summary>
    public string? Problem(string? sha256, long? length)
    {
        if (length is > 0 && length != Length)
        {
            return $"it has {Length} bytes instead of {length}";
        }

        if (!string.IsNullOrEmpty(sha256))
        {
            return string.Equals(sha256, Sha256, StringComparison.OrdinalIgnoreCase) ? null : "its content changed since the backup";
        }

        return EndsAsTar ? null : "it is cut off";
    }

    public void Dispose() => _hash.Dispose();
}
