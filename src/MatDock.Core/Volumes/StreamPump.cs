namespace MatDock.Core.Volumes;

/// <summary>Copies one stream into another, returning the number of bytes transferred.</summary>
public static class StreamPump
{
    public static Task<long> CopyAsync(Stream from, Stream to, CancellationToken cancellationToken = default)
        => CopyAsync(from, to, Timeout.InfiniteTimeSpan, null, cancellationToken);

    /// <summary>
    /// The same without a limit for the whole transfer: it fails with a <see cref="TimeoutException"/> only when nothing moved for <paramref name="stall"/>.
    /// <paramref name="meter"/> reads along.
    /// </summary>
    public static async Task<long> CopyAsync(Stream from, Stream to, TimeSpan stall, TarMeter? meter, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[81920];
        long total = 0;
        int read;
        try
        {
            // WaitAsync, not only the token: a read of an SSH channel or a pipe does not always listen to one.
            while ((read = await from.ReadAsync(buffer, cancellationToken).AsTask().WaitAsync(stall, cancellationToken)) > 0)
            {
                meter?.Add(buffer.AsSpan(0, read));
                await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken).AsTask().WaitAsync(stall, cancellationToken);
                total += read;
            }

            await to.FlushAsync(cancellationToken).WaitAsync(stall, cancellationToken);
        }
        catch (TimeoutException) when (stall > TimeSpan.Zero)
        {
            throw new TimeoutException($"no data moved for {stall.TotalMinutes:0} minutes");
        }

        return total;
    }
}
