# Stale tunnel forward blocks reconnect

A lost tunnel can leave its reverse forward bound on the remote host. Observed 2026-12-07 on blaine:
- The 2026-12-06 tunnel's `sshd-session` (`ssh -N -R 5037:127.0.0.1:5037`, no tty) outlived the Windows side and kept listening on 5037 (127.0.0.1 and [::1]).
- Remote adb clients connected to it and hung, `adb devices` included.
- Every reconnect failed: `remote port forwarding failed for listen port 5037` after 3 attempts.
- The `pkill -x adb` step doesn't touch the old `sshd-session`.
- Killing that `sshd-session` on blaine freed the port, and Remote.Adb could reconnect.

## Steps
1. `TunnelService` (`src/Remote.Adb.Core/Tunnel/TunnelService.cs`, the forward session at the `StartSession` call with `ExitOnForwardFailure=yes`):
   - add `-o ServerAliveInterval=15 -o ServerAliveCountMax=3`, so a dead connection ends the client;
   - extend the `-R` argument assertion in `TunnelServiceTests` to cover them.
2. Server side: `ClientAliveInterval 15` and `ClientAliveCountMax 3` in sshd, so the remote end drops a forward whose client is gone.
   - The connection then ends within about 45 s, and its listener goes with it.
   - For blaine this belongs in `midworld-internal/infra` (Ansible), not here; the README's remote-host setup should name it.
3. Recovery when the bind still fails:
   - before the forward, check the remote port with `ss -ltn 'sport = :<port>'`;
   - when it's taken, end the user's own stale `-N` sshd sessions. Name them by their `sshd-session: <user>` without a tty (the `-R` isn't visible in their command line), and never touch the session running the check;
   - or report the stale listener with the command to clear it, rather than three failed attempts.
   - Decide which; ending a session the app can't prove is its own is riskier.
4. Tests:
   - a fake runner where the bind fails until a stale session is cleared;
   - the keepalive options are present.
