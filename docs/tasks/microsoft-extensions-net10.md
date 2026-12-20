# Microsoft.Extensions on .NET 10

The app targets `net10.0` (`src/Directory.Build.props`), but `src/Directory.Packages.props` takes the `Microsoft.Extensions.*` packages from .NET 11. DeviceOwner and the CCSWE.Avalonia libraries stay on the target framework's major.

1. Set the `Microsoft.Extensions.*` versions in `src/Directory.Packages.props` to the latest 10.x on nuget.org.
2. In `.github/dependabot.yml`, ignore their major updates, as DeviceOwner's does, with a comment that they follow the .NET major.
3. Build and run the tests; check for API that only exists in 11.
4. When the app moves to .NET 11, lift the pin and the ignore together.
