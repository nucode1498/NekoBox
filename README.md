# NekoBox

NekoBox is a Dalamud plugin for multiboxing. A host creates a lobby, others join it with a code, and the host can send chat commands to every member who allows them. Open it in game with `/nekobox`.

It needs a NekoBox server that all players can reach. The server is in this repository.

## Run the server

The server accepts connections only from the PC it runs on. A Cloudflare tunnel makes it reachable from the internet without opening router ports.

Install the tunnel program once:

```powershell
winget install --id Cloudflare.cloudflared
```

Then run each of these in its own terminal, and keep both open:

```powershell
dotnet run --project NekoBox.Server -c Release
cloudflared tunnel --url http://localhost:5210
```

`cloudflared` prints an address like `https://some-words.trycloudflare.com`. Everyone, including the host, enters it under Settings > Server address. The address changes each time `cloudflared` restarts. A permanent one needs a domain on Cloudflare and a named tunnel.

Lobbies are kept in memory, so restarting the server closes them.

## Safety

- The host must approve each person who asks to join. Names are self-reported, so check who is asking.
- Members ignore the host's commands until they turn on "Run commands the host sends". Even then, only commands on their allowed list run, unless they choose to allow any.
- The server sees character names, home worlds and commands, and could send commands itself. Only use a server run by someone you trust.

## Build and test

Requirements: .NET 10 SDK or later, Dalamud, and the game installed through XIVLauncher.

```powershell
dotnet build NekoBox.slnx --configuration Release
dotnet test --project NekoBox.Server.Tests
```

The Dalamud package, including `latest.zip`, is created under `NekoBox/bin/x64/Release/NekoBox/`.

## Publish

The GitHub Actions workflow builds on pushes to `master` and can also be run manually to produce a downloadable build artifact. To publish the package to the plugin repository, push a commit to `master` with `[PUSH]` in its commit message. Publishing requires a repository secret named `PAT` with write access to `nucode1498/MyDalamudPlugins`.
