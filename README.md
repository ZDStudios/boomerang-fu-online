# Boomerang Fu Online

![A match in progress: a watermelon in a Viking helmet, a burger and a salt-and-pepper bot on Mini Island](docs/images/07-match.jpg)

**Play Boomerang Fu with friends over the internet.** This mod adds **Start > Online Multiplayer** to the game's own menus
(same buttons, same bounce, same controller and keyboard navigation), plus a tiny relay server you host yourself.

* **Quick Play (recommended)**: no server needed. One click sets up a tiny server on your PC and a free Cloudflare tunnel, and gives you a **single code**. Friends type the code and they're in
* **Lobbies** (dedicated server): public ones everyone on your server can browse, or private ones with a join code
* **The game's own character screen**: hats and costumes, alt characters, all your DLC characters
* **Map picker** with preview images, or Random so every round is a different map
* **Bots** in online lobbies, running the game's real AI
* **Server PIN** so only your friends can use your server
* **One-click installer** that finds your game by itself

## What it looks like

It looks like it belongs in the game, because the screens are built from the game's own menu pieces.

| | |
|---|---|
| ![Choose a mode: Local Multiplayer or Online Multiplayer](docs/images/01-choose-mode.jpg) | ![Server screen: address, PIN, name, Connect, and a link to set up your own server](docs/images/02-server.jpg) |
| **1. Start asks "Local or Online?"** Local Multiplayer is the normal game, untouched. | **2. Connect to a server.** Enter its address and the PIN once; the mod remembers them. No server? The link under Connect opens a setup guide. |
| ![Lobbies: your character, Browse public lobbies, Create lobby, Join with code](docs/images/03-lobbies.jpg) | ![The game's own character screen with a watermelon wearing a Viking helmet](docs/images/04-character-screen.jpg) |
| **3. Pick a lobby.** Browse public lobbies, create one, or join with a 4-letter code. | **4. Pick your character on the game's own screen.** Hats and costumes (K), alt characters (L) and every DLC character you own. |
| ![Map picker with a preview image of Mini Island](docs/images/05-map-picker.jpg) | ![The lobby: roster with characters and hats, map, bots, Start match](docs/images/06-lobby.jpg) |
| **5. The host picks the map**, with a preview of each one, or leaves it on Random. | **6. The lobby.** Everyone sees each other's character and hat, the map, and the bots. The host adds bots and starts the match. |

Then it's the normal game, with your friends (and any bots), on the map you picked.

## Quick Play: the easy way

No server, no port forwarding, no accounts.

**Hosting**

1. **Start > Online Multiplayer > Quick Play (recommended)**.
2. First time only: press **Install**. The mod downloads a small helper (Cloudflare's `cloudflared`, about 55 MB, checked against GitHub's SHA-256) and tests that everything works.
3. **Host a game**, pick a PIN (a random one is filled in), **Start game**.
4. You get a code like `publishing-issued-carefully-feed-95577`. Press **Copy the code** and send it to your friends.

**Joining**: **Start > Online Multiplayer > Quick Play > Join with a code**, paste the code, **Join**. You land straight in the host's lobby. No "create" or "join" step.

Everything the host started (the small server and the tunnel) closes when the host leaves the game or quits.

How it works: the host's PC runs the same relay as the dedicated server, in a mode where everyone is in one room, and `cloudflared` exposes it through a free
[Cloudflare quick tunnel](https://try.cloudflare.com/) (`*.trycloudflare.com`). The code is the tunnel's three-or-four-word name plus your PIN.
Quick tunnels only carry web traffic, so Quick Play sends the game's realtime packets over a WebSocket. That works well, but it is a bit more latency than a dedicated server (the traffic goes via Cloudflare), and a quick tunnel gets a **new code every time** you host.

Good to know:

* Cloudflare describes quick tunnels as a free, no-account service meant for testing and small use; they come with no uptime promise.
* The tunnel name is public to anyone you give the code to; the PIN is part of the code, so only share it with friends.
* If your friends can't connect straight away, wait ten seconds and try again: a brand-new tunnel name takes a moment to appear in DNS.

## Dedicated server: always-on, lobby list, saved settings

Want a permanent address, a public lobby list and lower latency? Host the relay yourself (below). In the game pick **Dedicated server**.

## Play (players)

1. Download `BoomerangFuOnline-vX.Y.Z.zip` from the releases page and unzip it.
2. Double-click **BoomerangFuOnline-Setup.exe**. It finds your game (Steam libraries and other common places) and installs with one click.
3. In the game: **Start > Online Multiplayer**. Use **Quick Play** (above), or **Dedicated server**: enter the server address and PIN, **Connect**, then create or join a lobby.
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
| `server/` | Go relay + tests (`go test -race ./...`), Dockerfile, compose file. `QUICK=1` runs it in Quick Play mode (WebSocket only, one shared room) |
| `plugin/` | the BepInEx mod (C#). Builds against the installed game's DLLs |
| `installer/` | the one-click Windows setup (.NET Framework 4.8 WinForms) |
| `tests/ClientHarness/` | the real client code driven against a real server (also a fake-player bot) |
| `scripts/` | `build-release.ps1` (makes the release zip and `bfrelay.exe`), `run-local-server.ps1` |

Build the release: `powershell -File scripts\build-release.ps1`

## Limits (v0.4)

* Death Match only (solo or teams). **Powerups are off**: each machine would spawn different ones. Golden Disc / Hide & Seek aren't wired up.
* Game traffic isn't encrypted. The PIN keeps strangers out; it is built for friends, not secrets.
* The menus follow the game's own controller/keyboard navigation, but typing the server address and PIN needs a keyboard.
* Two people can't be the same character: if both pick one, the host swaps the later player to a free one (the lobby marks it "SWAPPED").
* **Rematch** (on the results screen) is host-only and restarts for everyone.
* Hit-for-hit combat between two humans has had less testing than movement, bots, rounds and lobbies.
* The Windows PC (Mono) build only; bundles BepInEx 5 (LGPL-2.1).
