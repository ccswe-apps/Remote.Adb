using Microsoft.Extensions.Logging;
using Remote.Adb.Core.Adb;
using Remote.Adb.Core.Common;
using Remote.Adb.Core.Settings;

namespace Remote.Adb.Core.Tunnel;

/// <inheritdoc cref="ITunnelService" />
internal sealed class TunnelService : ITunnelService, IAsyncDisposable
{
    private const string EndedPrefix = "remote-adb-ended ";

    // The remote side's sshd that owns the listener is non-dumpable, so its socket can't be traced to a pid (ss -p
    // shows nothing). The forward instead runs a tagged shell — a direct child of that sshd — so a later connect can
    // find and end exactly its own stale forward. The loop exits once its sshd is gone so it can't outlive it.
    private const string ForwardMarker = "remote-adb-forward";

    // ServerAlive* makes a dead connection end the client within ~45s, so the monitor reconnects instead of the
    // tunnel sitting "Connected" on a connection nothing answers.
    private static readonly string[] ForwardOptions =
    [
        "-n",
        "-o", "ExitOnForwardFailure=yes",
        "-o", "ServerAliveInterval=15",
        "-o", "ServerAliveCountMax=3",
    ];

    private const string ForwardScript = "'while sleep 60; do kill -0 $PPID 2>/dev/null || exit; done'";

    // IntelliJ's Android plugin respawns adb on Gradle sync and can win the bind race, so retry a few times.
    private const int MaxRetries = 3;

    // Runs under sh -c: the login shell that runs a remote command may not be POSIX (fish, csh). $1 is the scope,
    // "<machine>:" or "<machine>:<connection id>". Command lines are matched with case globs, not a pgrep regex, where
    // a stray `|` would match every process. pkill -x is signal-only — never `adb kill-server`, which can hang on the
    // forward.
    private const string PrepareScript =
        $$"""
        ended=""; for c in $(pgrep -u "$(id -u)" -x sh); do [ "$c" = "$$" ] && continue; case "$(ps -o args= -p "$c")" in "sh -c "*" {{ForwardMarker}}:$1"*) p=$(ps -o ppid= -p "$c" | tr -d " "); case "$(ps -o comm= -p "$p")" in sshd|sshd-session) kill "$p" "$c" 2>/dev/null && ended="$ended $p" && echo "{{EndedPrefix}}$p";; esac;; esac; done; for i in 1 2 3 4 5 6 7 8 9 10; do alive=""; for p in $ended; do kill -0 "$p" 2>/dev/null && alive=1; done; [ -z "$alive" ] && break; sleep 0.1; done; pkill -x adb >/dev/null 2>&1; true
        """;

    private const string Ssh = "ssh";

    // A GUI process has no terminal, so any password/passphrase/host-key prompt would hang ssh forever (and a
    // hung ssh that never exits looks "connected" once the settle window elapses). BatchMode fails fast instead;
    // ConnectTimeout bounds an unreachable host; accept-new trusts a new host key the way answering the
    // first-connect prompt would; GSSAPIAuthentication=no skips Kerberos, which can stall for a long time on a
    // corporate/AD network (a *.internal host) when no ticket is available — we authenticate by key anyway.
    private static readonly string[] SshConnectOptions =
    [
        "-o", "BatchMode=yes",
        "-o", "ConnectTimeout=10",
        "-o", "GSSAPIAuthentication=no",
        "-o", "StrictHostKeyChecking=accept-new",
    ];

    private readonly IAdbServerService _adbServer;
    private CancellationTokenSource? _connectCts;
    private TunnelConnection? _connection;
    private readonly IExecutableFinder _executableFinder;

    // Serializes the owning operations (connect, disconnect, dispose, a monitor retiring its connection, each
    // reconnect attempt) — held across awaits, so a semaphore rather than a lock.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ILogger<TunnelService> _logger;
    private readonly IProcessRunner _processRunner;
    private CancellationTokenSource? _reconnectCts;
    private readonly ISettingsService _settings;
    private TunnelStatus _status = new(TunnelState.Disconnected, null);
    private readonly TimeProvider _timeProvider;

    // Guards _connectCts/_reconnectCts so cancelling one and disposing it are mutually exclusive.
    private readonly Lock _tokenLock = new();

    public TunnelService(
        IProcessRunner processRunner,
        IAdbServerService adbServer,
        ISettingsService settings,
        IExecutableFinder executableFinder,
        TimeProvider timeProvider,
        ILogger<TunnelService> logger)
    {
        _processRunner = processRunner;
        _adbServer = adbServer;
        _settings = settings;
        _executableFinder = executableFinder;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public event EventHandler<TunnelStatus>? StatusChanged;

    // Upper bound on a single ssh round-trip (the remote prepare step). ConnectTimeout only bounds the TCP connect;
    // this catches a stall *after* connecting (e.g. slow auth) so the retry loop advances instead of hanging.
    // Internal so tests can shorten it.
    internal TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(15);

    // While connected, how often to probe that the local adb server is still listening. A server the app started
    // rejects a remote `adb kill-server` sent through the forward, but it can still die (crash, or killed outside the
    // app), which leaves the ssh forward bound but pointing at a dead port.
    // Internal so tests can shorten it.
    internal TimeSpan HealthCheckInterval { get; set; } = TimeSpan.FromSeconds(5);

    // Tags this machine's forwards so a connect ends only its own stale ones, never another computer's tunnel.
    internal string MachineTag { get; set; } = ToMachineTag(Environment.MachineName);

    // When a connected tunnel drops on its own, auto-reconnect this many times (with a growing backoff) before
    // giving up and faulting. Internal so tests can shorten/shrink them.
    internal int MaxReconnectAttempts { get; set; } = 5;

    internal Func<string> NewConnectionId { get; set; } = () => Guid.NewGuid().ToString("N")[..8];

    internal TimeSpan ReconnectBackoff { get; set; } = TimeSpan.FromSeconds(2);

    // How long the ssh process must stay up past launch before we treat the forward as established. With
    // ExitOnForwardFailure a losing bind exits well within this window. Internal so tests can shorten it.
    internal TimeSpan SettleWindow { get; set; } = TimeSpan.FromSeconds(1.5);

    /// <inheritdoc />
    public TunnelStatus Status => _status;

    // Cancels an in-flight connect (if any). The lock pairs with ConnectAsync's finally so cancelling and retiring
    // the same linked CTS are mutually exclusive — no Cancel()-on-disposed-CTS race.
    private void CancelConnectInFlight()
    {
        lock (_tokenLock)
        {
            _connectCts?.Cancel();
        }
    }

    // Cancels an in-flight reconnect supervisor (if any), so a user Connect/Disconnect supersedes it.
    private void CancelReconnect()
    {
        lock (_tokenLock)
        {
            _reconnectCts?.Cancel();
        }
    }

    /// <inheritdoc />
    public async Task ConnectAsync(string? host = null, CancellationToken cancellationToken = default)
    {
        CancelReconnect();

        using var lease = await _gate.LockAsync(cancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_tokenLock)
        {
            _connectCts = cts;
        }

        try
        {
            SetStatus(TunnelState.Connecting, null);
            var error = await TryConnectAsync(host, $"{MachineTag}:", cts.Token);
            if (error is not null)
            {
                SetStatus(TunnelState.Faulted, error);
            }
        }
        catch (OperationCanceledException)
        {
            await TearDownConnectionAsync();
            SetStatus(TunnelState.Disconnected, null);
        }
        finally
        {
            // Retired under the lock, so no concurrent CancelConnectInFlight can reach it once it's disposed.
            lock (_tokenLock)
            {
                _connectCts = null;
            }
        }
    }

    // The user-facing reason an ssh session exited, from what it printed (or its exit code when it printed nothing).
    private static string DescribeExit(IProcessSession session, int exitCode) =>
        new ProcessResult(exitCode, string.Empty, session.StandardError).Describe(Ssh);

    /// <inheritdoc />
    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        CancelReconnect();
        CancelConnectInFlight();

        using var lease = await _gate.LockAsync(cancellationToken);
        await TearDownConnectionAsync();
        SetStatus(TunnelState.Disconnected, null);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        CancelReconnect();
        CancelConnectInFlight();

        using var lease = await _gate.LockAsync();
        await TearDownConnectionAsync();
    }

    // Login scripts can print to stdout too, so only the script's own marked lines count.
    private void LogEndedForwards(string output, string host, int port)
    {
        foreach (var line in output.AsSpan().EnumerateLines())
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith(EndedPrefix))
            {
                _logger.LogWarning("Ended a stale reverse forward holding {Host}:{Port} (sshd pid {Pid}).", host, port, trimmed[EndedPrefix.Length..].Trim().ToString());
            }
        }
    }

    private async Task MonitorServerHealthAsync(TunnelConnection connection, int port)
    {
        const int failuresBeforeFault = 2;
        var failures = 0;
        var token = connection.Cts.Token;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(HealthCheckInterval, _timeProvider, token);

                if (await _adbServer.IsRunningAsync(port, token))
                {
                    failures = 0;
                    continue;
                }

                // Ride through a brief outage (a deliberate `RestartAsync` bounces the server for ~1s); only act
                // on a sustained one (the server died and stayed down).
                if (++failures < failuresBeforeFault)
                {
                    continue;
                }

                await OnConnectionLostAsync(
                    connection,
                    "The local adb server stopped.",
                    () => _logger.LogWarning("Local adb server is no longer listening on 127.0.0.1:{Port}.", port));
                return;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task MonitorSshExitAsync(TunnelConnection connection)
    {
        int exitCode;
        try
        {
            exitCode = await connection.ExitTask;
        }
        catch
        {
            exitCode = -1;
        }

        await OnConnectionLostAsync(
            connection,
            $"The tunnel dropped ({DescribeExit(connection.Session, exitCode)}).",
            () => _logger.LogWarning("Tunnel dropped (exit {ExitCode}): {Error}", exitCode, connection.Session.StandardError));
    }

    // A monitor saw the live connection drop on its own (ssh exited, or the local adb server died). Retire it and
    // kick off the reconnect supervisor. Iff this connection is still the current one — the loser of a race (or a
    // user Disconnect, which nulls _connection first under the gate) finds it isn't current and does nothing.
    private async Task OnConnectionLostAsync(TunnelConnection connection, string reason, Action log)
    {
        CancellationTokenSource reconnectCts;

        using (await _gate.LockAsync())
        {
            if (!ReferenceEquals(_connection, connection))
            {
                return;
            }

            _connection = null;
            log();

            reconnectCts = new CancellationTokenSource();
            lock (_tokenLock)
            {
                _reconnectCts = reconnectCts;
            }

            SetStatus(TunnelState.Reconnecting, $"{reason} Reconnecting…");
        }

        await connection.DisposeAsync();
        _ = ReconnectAsync(reconnectCts, connection.Host, connection.ConnectionId);
    }

    // Re-establishes a dropped tunnel to the same host it was connected to (so a one-off host override survives a
    // drop) with a growing backoff, up to MaxReconnectAttempts, before faulting. Runs fire-and-forget; cancelled
    // (and superseded) by a user Connect/Disconnect/Dispose via CancelReconnect. It ends only the dropped
    // connection's own forward: ending any of this machine's would let two instances take the port from each other
    // forever, each reconnect ending the other's tunnel.
    private async Task ReconnectAsync(CancellationTokenSource cts, string host, string lostConnectionId)
    {
        var scope = $"{MachineTag}:{lostConnectionId}";
        var token = cts.Token;
        string? error = null;

        try
        {
            for (var attempt = 1; attempt <= MaxReconnectAttempts; attempt++)
            {
                await Task.Delay(ReconnectBackoff * attempt, _timeProvider, token);

                using (await _gate.LockAsync(token))
                {
                    SetStatus(TunnelState.Reconnecting, $"Reconnecting… (attempt {attempt}/{MaxReconnectAttempts})");
                    error = await TryConnectAsync(host, scope, token);
                }

                if (error is null)
                {
                    return;
                }

                _logger.LogWarning("Tunnel reconnect attempt {Attempt}/{Max} failed: {Error}", attempt, MaxReconnectAttempts, error);
            }

            using (await _gate.LockAsync(token))
            {
                SetStatus(TunnelState.Faulted, $"Lost the tunnel and couldn't reconnect after {MaxReconnectAttempts} attempts. {error}");
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_tokenLock)
            {
                if (ReferenceEquals(_reconnectCts, cts))
                {
                    _reconnectCts = null;
                }
            }

            cts.Dispose();
        }
    }

    private void SetStatus(TunnelState state, string? message)
    {
        _status = new TunnelStatus(state, message);

        if (state == TunnelState.Faulted)
        {
            _logger.LogWarning("Tunnel faulted: {Message}", message);
        }
        else
        {
            _logger.LogInformation("Tunnel {State}{Message}", state, message is null ? string.Empty : $": {message}");
        }

        StatusChanged?.Invoke(this, _status);
    }

    // Tears down the live connection, if any. Callers hold _gate (Connect/Disconnect/Dispose), so this is the one
    // place a connection is retired from the owning side; a monitor retires its own via OnConnectionLostAsync.
    private async Task TearDownConnectionAsync()
    {
        var existing = _connection;
        if (existing is null)
        {
            return;
        }

        _connection = null;
        await existing.DisposeAsync();
    }

    private static string ToMachineTag(string machineName)
    {
        var tag = string.Concat(machineName.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        return tag.Length > 0 ? tag : "host";
    }

    // Runs the full connect sequence (shared by a manual ConnectAsync and the reconnect supervisor). On success,
    // stores the connection, starts the monitors, sets Connected, and returns null. On failure it returns the
    // error message *without* faulting, so the caller decides (a manual connect faults; a reconnect retries).
    // Throws OperationCanceledException if cancelled. Callers hold _gate.
    private async Task<string?> TryConnectAsync(string? host, string cleanupScope, CancellationToken cancellationToken)
    {
        await TearDownConnectionAsync();

        var resolvedHost = string.IsNullOrWhiteSpace(host) ? _settings.TunnelHost : host.Trim();
        if (string.IsNullOrWhiteSpace(resolvedHost))
        {
            return "No remote host configured.";
        }

        var ssh = _executableFinder.FindOnPath(Ssh);
        if (ssh is null)
        {
            return "OpenSSH 'ssh' was not found on PATH.";
        }

        var remotePort = _settings.TunnelRemotePort;
        var localPort = _settings.TunnelLocalPort;
        var forwardSpec = $"{remotePort}:127.0.0.1:{localPort}";

        try
        {
            if (!await _adbServer.EnsureOwnServerAsync(cancellationToken))
            {
                // Still usable if something is listening (checked next) — but it may be a server started outside the
                // app, which a remote `adb kill-server` could take down.
                _logger.LogWarning("Couldn't confirm the local adb server was started by the app, so it may not reject a remote kill-server.");
            }

            // The forward target is the local adb server; if it isn't listening (e.g. start-server couldn't bring
            // it back), the tunnel would be useless — fail now rather than declare a dead-target "connection".
            // This also bounds reconnect: a drop caused by a server that stays down can't loop forever.
            if (!await _adbServer.IsRunningAsync(localPort, cancellationToken))
            {
                return $"The local adb server is not listening on 127.0.0.1:{localPort}.";
            }

            for (var attempt = 1; attempt <= MaxRetries; attempt++)
            {
                _logger.LogInformation("Tunnel attempt {Attempt}/{Max}: clearing stale forwards and remote adb on {Host}, then binding {Forward}", attempt, MaxRetries, resolvedHost, forwardSpec);

                // Bound it: a stalled ssh (slow auth) would otherwise hang this attempt forever — kill it and retry.
                var (completed, prepare) = await Timeouts.TryWithTimeoutAsync(
                    token => _processRunner.RunAsync(ssh, [.. SshConnectOptions, resolvedHost, $"sh -c '{PrepareScript}' remote-adb-prepare {cleanupScope}"], cancellationToken: token),
                    AttemptTimeout,
                    cancellationToken,
                    _timeProvider);

                if (!completed)
                {
                    _logger.LogWarning("Tunnel attempt {Attempt}/{Max}: ssh to {Host} did not respond within {Timeout:N0}s.", attempt, MaxRetries, resolvedHost, AttemptTimeout.TotalSeconds);

                    if (attempt == MaxRetries)
                    {
                        return $"ssh to {resolvedHost} did not respond within {AttemptTimeout.TotalSeconds:N0}s. Check that key-based ssh to the host works non-interactively (try it from a terminal).";
                    }

                    continue;
                }

                if (!prepare!.Success)
                {
                    return $"Could not reach {resolvedHost} over SSH: {prepare.Describe(Ssh)}";
                }

                LogEndedForwards(prepare.StandardOutput, resolvedHost, remotePort);

                var connectionId = NewConnectionId();
                var session = _processRunner.StartSession(
                    ssh,
                    [.. SshConnectOptions, .. ForwardOptions, "-R", forwardSpec, resolvedHost, $"exec sh -c {ForwardScript} {ForwardMarker}:{MachineTag}:{connectionId}"]);
                var exitTask = session.WaitForExitAsync();

                var settled = await Task.WhenAny(exitTask, Task.Delay(SettleWindow, _timeProvider, cancellationToken));
                if (settled == exitTask)
                {
                    // Read the outcome from the awaited exit, before disposal releases the process.
                    var detail = DescribeExit(session, await exitTask);
                    await session.DisposeAsync();
                    _logger.LogWarning("Tunnel bind attempt {Attempt}/{Max} exited early: {Error}", attempt, MaxRetries, detail);

                    if (attempt == MaxRetries)
                    {
                        var error = $"The reverse forward could not bind after {MaxRetries} attempts. {detail}";
                        return session.StandardError.Contains("remote port forwarding failed", StringComparison.OrdinalIgnoreCase)
                            ? $"{error} Port {remotePort} on {resolvedHost} is held by something else, perhaps a tunnel from another computer. Check with `ss -ltn 'sport = :{remotePort}'` on the host."
                            : error;
                    }

                    continue;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    await session.DisposeAsync();
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var connection = new TunnelConnection(session, exitTask, resolvedHost, connectionId);
                _connection = connection;
                SetStatus(TunnelState.Connected, $"Forwarding {resolvedHost}:{remotePort} → 127.0.0.1:{localPort}");
                _ = MonitorSshExitAsync(connection);
                _ = MonitorServerHealthAsync(connection, localPort);
                return null;
            }

            return "The tunnel could not be established.";
        }
        catch (ProcessLaunchException exception)
        {
            return exception.Message;
        }
    }

    // One live tunnel: the ssh session, the task that completes when it exits, the host it reaches and the id tagging
    // its remote forward (both reused by an auto-reconnect), and a CTS bounding the connected phase (cancelled on teardown to stop the health monitor).
    // Disposing kills the session; idempotent because both the owning teardown and a faulting monitor can reach
    // it, though the coordination ensures only one does.
    private sealed class TunnelConnection
    {
        private bool _disposed;

        public TunnelConnection(IProcessSession session, Task<int> exitTask, string host, string connectionId)
        {
            Session = session;
            ExitTask = exitTask;
            Host = host;
            ConnectionId = connectionId;
        }

        public string ConnectionId { get; }

        public CancellationTokenSource Cts { get; } = new();

        public Task<int> ExitTask { get; }

        public string Host { get; }

        public IProcessSession Session { get; }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Cts.Cancel();
            Cts.Dispose();
            await Session.DisposeAsync();
        }
    }
}
