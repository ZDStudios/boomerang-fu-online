# Boomerang Fu Online

Online multiplayer for Boomerang Fu: a mod that adds **Start > Online Multiplayer** to the game's own menus,
plus a tiny relay server you host yourself. Lobbies (public or private), bots, the game's own character screen (hats, alt characters, DLC), a map picker with previews, server PIN.

## Play (players)

1. Download `BoomerangFuOnline-vX.Y.Z.zip` from the releases page and unzip it.
2. Double-click **BoomerangFuOnline-Setup.exe**. It finds your game (Steam libraries and other common places) and installs with one click.
3. In the game: **Start > Online Multiplayer**, enter the server address and PIN, **Connect**, then create or join a lobby.
4. Press your character button to open the game's normal character screen (hats, costumes, DLC characters). The host can pick the **map** (with preview images) or leave it on Random, and add **bots**.

In a match, press **Esc twice** to leave. Run the setup again and press **Uninstall** to remove everything.

## Host a server

Open `SETUP-SERVER.html` (or click *"No server address? Click here..."* in the game). In short: run the `server/` container
(Coolify or plain Docker), set `SERVER_PIN`, and open **TCP + UDP 2846**.

```
cd server && echo SERVER_PIN=choose-a-secret > .env && docker compose up -d --build
```

## How it works

```
 your PC ─┐                              ┌─ friend's PC
          │  TCP 2846  lobbies, events   │
          ├──────────►  bf-relay  ◄──────┤   Go, one static binary, ~30 µs/packet on loopback
          │  UDP 2846  inputs, positions │
          └──────────►  (fan-out)  ◄─────┘
```

The game has no netcode of its own (it's couch co-op), so every machine runs the **full game** and the mod keeps them in step:

| What | How |
|---|---|
| Controls | each player streams stick + button counters over UDP (~30/s). A lost packet can't lose a dash or throw. |
| Positions | every machine is authoritative for its *own* character and boomerangs and streams snapshots (~20/s). Others gently pull their copy onto them. Your own controls never wait for the network. |
| Deaths | decided by the machine that owns the victim, then broadcast. Scores and round end follow from the same events everywhere. |
| Maps and spawns | the host picks a seed (and optionally a map); every RNG the game uses for that is seeded identically (including `Chance.rng`, which `UnityEngine.Random` doesn't cover). The map playlist is filtered by the **host's** DLC, so friends without the DLC still get the same maps. |
| Bots | the host runs the game's own `PlayerAI` and streams each bot like a remote player. |
| Auth | HMAC-SHA256 challenge-response with the server PIN (the PIN is never sent); wrong tries are delayed, then the IP is blocked. |

## Layout

| Folder | |
|---|---|
| `server/` | Go relay + tests (`go test -race ./...`), Dockerfile, compose file |
| `plugin/` | the BepInEx mod (C#). Builds against the installed game's DLLs |
| `installer/` | the one-click Windows setup (.NET Framework 4.8 WinForms) |
| `tests/ClientHarness/` | the real client code driven against a real server (also a fake-player bot) |
| `scripts/` | `build-release.ps1` (makes the release zip), `run-local-server.ps1` |

Build the release: `powershell -File scripts\build-release.ps1`

## Limits (v0.2)

* Death Match only (solo or teams). **Powerups are off**: each machine would spawn different ones. Golden Disc / Hide & Seek aren't wired up.
* Game traffic isn't encrypted. The PIN keeps strangers out; it is built for friends, not secrets.
* The menus follow the game's own controller/keyboard navigation, but typing the server address and PIN needs a keyboard.
* Two people can't be the same character: if both pick one, the host swaps the later player to a free one (the lobby marks it "SWAPPED").
* **Rematch** (on the results screen) is host-only and restarts for everyone.
* Hit-for-hit combat between two humans has had less testing than movement, bots, rounds and lobbies.
* The Windows PC (Mono) build only; bundles BepInEx 5 (LGPL-2.1).
