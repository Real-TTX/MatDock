namespace MatDock.Core.Entities;

/// <summary>Where the sign-in of a device stands.</summary>
public enum DeviceLinkState
{
    /// <summary>The app shows its code and waits for its person.</summary>
    Pending = 0,

    /// <summary>The person allowed it; the app gets its key at its next poll.</summary>
    Approved = 1,

    /// <summary>The person said no.</summary>
    Denied = 2,

    /// <summary>The app has fetched its key; the link is used up.</summary>
    Done = 3,
}

/// <summary>
/// A sign-in of a device that waits for its person (<c>POST /api/v1/device/start</c>): the app (ThixDock) shows <see cref="UserCode"/>, the person opens
/// the confirm page in the browser and allows or denies it; the app polls with its secret device code and gets its key once
/// (<see cref="DeviceLinkState.Done"/>). Only the SHA-256 of the device code is kept. A link lives ten minutes; expired ones are deleted (for good: they
/// hold nothing but hashes) when the next sign-in starts. Mapped to the <c>DeviceLink</c> table.
/// </summary>
public class DeviceLink : AuditableEntity
{
    /// <summary>The SHA-256 of the device code (the secret only the app knows), hex.</summary>
    public string DeviceCodeHash { get; set; } = string.Empty;

    /// <summary>The code the person reads off the app and compares (<c>WXYZ-1234</c>).</summary>
    public string UserCode { get; set; } = string.Empty;

    /// <summary>Which app asks ("thixdock").</summary>
    public string Client { get; set; } = string.Empty;

    /// <summary>The name of the computer the app runs on ("ANNA-PC").</summary>
    public string DeviceName { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; }

    public DeviceLinkState State { get; set; }

    /// <summary>The person who allowed or denied it (null while it waits).</summary>
    public long? UserId { get; set; }
}
