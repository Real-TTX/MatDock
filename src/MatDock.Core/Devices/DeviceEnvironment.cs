using MatDock.Core.Entities;
using MatDock.Core.Environments;

namespace MatDock.Core.Devices;

/// <summary>
/// An environment as a signed-in device (ThixDock) sees it: what it is called, how MatDock reaches it, and whether the device can open its Docker API
/// through MatDock (<c>GET /api/v1/device/environments/{id}/docker</c>) – with the reason when not. Never a secret.
/// </summary>
public sealed record DeviceEnvironment(long Id, string Name, string Connection, string Host, bool Enabled, bool CanConnect, string? Reason)
{
    public static DeviceEnvironment Of(DockerEnvironment env)
    {
        var reason = RefusalOf(env);
        return new DeviceEnvironment(env.Id, env.Name, ConnectionNames.Of(env.ConnectionType), HostOf(env), env.IsEnabled, reason is null, reason);
    }

    /// <summary>Why a device cannot use the Docker API of <paramref name="env"/>, or null when it can.</summary>
    public static string? RefusalOf(DockerEnvironment env)
    {
        if (!env.IsEnabled)
        {
            return $"The environment '{env.Name}' is switched off in MatDock.";
        }

        // A bridge carries single commands of MatDock, not a connection that stays open.
        return env.ConnectionType == ConnectionType.Bridge
            ? $"The environment '{env.Name}' is reached through another MatDock – connect ThixDock to that MatDock."
            : null;
    }

    /// <summary>Where the engine is, as a person reads it: <c>user@host:port</c>, <c>tcp://host:port</c>, the socket, the other MatDock.</summary>
    public static string HostOf(DockerEnvironment env) => env.ConnectionType switch
    {
        ConnectionType.Local => string.IsNullOrWhiteSpace(env.DockerHost) ? "unix:///var/run/docker.sock" : env.DockerHost,
        ConnectionType.Tcp => $"tcp://{env.Host}:{env.Port}",
        ConnectionType.Bridge => env.Host,
        _ => $"{(string.IsNullOrEmpty(env.Username) ? string.Empty : env.Username + "@")}{env.Host}{(env.Port is > 0 and not 22 ? ":" + env.Port : string.Empty)}",
    };
}
