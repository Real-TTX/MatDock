using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace MatDock.Core.Devices;

/// <summary>
/// The apps a person connected through the sign-in of a device (<see cref="DeviceSignInService"/>): listed and disconnected under Profile → Apps (or by
/// the app itself), and the check of every call of <c>/api/v1/device</c> – the key must be the key of a device, and its person must still exist, be
/// switched on and be an administrator, whatever was true when it was allowed.
/// </summary>
public sealed class ConnectedAppService
{
    private readonly MatDockDbContext _db;
    private readonly ApiKeyService _keys;

    public ConnectedAppService(MatDockDbContext db, ApiKeyService keys)
    {
        _db = db;
        _keys = keys;
    }

    /// <summary>The apps the person connected and did not disconnect (newest first).</summary>
    public async Task<IReadOnlyList<ConnectedApp>> ListAsync(long userId, CancellationToken ct = default)
    {
        var keys = await _db.ApiKeys.AsNoTracking()
            .Where(k => k.Scope == ApiKeyScope.Device && k.UserId == userId)
            .OrderByDescending(k => k.CreateDate)
            .ToListAsync(ct);
        return keys.Select(Describe).ToList();
    }

    /// <summary>Disconnects an app of the person: its key stops working at once. Null when it is not one of theirs.</summary>
    public async Task<ConnectedApp?> DisconnectAsync(long userId, long id, CancellationToken ct = default)
    {
        var key = await _db.ApiKeys.FirstOrDefaultAsync(k => k.Id == id && k.Scope == ApiKeyScope.Device && k.UserId == userId, ct);
        if (key is null)
        {
            return null;
        }

        _db.ApiKeys.Remove(key); // soft delete: the key no longer works, the row stays for the audit
        await _db.SaveChangesAsync(ct);
        return Describe(key);
    }

    /// <summary>The app disconnects itself (<c>DELETE /api/v1/device/key</c>) with the key it called with.</summary>
    public async Task<ConnectedApp?> DisconnectAsync(ApiKey key, CancellationToken ct = default)
        => key.UserId is { } userId ? await DisconnectAsync(userId, key.Id, ct) : null;

    /// <summary>Who calls <c>/api/v1/device</c> with <paramref name="presented"/>; its last use is noted as for every key.</summary>
    public async Task<DeviceCaller> AuthenticateAsync(string? presented, CancellationToken ct = default)
    {
        var key = await _keys.FindAsync(presented, ct);
        if (key is null)
        {
            return new DeviceCaller(DeviceAccess.NoKey, "Invalid or missing key: sign in from the app again.");
        }

        if (key.Scope != ApiKeyScope.Device)
        {
            return new DeviceCaller(DeviceAccess.NotDeviceKey,
                $"The key '{key.Name}' is no key of a device: /api/v1/device takes only the key an app got by signing in (ThixDock).");
        }

        var user = key.UserId is { } userId ? await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct) : null;
        if (user is not { IsActive: true })
        {
            return new DeviceCaller(DeviceAccess.NotAllowed, "The account this device was connected with no longer exists or is switched off.", Key: key);
        }

        return user.Role == UserRole.Admin
            ? new DeviceCaller(DeviceAccess.Allowed, string.Empty, user, key)
            : new DeviceCaller(DeviceAccess.NotAllowed,
                $"Only an administrator of MatDock may connect an app such as ThixDock, and '{user.Username}' is no longer one.", user, key);
    }

    private static ConnectedApp Describe(ApiKey key)
        => new(key.Id, key.Client ?? string.Empty, DeviceSignInService.AppName(key.Client), key.DeviceName ?? key.Name, key.CreateDate, key.LastUsedAt);
}
