# Share the desktop helpers with DeviceOwner

Remote.Adb and CCSWE.AppManager.DeviceOwner carry copies of the same desktop helpers. Identical apart from namespaces (in `src/Remote.Adb.Desktop/`):

- `Common/Notifications/`: `INotificationService`, `INotificationSink`, `NotificationRequest`, `NotificationSeverity`, `WindowNotificationManagerSink`; `NotificationService` differs by 2 lines.
- `Common/Threading/`: `IDispatcherTimer`, `DispatcherTimerAdapter`, `ITimerFactory`, `DispatcherTimerFactory`.
- `Theming/`: `IThemeApplier`, `ThemeApplier`, `IDensityApplier`, `DensityApplier`. They take the apps' own `AppTheme` and `AppDensity` enums.
- `Common/`: `ConfirmDialog`, `ConfirmDialogViewModel`, `ConfirmDialogWindow.axaml.cs`; `IConfirmDialog`, `DialogHost` and `ConfirmDialogWindow.axaml` differ slightly.

Core has more that differ further (`ProcessRunner`, `ExecutableLocator`, the settings store, `AdbOutputParser`). Leave them out of the first step.

## Steps

1. Pick the home. Recommended: a new package in `ccswe-avalonia` for app-side helpers that aren't hosting or theme, so neither app references the other. Alternatives: the appliers in CCSWE.Avalonia.Material (they already set `MaterialTheme` properties), the rest in the new package.
2. Check whether CCSWE.Avalonia.Material's dialog host (`Dialogs/DialogHost.cs`, internal today) can replace the apps' `ConfirmDialog` and `DialogHost` instead of moving them.
3. Move the identical files with their tests (`Remote.Adb.Desktop.UnitTests`: `FakeTimerFactory` and the notification and theming tests). Replace the app enums in the appliers with `ThemeVariant` and `DensityStyle`, mapped in each app.
4. Release the package, then switch Remote.Adb and DeviceOwner to it and delete their copies. DeviceOwner's side: its `docs/tasks/shared-desktop-helpers.md`.
