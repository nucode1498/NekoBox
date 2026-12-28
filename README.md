# NekoBox

NekoBox is a Dalamud plugin with a main window, configuration window, and `/nekobox` slash command.

## Build

Requirements: .NET 10 SDK, Dalamud, and the game installed through XIVLauncher.

Build a Release plugin package with:

```powershell
dotnet build NekoBox.slnx --configuration Release
```

The plugin assembly is `NekoBox/bin/x64/Release/NekoBox.dll`. The Dalamud package, including `latest.zip`, is created under `NekoBox/bin/x64/Release/NekoBox/`.

## Publish

The GitHub Actions workflow builds on pushes to `master` and can also be run manually to produce a downloadable build artifact. To publish the package to the plugin repository, push a commit to `master` with `[PUSH]` in its commit message. Publishing requires a repository secret named `PAT` with write access to `nucode1498/MyDalamudPlugins`.
