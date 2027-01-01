# NekoBox

NekoBox is a Dalamud plugin for multiboxing. A host creates a lobby, others join it with a code, and the host can send chat commands to every member who allows them.

| Command | What it does |
|---|---|
| `/nekobox` | Opens the lobby window |
| `/nekobox s /p hello` | Host only: every other member enters `/p hello` in chat |
| `/nekobox wait 2.2` | Host only: waits 2.2 seconds before sending the next command (60 at most) |
| `/nekobox autofollow First Last` | Follows that party member until you stop it. Add `@World` if two share a name |
| `/nekobox autofollow target` | Follows the player you have targeted |
| `/nekobox autofollow off` | Stops following |

`/nb` is short for `/nekobox`. Sending works in game macros too. The cat in the server info bar opens and closes the lobby window too. You can hide it in Dalamud's own settings, under Server Info Bar.

Auto-follow needs the MappingTheRealm plugin. It stops moving within the distance set in Settings (0.3 to 15 yalms, but never closer than 2 outside instances) and moves again when the player does. It mounts as soon as they start to (using the mount picked in Settings, or Mount Roulette), flies when they fly, dismounts once it has caught up with them on foot, and sprints when they are sprinting on the move, or when further behind than 15 yalms. To have members follow someone, use `/nb s /nb autofollow First Last`. `/nb` is on the default allowed list; anyone who has saved settings before may need to add it. With `target`, each member follows whoever they have targeted themselves.

It only follows members of your own party, and not in a cross-world party. When the one you follow is out of sight, more than 100 yalms away, or cannot be reached on foot, auto-follow asks their NekoBox where they are, over the lobby, and goes there with `/mtr travel`. It leaves that journey alone for 10 seconds, then follows as usual if they are close enough, or asks again. This needs both of you approved in the same lobby, on a NekoBox version that has it. Each of these can be turned off in Settings:

- **Cross-zone travel:** travels to them when they are in another zone.
- **Long-distance travel:** travels to them when they are too far away in the same zone.

MappingTheRealm picks the route, including any teleport, and uses the mount and teleport options in its own settings. It does not travel to housing districts this way, and nobody answers from inside a duty. Teleports cost gil. If they cast Teleport while in sight, auto-follow waits, then accepts a teleport offer that appears within 3 seconds of the cast ending, and carries on following as soon as it arrives. This recognises the offer by the word "teleport", so it works on an English game client only.

In deep dungeons, NekoBox has MappingTheRealm route around the possible traps that Palantir knows of. This needs both plugins, and affects every route MappingTheRealm plans, not only auto-follow's:

- It covers traps within 50 yalms, which can be changed in Settings, and moves along with you. Auto-follow finds a new path each time. Other routes, such as `/mtr`, keep the path they started with, so keep those short.
- The room a floor starts in is left out, and so is the rest of a room once its trap is triggered. After Sight or Safety, only traps in view count.
- MappingTheRealm rounds four traps per route at most. Past that, or when a trap covers the only way, it walks straight through.

NekoBox also keeps MappingTheRealm's movement in deep dungeons away from mobs that are not fighting, whether auto-follow or something else started it. This can be turned off in Settings:

- Paths stay at least 0.5 yalms outside the sight and proximity areas that Palantir draws, whether or not it is set to draw them. NekoBox replaces a path that would enter one. When there is no other way, it stops and carries on once there is. Move your character to cancel.
- Once auto-follow has caught up and you stand still, it also steps out of an area that reaches you, such as a patrol's. It does not do so in combat or while casting.
- Near sound-aggro mobs, the character walks instead of running, also when you move it yourself or are in combat.
- A `/mtr travel` route that has to be replaced ends at the same place, but anything it was going to do there is left out.
- Only movement through MappingTheRealm is covered, so not BossMod's, nor your own.
- The areas come from Palantir's internal list of mobs, so an update of Palantir can break this. NekoBox says so in chat if it does.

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
- NekoBox tells others in your party who are in the same lobby which zone you are in and where, when their auto-follow asks. The server passes this on and does not keep it.
- The server sees character names, home worlds, commands and those locations, and could send commands itself. Only use a server run by someone you trust.

## Build and test

Requirements: .NET 10 SDK or later, Dalamud, and the game installed through XIVLauncher.

```powershell
dotnet build NekoBox.slnx --configuration Release
dotnet test --project NekoBox.Server.Tests
```

The Dalamud package, including `latest.zip`, is created under `NekoBox/bin/x64/Release/NekoBox/`.

## Publish

The GitHub Actions workflow builds on pushes to `master` and can also be run manually to produce a downloadable build artifact. To publish the package to the plugin repository, push a commit to `master` with `[PUSH]` in its commit message. Publishing requires a repository secret named `PAT` with write access to `nucode1498/MyDalamudPlugins`. The workflow also updates the version and description in that repository's `pluginmaster.json`. Raise `<Version>` in `NekoBox/NekoBox.csproj` first, or Dalamud will not offer the update.
