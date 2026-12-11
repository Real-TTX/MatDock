using System.Security.Cryptography;
using MatDock.Core.Data;
using MatDock.Core.Entities;
using MatDock.Core.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatDock.Core.Devices;

/// <summary>
/// The sign-in of a device in the browser (RFC 8628 in short, as MatPaper does it for ThixPaper), so that an app such as ThixDock never asks for a
/// password or a pasted key: the app starts it and shows a code, the person opens the confirm page (behind the normal sign-in, also through MatIdentity),
/// compares the code and allows it; the app, polling with its secret device code, then gets its key once. That key is an <see cref="ApiKey"/> of the
/// scope <see cref="ApiKeyScope.Device"/>, bound to the person (<see cref="ApiKey.UserId"/>), the app and the device: it opens only
/// <c>/api/v1/device</c>, and only while the person is an administrator (<see cref="ConnectedAppService.AuthenticateAsync"/>). Only an administrator
/// may allow a device: its key opens the Docker API of the environments, as much as the terminal. Only the hashes of the device code and of the key are
/// kept. The person sees and disconnects the apps under Profile → Apps.
/// </summary>
public sealed class DeviceSignInService
{
    /// <summary>Seconds the app waits between two polls.</summary>
    public const int Interval = 5;

    /// <summary>Seconds a sign-in waits for its person.</summary>
    public const int ExpiresInSeconds = 600;

    /// <summary>Apps (devices) one person may have connected at a time.</summary>
    public const int MaxDevices = 20;

    // no 0/O, 1/I/L: what a person reads off a screen and types
    private const string Letters = "ABCDEFGHJKMNPQRSTUVWXYZ";

    /// <summary>The names of the apps MatDock knows; any other client is shown as it calls itself.</summary>
    private static readonly Dictionary<string, string> AppNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["thixdock"] = "ThixDock",
    };

    private readonly MatDockDbContext _db;
    private readonly ILogger<DeviceSignInService> _logger;

    public DeviceSignInService(MatDockDbContext db, ILogger<DeviceSignInService>? logger = null)
    {
        _db = db;
        _logger = logger ?? NullLogger<DeviceSignInService>.Instance;
    }

    /// <summary>How an app is named on the pages ("thixdock" is "ThixDock").</summary>
    public static string AppName(string? client)
        => string.IsNullOrEmpty(client) ? string.Empty : AppNames.TryGetValue(client, out var name) ? name : client;

    /// <summary>A code as the person may type it (<c>wxyz1234</c>, <c>WXYZ 1234</c>) in its stored form <c>WXYZ-1234</c>.</summary>
    public static string NormalizeUserCode(string? code)
    {
        var clean = new string((code ?? string.Empty).Where(char.IsAsciiLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }

    /// <summary>Starts the sign-in of a device; expired sign-ins of others are cleared away on the way.</summary>
    public async Task<DeviceStart> StartAsync(string? client, string? deviceName, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        // gone for good: an expired link holds nothing but hashes and codes nobody can use any more
        await _db.DeviceLinks.IgnoreQueryFilters().Where(d => d.ExpiresAt < now).ExecuteDeleteAsync(ct);

        var deviceCode = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string userCode;
        do
        {
            var letters = new string(Enumerable.Range(0, 4).Select(_ => Letters[RandomNumberGenerator.GetInt32(Letters.Length)]).ToArray());
            userCode = $"{letters}-{RandomNumberGenerator.GetInt32(10000):D4}";
        }
        while (await _db.DeviceLinks.AnyAsync(d => d.UserCode == userCode, ct));

        _db.DeviceLinks.Add(new DeviceLink
        {
            DeviceCodeHash = ApiKeyService.Hash(deviceCode),
            UserCode = userCode,
            Client = Clean(client, 40) is { Length: > 0 } app ? app.ToLowerInvariant() : "app",
            DeviceName = Clean(deviceName, 120) is { Length: > 0 } device ? device : "unknown device",
            ExpiresAt = now.AddSeconds(ExpiresInSeconds),
            State = DeviceLinkState.Pending,
        });
        await _db.SaveChangesAsync(ct);
        return new DeviceStart(deviceCode, userCode, Interval, ExpiresInSeconds);
    }

    /// <summary>
    /// The app asks whether its person decided. Allowed: a key is made and given this once (the link is used up in the same step, so two polls at the same
    /// moment cannot both get one). An earlier key of the same app on the same device of the person is revoked: signing in again replaces it.
    /// </summary>
    public async Task<DevicePollResult> PollAsync(string? deviceCode, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 200)
        {
            return new DevicePollResult(DevicePollState.Expired);
        }

        var now = DateTime.UtcNow;
        var hash = ApiKeyService.Hash(deviceCode);
        var link = await _db.DeviceLinks.AsNoTracking().FirstOrDefaultAsync(d => d.DeviceCodeHash == hash, ct);
        if (link is null || link.ExpiresAt <= now || link.State == DeviceLinkState.Done)
        {
            return new DevicePollResult(DevicePollState.Expired);
        }

        switch (link.State)
        {
            case DeviceLinkState.Pending:
                return new DevicePollResult(DevicePollState.Waiting);
            case DeviceLinkState.Denied:
                return new DevicePollResult(DevicePollState.Denied);
        }

        var claimed = await _db.DeviceLinks.Where(d => d.Id == link.Id && d.State == DeviceLinkState.Approved)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.State, DeviceLinkState.Done).SetProperty(d => d.UpdateDate, now), ct);
        if (claimed != 1)
        {
            return new DevicePollResult(DevicePollState.Expired); // another poll got it a moment ago
        }

        // Between the decision and this poll the person may have lost the right.
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == link.UserId, ct);
        if (user is not { IsActive: true, Role: UserRole.Admin })
        {
            return new DevicePollResult(DevicePollState.Denied);
        }

        var earlier = await _db.ApiKeys
            .Where(k => k.Scope == ApiKeyScope.Device && k.UserId == user.Id && k.Client == link.Client && k.DeviceName == link.DeviceName)
            .ToListAsync(ct);
        _db.ApiKeys.RemoveRange(earlier); // soft delete: they stop working, the rows stay for the audit

        var (key, prefix, keyHash) = ApiKeyService.NewKey();
        var name = $"{AppName(link.Client)} · {link.DeviceName}";
        _db.ApiKeys.Add(new ApiKey
        {
            Name = name.Length > 100 ? name[..100] : name,
            Prefix = prefix,
            KeyHash = keyHash,
            Scope = ApiKeyScope.Device,
            UserId = user.Id,
            Client = link.Client,
            DeviceName = link.DeviceName,
        });
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("{App} on {Device} was connected to the account of user {UserId}.", link.Client, link.DeviceName, user.Id);
        return new DevicePollResult(DevicePollState.Granted, key, string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName);
    }

    /// <summary>The sign-in that waits for its person under this code (case and dash do not matter); null when there is none or it expired.</summary>
    public async Task<DeviceRequest?> FindAsync(string? userCode, CancellationToken ct = default)
    {
        var link = await PendingAsync(userCode, tracked: false, ct);
        return link is null ? null : new DeviceRequest(link.UserCode, link.Client, AppName(link.Client), link.DeviceName, link.ExpiresAt);
    }

    /// <summary>The person allows (or denies) the device that shows this code. Only an administrator may allow one; anyone signed in may deny it.</summary>
    public async Task<DeviceDecision> DecideAsync(long userId, string? userCode, bool allow, CancellationToken ct = default)
    {
        var link = await PendingAsync(userCode, tracked: true, ct);
        if (link is null)
        {
            return DeviceDecision.Unknown;
        }

        if (allow)
        {
            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
            if (user is not { IsActive: true, Role: UserRole.Admin })
            {
                return DeviceDecision.NotAdmin;
            }

            // the same app on the same device replaces its earlier key, so it does not count
            var connected = await _db.ApiKeys.CountAsync(k => k.Scope == ApiKeyScope.Device && k.UserId == userId
                && !(k.Client == link.Client && k.DeviceName == link.DeviceName), ct);
            if (connected >= MaxDevices)
            {
                return DeviceDecision.TooMany;
            }
        }

        link.State = allow ? DeviceLinkState.Approved : DeviceLinkState.Denied;
        link.UserId = userId;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("{App} on {Device} was {Decision} by user {UserId}.", link.Client, link.DeviceName, allow ? "allowed" : "denied", userId);
        return allow ? DeviceDecision.Allowed : DeviceDecision.Denied;
    }

    private async Task<DeviceLink?> PendingAsync(string? userCode, bool tracked, CancellationToken ct)
    {
        var code = NormalizeUserCode(userCode);
        if (code.Length != 9)
        {
            return null;
        }

        var now = DateTime.UtcNow;
        var links = tracked ? _db.DeviceLinks : _db.DeviceLinks.AsNoTracking();
        return await links.FirstOrDefaultAsync(d => d.UserCode == code && d.State == DeviceLinkState.Pending && d.ExpiresAt > now, ct);
    }

    /// <summary>Without control characters, trimmed and cut to <paramref name="max"/> characters.</summary>
    private static string Clean(string? text, int max)
    {
        var value = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).ToArray()).Trim();
        return value.Length > max ? value[..max].TrimEnd() : value;
    }
}
