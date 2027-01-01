# NekoBox

A Dalamud (FFXIV) plugin for multiboxing over the internet. A host creates a lobby, other people join with a code, and the host sends slash commands that members' clients run. Distributed through a custom plugin repository, not the official Dalamud one.

**Status:** lobby, approval and command relay work in tests and in a first in-game try by the user (2026-12-27). The live server is `https://nekobox-iwn7.onrender.com`, on Render's free plan in Virginia, and is the plugin's default. Pushing server or shared code to `master` redeploys it and closes open lobbies. It can also run on a PC behind a Cloudflare tunnel (see README).

## Layout

- `NekoBox/`: the plugin. `Lobby/LobbyClient.cs` is the network client (keep it free of Dalamud types, the tests compile it), `Lobby/CommandRunner.cs` runs the host's commands, `AutoFollow*.cs` follows a party member over IPC: MappingTheRealm calculates paths, which are walked through the legacy `vnavmesh.Path.*` calls it still answers, because a new route of its own stops movement before starting. When they are out of sight, far away or unreachable, it asks the member's client for their location (`Lobby/LocationSharing.cs` answers, to party members only) and runs `/mtr travel`; MappingTheRealm refuses other movement until that ends. `TrapAvoidance.cs` gives Palantir's possible deep dungeon traps to MappingTheRealm as avoidance areas, and `TrapRooms.cs` groups them into rooms. `MobAvoidance.cs` watches every route MappingTheRealm follows in a deep dungeon and replaces those that would enter a mob's aggro area, with a path `SafePath.cs` finds on MappingTheRealm's walkable grid. Its own avoidance areas are no use for that: four per path, no way out from inside one, and a new one ends the route. `PalantirMobs.cs` reads the mob list out of Palantir by reflection, as it has no IPC for it. Keep `TrapRooms.cs`, `AggroArea.cs` and `SafePath.cs` free of Dalamud types, the tests compile them. `Windows/` is the UI.
- `NekoBox.Common/`: the protocol shared by plugin and server (hub interfaces, records, join codes, command validation).
- `Data/cat.png`: the window background, embedded in the plugin. `Data/cat-small.png` is a 40 pixel copy for the server info bar (`Windows/ServerBarIcon.cs`). The plugin list icon is a separate copy in `MyDalamudPlugins`.
- `NekoBox.Server/`: ASP.NET Core SignalR server. `LobbyStore.cs` holds all lobby rules in memory, `LobbyHub.cs` exposes them.
- `NekoBox.Server.Tests/`: store tests, plus end-to-end tests using the real client and server.
- `.github/workflows/`: `build.yml` (build and publish), `pr-build.yml` (PR build). Neither runs the tests.

## Build

Needs a .NET 10 or later SDK and a Dalamud dev install at `%APPDATA%\XIVLauncher\addon\Hooks\dev`, which XIVLauncher creates.

```powershell
dotnet build NekoBox.slnx -c Release
dotnet test --project NekoBox.Server.Tests
dotnet run --project NekoBox.Server -c Release    # http://localhost:5210; see README for the tunnel
```

- The package (`latest.zip` and `NekoBox.json`) lands in `NekoBox/bin/x64/Release/NekoBox/` for solution builds, but in `NekoBox/bin/Release/NekoBox/` when building the csproj directly. CI expects the `x64` path.
- Tests cover the server, network client, `TrapRooms`, `AggroArea` and `SafePath` only. The UI, `CommandRunner`, `TrapAvoidance` and `MobAvoidance` have to be checked in game, so say so when a change to them has only been compiled.

## Lobby design

- Clients send calls (`ILobbyHub`) and learn the results only from callbacks (`ILobbyClient`). Each `LobbyState` is a full snapshot for one recipient; clients drop any that is not newer than what they have.
- A client identifies itself with a random session key, sent as the bearer token. Treat it as a password: never log it or send it to other members, who see a separate public id.
- A dropped member keeps their place for `Protocol.ReconnectGrace`. The lobby closes when the host leaves or runs out of that time.
- The server listens on loopback unless `Hosted` is true, which the `Dockerfile` sets. It rate limits hub connections by `CF-Connecting-IP`, which is only trustworthy behind Cloudflare: the tunnel and Render both are (Render checked 2026-12-28). For any other host, compare `/ip` with your real address.
- `/` is the health check. Keep it outside the rate limit, or Render will restart the server.
- Lobbies are in memory, so run exactly one instance. Every restart or deploy closes them.
- NekoBox has its own server. Do not point it at `meow.puni.sh`, the MeowNET plugin's server, without the user's say-so.
- Plugin and server share `NekoBox.Common`, so a protocol change means updating both together. There is no version check yet.

## Publishing

- A push to `master` with `[PUSH]` in a commit message publishes the package to `plugins/NekoBox` in `nucode1498/MyDalamudPlugins`. Never put `[PUSH]` in a commit message unless the user asks for a release.
- The same commit updates the NekoBox entry in `pluginmaster.json`, the index Dalamud reads, from the built manifest. Icon and download links there are kept as they are.
- For a release, bump `<Version>` in `NekoBox.csproj`, or Dalamud will not offer the update.
- Manifest fields live in `NekoBox.csproj`; `NekoBox.json` is generated.
- `InternalName` comes from the assembly name. Do not rename the assembly.

## Dalamud

Docs: https://dalamud.dev/ (API changes per version: https://dalamud.dev/versions/). The API changes between versions, so check the docs or the installed assemblies instead of relying on memory.

- Uses `Dalamud.NET.Sdk/15.0.0`: API level 15, .NET 10. The SDK supplies the Dalamud, ImGui, Lumina and ClientStructs references.
- Prefer Dalamud services, then FFXIVClientStructs, and raw signatures or hooks only as a last resort.
- Services are static `[PluginService]` properties on `Plugin`.
- Touch game state only on the framework thread. From network callbacks or tasks, use `IFramework.RunOnFrameworkThread`. Never block that thread or `Draw()` on I/O.
- Undo everything in `Dispose()`: event handlers, commands, windows, hooks, connections. Plugins are reloaded without restarting the game.
- ImGui is `Dalamud.Bindings.ImGui`. Use `ImRaii` for scoped calls and multiply pixel sizes by `ImGuiHelpers.GlobalScale`.
- Log through `Plugin.Log` (view with `/xllog`).

## Remote commands

A received command runs as the player, and lobbies include other people, so treat every network message as untrusted. Keep these protections:

- The host approves each joiner. Pending members see no member list and get no commands.
- The server checks that the sender is the host and that the text is one slash command.
- Each member opts in (`RunHostCommands`, off by default) and has an allowed list. Never widen these defaults without asking the user.
- The client validates again, sanitises, rate limits and logs before running anything.
- Share no more character data than a feature needs. Today that is name and home world, plus zone and position, sent only to a lobby member in the same party who asks. Never log locations.

## Conventions

- Follow `.editorconfig`: 4 spaces, LF, braces on their own line, `var` preferred, camelCase private fields without an underscore.
- Keep `README.md` in step with changes to commands, build or publishing.
