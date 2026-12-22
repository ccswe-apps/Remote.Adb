# CLAUDE.md

Guidance for working in this repository. Before changing code, read [CONTRIBUTING.md](CONTRIBUTING.md) (building, running the app safely, pull requests) and [docs/dotnet-conventions.md](docs/dotnet-conventions.md) (C# and tests). Projects and architecture: [README.md](README.md#development).

# Project

A cross-platform desktop app to manage ADB (Android Debug Bridge) connections to a remote development server. The end goal is to unify, in one GUI, the workflows previously scattered across manual scripts and steps:

1. **SSH port forwarding** — open a reverse tunnel so a Windows-side `adb` server is reachable from the remote dev host (the remote's `adb` talks to `127.0.0.1:5037`, forwarded back to the local server).
2. **Emulator management** — start, manage, and create Android emulators.
3. **Remote device connection** — connect to Android devices over the network (e.g. Wi-Fi).

All functionality lives in `Remote.Adb.Core`, behind two thin front-ends: a desktop GUI (`Remote.Adb.Desktop`, Avalonia and MVVM) and a CLI (`Remote.Adb.Console`). All three pillars have landed; `docs/ROADMAP.md` has what's next.

## Roadmap & tasks

Planning lives in `docs/`, not here — consult it before starting work, and keep it current as milestones land. **`docs/` tracks future work only**: completed work is evidenced in git history and the code itself, so it is *not* archived here.

- `docs/ROADMAP.md` — vision, the three pillars, and a milestone table of **planned** work in priority order (the source of truth for what's next).
- `docs/tasks/<name>.md` — per-milestone breakdowns with checklists and verification notes. Named by topic, **not numbered** (priority/order lives in the ROADMAP, which links to them).

When a milestone lands, **delete its task doc and remove its ROADMAP row** — don't leave a ✅. Where a task doc and the code disagree, the code wins and the doc needs reconciling.

## Reference: SSH/adb constraints

Hard-won knowledge the tunnel and adb code preserve.

**The tunnel (`TunnelService`):**

- The reverse tunnel is `ssh -n -o ExitOnForwardFailure=yes -o ServerAliveInterval=15 -o ServerAliveCountMax=3 -R <remote>:127.0.0.1:<local> <host> exec sh -c '<sleep loop>' remote-adb-forward:<machine>:<id>` (ports from `TunnelRemotePort`/`TunnelLocalPort` in `SettingsModel`). `ExitOnForwardFailure` turns a silent bind failure into a visible non-zero exit.
- Kill the remote `adb` with `pkill -x adb`, **not** `adb kill-server` — `kill-server` does a localhost network round-trip that can hang on a stale/forwarded `127.0.0.1:5037`.
- Use the literal `127.0.0.1` (not `localhost`) for the forward target — Windows OpenSSH may resolve `localhost` to IPv6 `::1`, but the Windows `adb` server binds only IPv4, causing refused connections.
- A remote IntelliJ Android plugin respawns `adb` on Gradle sync and races the bind — hence the kill-then-bind-then-retry loop.
- The forward runs a tagged remote command instead of `-N`. The remote `sshd-session` that owns the listener is non-dumpable, so `ss -p` can't name its pid; the tagged `sh` (a direct child of it) is how the app finds its own forward again. The loop exits once its parent `sshd` is gone. `ServerAlive*` ends a dead connection within ~45 s so the tunnel reconnects instead of looking healthy.
- Before binding, the app ends a **stale forward** (a lost tunnel whose server side lingers, holding the port): a user connect ends every forward tagged with this machine; an auto-reconnect ends only the dropped connection's own — ending any of this machine's would let two instances take the port from each other forever. Other computers' tunnels and a manual `ssh -R` are never touched; when one holds the port, the fault says so.
- Remote commands run as `sh -c '…'` (the login shell may be fish or csh) and match process command lines with `case` globs — never a `pgrep -f` regex, where a stray `|` matches every process.

**The local adb server (`Adb/`):**

- **Every adb invocation goes through `IAdbRunner`** — never `IProcessRunner` with `IAndroidSdk.AdbPath` (`AdbInvocationGuardTests` enforces it). Any adb command can start the server, so the runner gives every one the same environment: `ADB_REJECT_KILL_SERVER=1`, which makes a server the app starts refuse a `kill-server` — including one a version-mismatched remote adb sends through the tunnel.
- Because the app's servers reject kills, the app stops the server by **killing its process** (`IAdbServerProcesses`: the process listening on the server's port, only if it's named `adb`), never `adb kill-server`.
- A newer local adb (SDK upgrade, a different adb on PATH) can't replace a stale server that rejects its kill; the runner detects that (`doesn't match this client` / `rejected by remote server`), kills the server process, and retries once.
- A server started outside the app (Android Studio, a terminal) lacks the variable, so connecting the tunnel replaces it (`IAdbServerService.EnsureOwnServerAsync`). The runner knows the app started the server because adb reports `daemon started successfully`.
- The adb server's port is `ANDROID_ADB_SERVER_PORT` or 5037 (`IAdbRunner.ServerPort`) — not the tunnel's configurable local port.

**Wireless devices (`Adb/Wireless/`):**

- Everything goes through the **local** adb server — the one the tunnel exposes — so a device connected here is also visible to the remote host's adb. mDNS discovery and QR pairing need this machine on the phone's LAN with UDP 5353 allowed for `adb` through the firewall; adb's discovery is IPv4-only.
- `adb connect` **exits 0 even when it fails** — classify by the message (test `already connected to` before `connected to`). `adb mdns check` also exits 0 when discovery is off (available only if the output starts with `mdns daemon version`). `adb pair` failures mostly surface as a generic `error: protocol fault …`, and it blocks with no timeout of its own.
- Pass the pairing code on **stdin** (`adb pair <addr>` with no code prompts for it), never as an argument, so it stays out of logs and the process list. A QR code's password is just a pairing code; its service name and password use `[A-Za-z0-9]` only.
- After pairing, adb auto-connects by the device's guid (= its `_adb-tls-connect` mDNS instance name) only if it has already seen that announcement — `PairAsync` connects explicitly when it hasn't.
- An Android 11+ device's connect port changes every time Wireless debugging is toggled, so TLS connect addresses aren't remembered for reconnects — only addresses typed by hand and legacy `adb tcpip` devices (port 5555) are.
- Switching a USB device to Wi-Fi: read its address **before** `adb tcpip` (adbd restarting drops the USB link) and only from a `wlan*` interface (never mobile data or a VPN), then retry the connect briefly.
- Disconnecting an mDNS-connected device may not stick: adb's mDNS auto-connect can reconnect it.

## Git Commits

Do not include co-author trailers or any mention of Claude in commit messages.

## Target framework

The SDK is pinned to .NET 10 in the root `global.json` (`rollForward: latestMinor`), and Dependabot ignores major updates of `Microsoft.Extensions.*`, which follow the .NET major. Lift both together when the app moves to .NET 11.

## Design rules

- **View models and services stay UI-free.** Anything that would touch an Avalonia control or threading primitive (`WindowNotificationManager`, `DispatcherTimer`, `TopLevel`, `Dispatcher`) goes behind an interface in the relevant `Common/` folder, with a UI-side adapter that owns the Avalonia type and the UI-thread marshaling: `ITimerFactory`, `INotificationSink`, `IUiDispatcher`. View models stay testable with plain NUnit and Moq.
- **Feature folders.** Views, view models and services live together in a feature folder; `Common/` holds only what several features use.
- **Small views.** A page is a thin shell over single-purpose `UserControl`s (a list, a row card, a detail pane), even when a piece is used once.
- **Scrolling.** Put the page inset on the scrolled content's `Margin`, never on the `ScrollViewer` or a container around it, or the scrollbar floats off the panel edge. The `ScrollViewer` needs a bounded height, such as a `Grid` `*` row: in a `StackPanel` or an `Auto` row it never scrolls.
- **Cards.** The elevated card's outline is one style in `App.axaml`; don't set a border on a card.
- **One runner per external tool**, so environment, logging and recovery live in one place: `IAdbRunner` for adb. Don't call `IProcessRunner` with a tool path a runner already owns.
- **Logging.** `ProcessRunner` logs every external command, so callers don't log a tool's failure again. Wrap routine, automatic work (list polling, launch waits) in `CommandLogScope.Background()`, which logs at Debug and stays out of the log panel.
- **Timeouts.** Bounded external calls use `Timeouts.TryWithTimeoutAsync`, not a hand-rolled linked token. User-facing text for a failed process comes from `ProcessResult.Describe(tool)`.
- **Core's public surface** is what the front-ends program against: service interfaces, models, enums and the `AddRemoteAdb…` entry points, marked `[PublicAPI]` with XML docs (CI fails without them). Implementations, and interfaces only Core uses, are `internal`; the front-ends and tests reach them through `InternalsVisibleTo`.
- **Parsing.** The `*OutputParser` types show the span style: `source.AsSpan()` once, `EnumerateLines()`, and `ToString()` only on values that are kept. Reading process output as spans is a separate, larger change; don't start it in passing.
- **Language.** Explicit constructors for classes, primary constructors for records. Locks are `System.Threading.Lock`.

## Tests

- Shared helpers are in `Remote.Adb.Testing`: `LoggerFake`, `RecordingLogger` (to assert on logs), `AdbRunnerMock`, `ProcessRunnerMock`, `FakeProcessSession`, `FakeTimeProvider` and `AdvanceUntilCompleteAsync`. Helpers for one test project stay in its `Fakes/`. Before writing a mock setup a second time, add it to a shared helper.
- **No real time, sockets or processes.** Inject `TimeProvider` and drive it with `FakeTimeProvider`; put network probes and process enumeration behind an interface. Timing knobs are `internal TimeSpan` properties the test sets. The few tests that need a real process (`ProcessRunnerTests`) stay fast and cross-platform.
- Shared fixture members on the outer class are `private protected`, because they usually expose `internal` types.
- Test seams are `internal` members, not public API added for tests.
- Group related assertions in `Assert.Multiple`.
