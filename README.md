# NekoBox

NekoBox is a Dalamud plugin for multiboxing. A host creates a lobby, others join it with a code, and the host can send chat commands to every member who allows them.

| Command | What it does |
|---|---|
| `/nekobox` | Opens the lobby window |
| `/nekobox s /p hello` | Host only: every other member enters `/p hello` in chat |
| `/nekobox wait 2.2` | Host only: waits 2.2 seconds before sending the next command (60 at most) |
| `/nekobox autofollow First Last` | Follows that nearby player until you stop it. Add `@World` if two share a name |
| `/nekobox autofollow target` | Follows the player you have targeted |
| `/nekobox autofollow off` | Stops following |

`/nb` is short for `/nekobox`. Sending works in game macros too.

Auto-follow needs the MappingTheRealm plugin. It stops moving within the distance set in Settings (0.1 to 30 yalms) and moves again when the player does. To have members follow someone, use `/nb s /nb autofollow First Last`. `/nb` is on the default allowed list; anyone who has saved settings before may need to add it. With `target`, each member follows whoever they have targeted themselves.

It uses the server at `https://nekobox-iwn7.onrender.com` unless you change it in Settings. To run your own, see below.

## Run the server on your PC

By default the server accepts connections only from the PC it runs on. A Cloudflare tunnel makes it reachable from the internet without opening router ports.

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

## Host your own server on Render

Render's free plan gives the server a fixed HTTPS address, so it needs no tunnel or PC left on. `render.yaml` holds the settings.

1. Push this repository to GitHub.
2. At https://dashboard.render.com, choose New > Blueprint and connect the repository.
3. Apply it, then open the `nekobox` service and copy its `https://….onrender.com` address.
4. Everyone enters that address under Settings > Server address.

The free server sleeps after 15 minutes without traffic, so the first connection after that can take about a minute. Render may also restart it at any time, which closes all lobbies. Pushing a change to the server or `NekoBox.Common` redeploys it, which closes them too.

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

The GitHub Actions workflow builds on pushes to `master` and can also be run manually to produce a downloadable build artifact. To publish the package to the plugin repository, push a commit to `master` with `[PUSH]` in its commit message. Publishing requires a repository secret named `PAT` with write access to `nucode1498/MyDalamudPlugins`. The workflow also updates the version and description in that repository's `pluginmaster.json`. Raise `<Version>` in `NekoBox/NekoBox.csproj` first, or Dalamud will not offer the update.
