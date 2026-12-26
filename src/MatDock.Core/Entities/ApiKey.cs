namespace MatDock.Core.Entities;

/// <summary>What a named API key may do.</summary>
public enum ApiKeyScope
{
    /// <summary>Only read (GET): lists, details, logs, events, metrics.</summary>
    Read = 0,

    /// <summary>Everything the API offers, as the engine key.</summary>
    Full = 1,

    /// <summary>
    /// Only the bridge (<c>/api/v1/bridge</c>): another MatDock runs its Docker commands on the environments here. That is as much as a shell with the
    /// Docker socket, so no other key opens it (not even the engine key), and this one opens nothing else.
    /// </summary>
    Bridge = 2,

    /// <summary>
    /// The key of a device a person signed in from an app (ThixDock, <c>/api/v1/device/start</c>): it opens only <c>/api/v1/device</c> (the environments
    /// and their Docker API), always as that person, who must still be an administrator. No other endpoint takes it, and no other key opens those.
    /// </summary>
    Device = 3,
}

/// <summary>
/// A named key of the API (<c>/api/v1</c>, <c>/metrics</c>) next to the engine key of the configuration: for a monitoring that only reads, a script, a CI.
/// Only its SHA-256 is stored; the key is shown once when it is made. Mapped to the <c>ApiKey</c> table.
/// </summary>
public class ApiKey : AuditableEntity
{
    public string Name { get; set; } = string.Empty;

    /// <summary>The start of the key (<c>mdk_</c> and 8 characters), to tell keys apart in the list.</summary>
    public string Prefix { get; set; } = string.Empty;

    /// <summary>SHA-256 of the key, hex.</summary>
    public string KeyHash { get; set; } = string.Empty;

    public ApiKeyScope Scope { get; set; }

    /// <summary>After this the key no longer works (null = never).</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime? LastUsedAt { get; set; }

    /// <summary>A <see cref="ApiKeyScope.Device"/> key: the person it belongs to (null for the keys of Settings → API keys).</summary>
    public long? UserId { get; set; }

    /// <summary>A <see cref="ApiKeyScope.Device"/> key: the app that signed in ("thixdock").</summary>
    public string? Client { get; set; }

    /// <summary>A <see cref="ApiKeyScope.Device"/> key: the computer the app runs on ("ANNA-PC").</summary>
    public string? DeviceName { get; set; }
}
