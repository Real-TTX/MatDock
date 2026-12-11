using System.Security.Cryptography;
using System.Text;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using Microsoft.EntityFrameworkCore;

namespace MatDock.Core.Security;

/// <summary>The named API keys: made (the key is answered once), listed, revoked, and found by the key a caller presents.</summary>
public sealed class ApiKeyService
{
    public const string KeyStart = "mdk_";

    /// <summary>The last use is written at most this often (not on every call).</summary>
    public static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(5);

    private readonly MatDockDbContext _db;

    public ApiKeyService(MatDockDbContext db) => _db = db;

    public Task<List<ApiKey>> GetAllAsync(CancellationToken ct = default)
        => _db.ApiKeys.AsNoTracking().OrderBy(k => k.Name).ToListAsync(ct);

    /// <summary>Whether a key that can open the API exists (the keys of devices open only <c>/api/v1/device</c>, so without others the API stays off).</summary>
    public Task<bool> AnyAsync(CancellationToken ct = default) => _db.ApiKeys.AnyAsync(k => k.Scope != ApiKeyScope.Device, ct);

    /// <summary>Makes a key; answers it (only now) or why not.</summary>
    public async Task<(bool Ok, string Message, string? Key)> CreateAsync(string? name, ApiKeyScope scope, DateTime? expiresAtUtc, CancellationToken ct = default)
    {
        name = name?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            return (false, "Please enter a name (at most 100 characters).", null);
        }

        if (expiresAtUtc is { } expires && expires <= DateTime.UtcNow)
        {
            return (false, "The expiry lies in the past.", null);
        }

        // The key of a device comes only from its sign-in (DeviceSignInService), bound to the person who allowed it.
        if (scope is not (ApiKeyScope.Read or ApiKeyScope.Full or ApiKeyScope.Bridge))
        {
            return (false, "Choose what the key may do: read, everything or bridge.", null);
        }

        var (key, prefix, hash) = NewKey();
        _db.ApiKeys.Add(new ApiKey { Name = name, Prefix = prefix, KeyHash = hash, Scope = scope, ExpiresAt = expiresAtUtc });
        await _db.SaveChangesAsync(ct);
        return (true, "Key made. Copy it now: it is not shown again.", key);
    }

    /// <summary>A new key (<c>mdk_</c> and 32 random bytes), the start shown in the lists and the hash that is stored.</summary>
    public static (string Key, string Prefix, string Hash) NewKey()
    {
        var key = KeyStart + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (key, key[..12], Hash(key));
    }

    public async Task<bool> RevokeAsync(long id, CancellationToken ct = default)
    {
        var key = await _db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id, ct);
        if (key is null)
        {
            return false;
        }

        _db.ApiKeys.Remove(key); // soft delete: the key no longer works, the row stays for the audit
        await _db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The key a caller presents, when it is one of ours and not expired; notes its use.</summary>
    public async Task<ApiKey?> FindAsync(string? presented, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(presented) || !presented.StartsWith(KeyStart, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Hash(presented.Trim());
        var key = await _db.ApiKeys.FirstOrDefaultAsync(k => k.KeyHash == hash, ct);
        var now = DateTime.UtcNow;
        if (key is null || key.ExpiresAt <= now)
        {
            return null;
        }

        if (key.LastUsedAt is null || now - key.LastUsedAt > TouchEvery)
        {
            key.LastUsedAt = now;
            await _db.SaveChangesAsync(ct);
        }

        return key;
    }

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
