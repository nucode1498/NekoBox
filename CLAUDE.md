# NekoBox

A Dalamud (FFXIV) plugin for multiboxing over the internet. A host creates a lobby, other people join with a code, and the host sends slash commands that members' clients run. Distributed through a custom plugin repository, not the official Dalamud one.

**Status:** lobby, approval and command relay work in tests and in a first in-game try by the user (2026-12-27). The live server is `https://nekobox-iwn7.onrender.com`, on Render's free plan in Virginia, and is the plugin's default. Pushing server or shared code to `master` redeploys it and closes open lobbies. It can also run on a PC behind a Cloudflare tunnel (see README).

## Layout

- `NekoBox/`: the plugin. `Lobby/LobbyClient.cs` is the network client (keep it free of Dalamud types, the tests compile it), `Lobby/CommandRunner.cs` runs the host's commands, `Windows/` is the UI.
- `NekoBox.Common/`: the protocol shared by plugin and server (hub interfaces, records, join codes, command validation).
- `Data/cat.png`: the window background, embedded in the plugin. The plugin list icon is a separate copy in `MyDalamudPlugins`.
- `NekoBox.Server/`: ASP.NET Core SignalR server. `LobbyStore.cs` holds all lobby rules in memory, `LobbyHub.cs` exposes them.
- `NekoBox.Server.Tests/`: store tests, plus end-to-end tests using the real client and server.
- `MeowNET/`, `MeowNET.csproj`, `Properties/`: ILSpy output of MeowNET 0.0.0.2. Local reference only: gitignored and not in the solution, so absent from a fresh clone. See below.
- `.github/workflows/`: `build.yml` (build and publish), `pr-build.yml` (PR build). Neither runs the tests.

## Build

Needs a .NET 10 or later SDK and a Dalamud dev install at `%APPDATA%\XIVLauncher\addon\Hooks\dev`, which XIVLauncher creates.

```powershell
dotnet build NekoBox.slnx -c Release
dotnet test --project NekoBox.Server.Tests
dotnet run --project NekoBox.Server -c Release    # http://localhost:5210; see README for the tunnel
```

- The package (`latest.zip` and `NekoBox.json`) lands in `NekoBox/bin/x64/Release/NekoBox/` for solution builds, but in `NekoBox/bin/Release/NekoBox/` when building the csproj directly. CI expects the `x64` path.
- Tests cover the server and network client only. The UI and `CommandRunner` have to be checked in game, so say so when a change to them has only been compiled.
- Name the solution explicitly: a local `MeowNET.csproj` in the root makes a bare `dotnet build` ambiguous.
- Do not add `MeowNET.csproj` to the solution. It does not compile, and its default globs also pull in every other project's `.cs` files.

## Lobby design

- Clients send calls (`ILobbyHub`) and learn the results only from callbacks (`ILobbyClient`). Each `LobbyState` is a full snapshot for one recipient; clients drop any that is not newer than what they have.
- A client identifies itself with a random session key, sent as the bearer token. Treat it as a password: never log it or send it to other members, who see a separate public id.
- A dropped member keeps their place for `Protocol.ReconnectGrace`. The lobby closes when the host leaves or runs out of that time.
- The server listens on loopback unless `Hosted` is true, which the `Dockerfile` sets. It rate limits hub connections by `CF-Connecting-IP`, which is only trustworthy behind Cloudflare: the tunnel and Render both are (Render checked 2026-12-28). For any other host, compare `/ip` with your real address.
- `/` is the health check. Keep it outside the rate limit, or Render will restart the server.
- Lobbies are in memory, so run exactly one instance. Every restart or deploy closes them.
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

## MeowNET reference

Read it to understand the approach, then write NekoBox's own implementation. Its manifest names `https://github.com/PunishXIV/MeowNET`, which returned 404 on 2026-12-27, and no licence was found. This repo is public and AGPL-3.0, so do not copy MeowNET code into `NekoBox/` or commit the decompiled files unless the user confirms they have permission.

How it works:

- **Transport** (`Network.cs`): a SignalR client connected to `https://meow.puni.sh/hub`, a third-party server. A random per-session key is the access token. It reconnects with backoff and rejoins the lobby by code.
- **Lobby:** the host calls `Create` and gets a join code; others call `Join`. The server broadcasts `RosterChanged` and `LobbyClosed`. The UI shows a maximum of 24 members.
- **Status** (`Plugin.cs`): each client polls once a second and sends changes: name, content ID, worlds, territory, position, job. Position-only changes are throttled.
- **Commands** (`Chat.cs`): the host sends `RunCommand`; the other members receive `CommandRunning`, hop to the framework thread, sanitise the text and submit it with `UIModule.ProcessChatBoxEntry`. Only a single line starting with `/` is accepted, so plain text needs a channel command such as `/p hello`. The host does not run it.
- **Party** (`Party.cs`): the host invites members through `InfoProxyPartyInvite`. Members auto-accept the `SelectYesno` prompt only within 30 seconds and only if the inviter's name and home world match the host.

Not in this repo: the server, and `MeowNET.Common` (`Roster`, `RosterMember`, `MemberStatus`, `Position`, `JoinCode`, `ChatCommand`), which was referenced as a DLL and not decompiled.

NekoBox has its own server. Do not point it at `meow.puni.sh` without the user's say-so.

## Remote commands

A received command runs as the player, and lobbies include other people, so treat every network message as untrusted. Keep these protections:

- The host approves each joiner. Pending members see no member list and get no commands.
- The server checks that the sender is the host and that the text is one slash command.
- Each member opts in (`RunHostCommands`, off by default) and has an allowed list. Never widen these defaults without asking the user.
- The client validates again, sanitises, rate limits and logs before running anything.
- Share no more character data than a feature needs. Today that is name and home world.

## Conventions

- Follow `.editorconfig`: 4 spaces, LF, braces on their own line, `var` preferred, camelCase private fields without an underscore.
- Keep `README.md` in step with changes to commands, build or publishing.
