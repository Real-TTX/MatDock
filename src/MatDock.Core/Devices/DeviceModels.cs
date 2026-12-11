using MatDock.Core.Entities;

namespace MatDock.Core.Devices;

/// <summary>What a device gets when it starts its sign-in. The address of the confirm page is the web layer's to add: it knows the public address.</summary>
public sealed record DeviceStart(string DeviceCode, string UserCode, int Interval, int ExpiresIn);

/// <summary>What polling gives.</summary>
public enum DevicePollState
{
    /// <summary>The person has not decided yet.</summary>
    Waiting,

    /// <summary>Allowed: the key comes with this answer, once.</summary>
    Granted,

    /// <summary>The person said no (or is no administrator any more).</summary>
    Denied,

    /// <summary>Unknown, expired, or the key was fetched already.</summary>
    Expired,
}

/// <param name="Token">The key, only with <see cref="DevicePollState.Granted"/>.</param>
/// <param name="AccountName">Whose key it is (the display name, else the user name).</param>
public sealed record DevicePollResult(DevicePollState State, string? Token = null, string? AccountName = null);

/// <summary>A sign-in that waits for its person, as the confirm page shows it.</summary>
public sealed record DeviceRequest(string UserCode, string Client, string AppName, string DeviceName, DateTime ExpiresAt);

/// <summary>What became of the decision on the confirm page.</summary>
public enum DeviceDecision
{
    Allowed,
    Denied,

    /// <summary>The code waits for nobody (unknown, expired, decided already).</summary>
    Unknown,

    /// <summary>The person has <see cref="DeviceSignInService.MaxDevices"/> connected apps already.</summary>
    TooMany,

    /// <summary>Only an administrator may allow a device: its key opens the Docker API of every environment.</summary>
    NotAdmin,
}

/// <summary>An app a person connected (Profile → Apps).</summary>
public sealed record ConnectedApp(long Id, string Client, string AppName, string DeviceName, DateTime Connected, DateTime? LastUsed);

/// <summary>Whether a caller of <c>/api/v1/device</c> may in.</summary>
public enum DeviceAccess
{
    Allowed,

    /// <summary>No key, an unknown or an expired one (401).</summary>
    NoKey,

    /// <summary>A key, but not the key of a device (403).</summary>
    NotDeviceKey,

    /// <summary>The key of a device whose person no longer exists, is switched off or is no administrator any more (403).</summary>
    NotAllowed,
}

/// <summary>The caller of <c>/api/v1/device</c>: the person and the key, or why not.</summary>
public sealed record DeviceCaller(DeviceAccess Access, string Message, User? User = null, ApiKey? Key = null)
{
    public string AccountName => User is null ? string.Empty : string.IsNullOrWhiteSpace(User.DisplayName) ? User.Username : User.DisplayName;
}
