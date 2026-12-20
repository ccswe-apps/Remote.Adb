# Contributing

Issues and pull requests are welcome. For anything bigger than a fix, please open an issue first to agree on the approach. Planned work is in [docs/ROADMAP.md](docs/ROADMAP.md).

## Build and test

You need the .NET SDK version in `global.json`.

```bash
dotnet build src/Remote.Adb.slnx -c Release
dotnet test src/Remote.Adb.slnx
dotnet test src/Remote.Adb.slnx --filter "FullyQualifiedName~ClassName"   # one test class
```

**Before you run the app**, point it at scratch settings: `REMOTE_ADB_SETTINGS=<scratch file>`. With your real settings, a launch can open your SSH tunnel, which kills `adb` on the remote host. **Connect** and **Restart adb** also stop the `adb` server on your machine; `ANDROID_ADB_SERVER_PORT=<unused port>` keeps them away from it.

[docs/wslg-gui-debugging.md](docs/wslg-gui-debugging.md) shows how to run the app with a fake Android SDK and take screenshots, under WSLg or without a display.

## Conventions

- [docs/dotnet-conventions.md](docs/dotnet-conventions.md): C# style and test layout.
- [README.md](README.md#development): projects, architecture, adding a screen and releasing.
- [CLAUDE.md](CLAUDE.md): this project's design rules and the SSH and adb behavior behind them. They apply to everyone, not only to AI tools.

## Pull requests

- One change per pull request, with a title and description that say what changes.
- Add or update tests for changed behavior.
- For a UI change, run the app and include a screenshot. A build doesn't catch a missing resource or a broken layout.
- CI builds and runs every test. On a first pull request it starts once the maintainer approves the run.
