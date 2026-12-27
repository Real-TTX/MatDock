using MatDock.Core.Configuration;
using MatDock.Core.Ssh;

namespace MatDock.Core.Execution;

/// <summary>
/// Creates an SSH, Local or bridge <see cref="IHostSession"/> depending on the environment's connection type. SSH sessions share kept-open connections
/// (<see cref="SshConnectionPool"/>), so a host is not logged into for every command.
/// </summary>
public sealed class HostSessionFactory : IHostSessionFactory, IDisposable
{
    private readonly SshConnectionPool _ssh;

    /// <summary>
    /// The SSH connections of the Docker API tunnels (<see cref="DockerTunnel"/>), apart from <see cref="_ssh"/>. A tunnel holds its channel as long as
    /// the app keeps its connection – ThixDock keeps up to six for its calls, and one more for each stream of events, logs or stats and each terminal –
    /// so in the shared pool a few tunnels would take the channels the dashboard, the metrics and the alerts use and push those onto extra logins. In a
    /// pool of their own they share their own connections (four channels each, well under OpenSSH's MaxSessions of ten), and MatDock's own commands
    /// keep theirs.
    /// </summary>
    private readonly SshConnectionPool _tunnels;
    private readonly string? _localStacksPath;

    /// <param name="sshClientFactory">Opens the SSH connections of remote environments.</param>
    /// <param name="paths">When given, local commands keep their stack files below the data directory
    /// (<see cref="AppPaths.StacksPath"/>) instead of the (non-persistent) home directory of the process.</param>
    public HostSessionFactory(ISshClientFactory sshClientFactory, AppPaths? paths = null)
    {
        _ssh = new SshConnectionPool(sshClientFactory);
        _tunnels = new SshConnectionPool(sshClientFactory);
        _localStacksPath = paths?.StacksPath;
    }

    public IHostSession Create(SshConnectionSettings settings)
        => settings.IsBridge ? new BridgeHostSession(settings) : CreateDirect(settings, _ssh);

    public IHostSession CreateForTunnel(SshConnectionSettings settings)
        => settings.IsBridge ? new BridgeHostSession(settings) : CreateDirect(settings, _tunnels);

    public IHostSession CreateForTransfer(SshConnectionSettings settings)
        => settings.IsBridge ? new BridgeHostSession(settings, transfer: true)
            : settings.IsTcp || settings.IsLocal ? CreateDirect(settings, _ssh)
            : _ssh.CreateOwn(settings);

    private IHostSession CreateDirect(SshConnectionSettings settings, SshConnectionPool ssh)
        => settings.IsTcp
            ? LocalHostSession.ForDockerApi(_localStacksPath, settings)
            : settings.IsLocal
                ? new LocalHostSession(_localStacksPath)
                : ssh.Create(settings);

    public void Dispose()
    {
        _ssh.Dispose();
        _tunnels.Dispose();
    }
}
