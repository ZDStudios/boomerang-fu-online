using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BFOnline.Net;
using HarmonyLib;
using Rewired;
using UnityEngine;

namespace BFOnline.Game
{
    /// <summary>
    /// The online session. Model:
    ///  * every machine runs the full game simulation
    ///  * every machine streams its own player's inputs (UDP) and an authoritative snapshot of its own player
    ///    and thrown boomerangs (UDP). Other machines feed those inputs to a replica of that player and
    ///    gently pull the replica onto the snapshot.
    ///  * a player's death is decided by the machine that owns that player and broadcast (TCP)
    ///  * the room host picks the RNG seed, settings and roster and advances rounds
    /// </summary>
    public static class Online
    {
        public static readonly RelayClient Client = new RelayClient();

        public static bool InMatch;
        public static uint MatchSeed, RoundSeed;
        public static bool BypassDieGate, BypassContinueGate;
        public static string Status = "";
        public static float StatusTime;

        /// <summary>What each person in the lobby looks like (character + hat), by relay slot.</summary>
        public static readonly Dictionary<int, CharPick> Picks = new Dictionary<int, CharPick>();
        public static readonly Dictionary<int, string> Names = new Dictionary<int, string>();

        /// <summary>Bots in the lobby. Owned by the host and mirrored to everyone.</summary>
        public static readonly List<CharPick> Bots = new List<CharPick>();
        /// <summary>The host's map choice: an index into LevelManager.levelAssets, or -1 for a random map every round.</summary>
        public static int MapChoice = -1;
        /// <summary>Raised whenever anything shown in the lobby changes (bots, picks, map).</summary>
        public static event Action BotsChanged;

        // Map playlists must be identical everywhere, but the game filters maps by the DLC *this* machine owns.
        // During BuildMatchPlaylist every machine pretends to own exactly what the host owns.
        public static bool PlaylistBuilding;
        public static List<int> HostDlc = new List<int>();

        public static int LocalSlot { get { return Client.Slot; } }
        public static bool IsHost { get { return Client.IsHost; } }

        // ---- local input sampling ----
        private static byte _dash, _attack, _throw;
        private static Vector2 _move;
        private static bool _held, _wave, _dirty;
        private static int _inputSeq, _stateSeq;
        private static float _nextInput, _nextState, _hostContinueTimer;
        private static uint? _pendingContinueSeed;

        private static readonly Dictionary<int, NetInput> NetBySlot = new Dictionary<int, NetInput>();

        // Bots: every machine knows which slots are bots; only the host runs their AI and streams them.
        private static readonly HashSet<int> BotSlots = new HashSet<int>();
        private sealed class BotSend { public byte Dash, Attack, Throw; public int InputSeq, StateSeq; public Vector2 Move; public bool Held, Wave, Dirty; }
        private static readonly Dictionary<int, BotSend> HostedBots = new Dictionary<int, BotSend>();

        /// <summary>The machine that simulates an entity authoritatively: bots belong to the host, people to themselves.</summary>
        private static int OwnerOf(int slot) { return BotSlots.Contains(slot) ? Client.HostSlot : slot; }
        private static bool OwnedByMe(int slot) { return OwnerOf(slot) == LocalSlot; }
        private static readonly AccessTools.FieldRef<Actor, Actor.KillerType> KillerTypeRef =
            AccessTools.FieldRefAccess<Actor, Actor.KillerType>("killerType");

        private static readonly FieldInfo ChanceRng = AccessTools.Field(typeof(Chance), "rng");

        /// <summary>
        /// Seeds every RNG the game uses for map/spawn decisions. UnityEngine.Random covers most of it, but
        /// Chance.Shuffle (used to order the map playlist) has its own private, unseeded System.Random.
        /// </summary>
        public static void SeedAllRandoms(uint seed)
        {
            UnityEngine.Random.InitState((int)seed);
            try { if (ChanceRng != null) ChanceRng.SetValue(null, new System.Random((int)seed)); }
            catch (Exception e) { Plugin.Log.LogWarning("could not seed Chance.rng: " + e.Message); }
        }

        public static void Init()
        {
            Client.Reliable += OnReliable;
            Client.Unreliable += OnUnreliable;
            Client.Error += m => Say("Server: " + m);
            Client.Disconnected += why => { Say("Disconnected: " + why); Names.Clear(); Picks.Clear(); MapChoice = -1; };
            Client.RoomLeft += why => { Say(why == "left" ? "You left the lobby" : "Lobby closed: " + why); Picks.Clear(); };
            Client.RoomChanged += OnRoomChanged;
            Client.Connected_ += () => Say("Connected to server");
        }

        public static void Say(string msg)
        {
            Status = msg; StatusTime = Time.unscaledTime;
            Plugin.Log.LogInfo(msg);
            BFOnline.Menu.OnlineUi.SetStatus(msg, msg.StartsWith("Server:") || msg.StartsWith("Couldn't") || msg.StartsWith("Can't"));
        }

        // ================================================================= per-frame

        public static void Tick()
        {
            Client.Pump();
            if (!Client.InRoom) return;

            float now = Time.unscaledTime;
            TickRematch();

            if (InMatch)
            {
                bool inputDue = now >= _nextInput;
                if (_dirty || inputDue) { SendInput(LocalSlot, _move, _held, _wave, _dash, _attack, _throw, ref _inputSeq); _dirty = false; }
                bool stateDue = now >= _nextState;
                if (stateDue) SendState(FindPlayer(LocalSlot), LocalSlot, ref _stateSeq);

                foreach (var kv in HostedBots)
                {
                    var bp = FindPlayer(kv.Key); var b = kv.Value;
                    if (bp == null) continue;
                    var pi = bp.playerInput;
                    if (pi != null)
                    {
                        Vector2 mv = Singleton<GameManager>.Instance.gameState == GameManager.GameState.Playing ? pi.inputMove : Vector2.zero;
                        if ((mv - b.Move).sqrMagnitude > 0.0004f || pi.inputThrowHeld != b.Held || pi.inputWave != b.Wave) b.Dirty = true;
                        b.Move = mv; b.Held = pi.inputThrowHeld; b.Wave = pi.inputWave;
                    }
                    if (b.Dirty || inputDue) { SendInput(kv.Key, b.Move, b.Held, b.Wave, b.Dash, b.Attack, b.Throw, ref b.InputSeq); b.Dirty = false; }
                    if (stateDue) SendState(bp, kv.Key, ref b.StateSeq);
                }
                if (inputDue) _nextInput = now + 1f / 30f;
                if (stateDue) _nextState = now + 1f / 20f;
                TickRoundFlow();
            }
        }

        // ================================================================= match start

        /// <summary>Host only: choose settings + roster and tell everybody to start.</summary>
        public static void HostStartMatch()
        {
            if (!IsHost) { Say("Only the host can start the match"); return; }
            if (InMatch) { Say("A match is already running"); return; }
            if (!CanStartHere(out var why)) { Say(why); return; }

            var gm = Singleton<GameManager>.Instance;
            var sm = Singleton<SettingsManager>.Instance;
            var lm = Singleton<LevelManager>.Instance;
            bool team = sm.teamMatch;

            // Roster: people first, then bots in the lowest free slots. Two players can't be the same character.
            var players = new List<RosterSpec>();
            var taken = new HashSet<int>();
            foreach (var e in Client.Roster.OrderBy(x => x.Slot))
            {
                var got = Resolve(PickFor(e.Slot), taken);
                players.Add(new RosterSpec { Slot = e.Slot, Type = got.Type, Hat = got.Hat, Team = team ? 1 + (e.Slot % 2) : 0, Name = e.Name });
            }
            var usedSlots = new HashSet<int>(players.Select(p => p.Slot));
            int nextFree = 0;
            for (int i = 0; i < Bots.Count; i++)
            {
                while (usedSlots.Contains(nextFree)) nextFree++;
                var got = Resolve(Bots[i], taken);
                usedSlots.Add(nextFree);
                players.Add(new RosterSpec { Slot = nextFree, Type = got.Type, Hat = got.Hat, Team = team ? 1 + (nextFree % 2) : 0, IsBot = true, Name = "Bot " + (i + 1) });
            }
            if (players.Count < 2) { Say("Need at least 2 players in the lobby"); return; }
            if (players.Count > 8) { Say("Too many players (max 8)"); return; }

            // Map: a specific one (if it suits this many players) or a random one every round.
            int map = MapChoice;
            if (map >= 0)
            {
                var asset = lm.GetLevelAssetByIndex(map);
                if (asset == null || asset.minPlayers > players.Count || asset.maxPlayers < players.Count)
                {
                    Say("That map doesn't suit " + players.Count + " players, so maps will be random");
                    map = -1;
                }
            }

            var settings = JsonUtility.FromJson<MatchSettings>(JsonUtility.ToJson(sm.MatchSettings));
            settings.includeTutorial = false;
            if (!Plugin.AllowPowerups.Value) settings.availablePowerups = PowerupType.None;
            if (map >= 0)
            {
                settings.mapsPresetDeathmatch = MapsPreset.Custom;
                settings.disabledDeathmatchLevels = Enumerable.Range(0, lm.levelAssets.Count).Where(i => i != map).ToList();
            }
            else
            {
                settings.mapsPresetDeathmatch = MapsPreset.AllMaps;
                settings.disabledDeathmatchLevels = new List<int>();
            }

            var m = new MatchStartMsg
            {
                Seed = (uint)UnityEngine.Random.Range(1, int.MaxValue),
                MatchType = (int)SettingsManager.MatchType.DeathMatch,
                TeamMatch = team,
                ScoreGoal = Mathf.Clamp(Plugin.ScoreGoal.Value, 1, 50),
                SettingsJson = JsonUtility.ToJson(settings),
                MapIndex = map,
                Players = players,
            };
            foreach (DownloadableContentID id in Enum.GetValues(typeof(DownloadableContentID)))
                if (id != DownloadableContentID.None && gm.IsDLCUnlocked(id)) m.HostDlc.Add((int)id);

            Client.SendReliable(m.Write());
            Client.SetInMatch(true);
            BeginMatch(m);   // the relay does not echo to the sender
        }

        /// <summary>Keep the wanted character if free, otherwise give the next free character the host has unlocked.</summary>
        private static CharPick Resolve(CharPick want, HashSet<int> taken)
        {
            if (!taken.Contains(want.Type)) { taken.Add(want.Type); return want; }
            var gm = Singleton<GameManager>.Instance;
            foreach (var ch in gm.characters)
            {
                int t = (int)ch.characterType;
                if (!taken.Contains(t) && gm.IsCharacterUnlocked(ch.characterType)) { taken.Add(t); return new CharPick(t, 0); }
            }
            return want;
        }

        public static bool CanStartHere(out string why)
        {
            why = null;
            if (!Singleton<GameManager>.InstanceExists || !Singleton<UIManager>.InstanceExists) { why = "Game isn't ready yet"; return false; }
            var gs = Singleton<GameManager>.Instance.gameState;
            if (gs != GameManager.GameState.Menu) { why = "Go back to the main menu first"; return false; }
            if (Singleton<GameManager>.Instance.players.Count > 0) { why = "Quit the current match first"; return false; }
            return true;
        }

        // ================================================================= characters

        public static CharPick MyChar;
        private static bool _meInit;

        /// <summary>The character + hat you last chose on the game's own character screen (remembered between sessions).</summary>
        public static CharPick Me
        {
            get
            {
                if (!_meInit)
                {
                    _meInit = true;
                    var gm = Singleton<GameManager>.Instance;
                    int t = Plugin.LastCharacter.Value, h = Plugin.LastHat.Value;
                    bool ok = false;
                    try { ok = t >= 0 && gm.IsCharacterUnlocked((CharacterType)t) && gm.GetCharacterPrefab((CharacterType)t) != null; } catch (Exception) { }
                    if (!ok) { t = (int)gm.characters[0].characterType; h = 0; }
                    MyChar = new CharPick(t, h);
                }
                return MyChar;
            }
        }

        public static void SetMyChar(CharPick p)
        {
            MyChar = p; _meInit = true;
            Plugin.LastCharacter.Value = p.Type; Plugin.LastHat.Value = p.Hat;
            if (Client.InRoom) { Picks[LocalSlot] = p; SendMyPick(); BotsChanged?.Invoke(); }
        }

        private static void SendMyPick() { var p = Me; Client.SendReliable(new ByteWriter(6).U8(Msg.Pick).U16(p.Type).U16(p.Hat)); }

        public static CharPick DefaultFor(int slot)
        {
            var chars = Singleton<GameManager>.Instance.characters;
            return new CharPick((int)chars[((slot % chars.Length) + chars.Length) % chars.Length].characterType, 0);
        }

        public static CharPick PickFor(int slot) { return Picks.TryGetValue(slot, out var p) ? p : DefaultFor(slot); }

        public static string Pretty(string s) { return System.Text.RegularExpressions.Regex.Replace(s ?? "", "(?<=[a-z])(?=[A-Z])", " "); }

        public static Character Prefab(int type)
        {
            try { return Singleton<GameManager>.Instance.GetCharacterPrefab((CharacterType)type); } catch (Exception) { return null; }
        }

        public static Sprite SpriteOf(CharPick p) { var c = Prefab(p.Type); return c != null ? c.lobbySpriteIdle : null; }
        public static string NameOf(CharPick p) { return Pretty(((CharacterType)p.Type).ToString()); }
        public static string HatNameOf(CharPick p) { return p.Hat == 0 ? "" : Pretty(((HatType)p.Hat).ToString()); }

        /// <summary>The pastel colour the game's own lobby gives this character.</summary>
        public static Color ColorOf(CharPick p)
        {
            try
            {
                var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
                foreach (var c in lobby.characterGridCells)
                {
                    if (c == null) continue;
                    if ((c.currentCharacter != null && (int)c.currentCharacter.characterType == p.Type) || (c.altCharacter != null && (int)c.altCharacter.characterType == p.Type))
                        return c.backgroundColorCharacter;
                }
            }
            catch (Exception) { }
            return new Color(0.18f, 0.541f, 0.569f);
        }

        private static GameObject _charHolder;

        /// <summary>A Character carrying just a type and a hat; that's all CreatePlayer reads from the lobby slot.</summary>
        private static Character MakeCharacter(int type, int hat)
        {
            if (_charHolder == null) { _charHolder = new GameObject("OnlineCharacters"); _charHolder.SetActive(false); UnityEngine.Object.DontDestroyOnLoad(_charHolder); }
            var c = UnityEngine.Object.Instantiate(Prefab(type), _charHolder.transform);
            c.equippedHat = (HatType)hat;
            return c;
        }

        /// <summary>
        /// The game's lobby slots must not keep the Character objects we made for a match: the next ResetAllPlayers()
        /// (starting another match, or opening the real character screen) would call UI methods on them and crash.
        /// </summary>
        private struct SlotState { public UILobbyPlayer.ReadyState Ready; public bool Active; public PlayerType Type; public int Team; public Rewired.Player Rewired; }
        private static SlotState[] _savedSlots;

        /// <summary>Remember the real lobby slots before a match fiddles with them, so the game's own character screen finds them untouched afterwards.</summary>
        private static void SaveLobbySlots(UIMenuLobby lobby)
        {
            _savedSlots = new SlotState[lobby.uiPlayers.Length];
            for (int i = 0; i < _savedSlots.Length; i++)
            {
                var up = lobby.uiPlayers[i];
                _savedSlots[i] = new SlotState { Ready = up.readyState, Active = up.gameObject.activeSelf, Type = up.playerType, Team = up.team, Rewired = up.rewiredPlayer };
            }
        }

        private static void RestoreLobbySlots()
        {
            try
            {
                var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
                if (lobby == null || _savedSlots == null || _savedSlots.Length != lobby.uiPlayers.Length) return;
                for (int i = 0; i < _savedSlots.Length; i++)
                {
                    var up = lobby.uiPlayers[i]; var st = _savedSlots[i];
                    up.readyState = st.Ready; up.playerType = st.Type; up.team = st.Team; up.rewiredPlayer = st.Rewired;
                    if (up.gameObject.activeSelf != st.Active) up.gameObject.SetActive(st.Active);
                }
                _savedSlots = null;
            }
            catch (Exception e) { Plugin.Log.LogWarning("RestoreLobbySlots: " + e.Message); }
        }

        private static void ClearLobbyCharacters()
        {
            try
            {
                var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
                if (lobby != null && _charHolder != null)
                    foreach (var up in lobby.uiPlayers)
                        if (up.character != null && up.character.transform.IsChildOf(_charHolder.transform)) up.character = null;
            }
            catch (Exception e) { Plugin.Log.LogWarning("ClearLobbyCharacters: " + e.Message); }
            if (_charHolder != null) foreach (Transform t in _charHolder.transform) UnityEngine.Object.Destroy(t.gameObject);
        }

        // ================================================================= bots (lobby side)

        public static void HostAddBot()
        {
            if (!IsHost || InMatch) return;
            int cap = Math.Min(Client.MaxPlayers, 8);
            if (Client.Roster.Count + Bots.Count >= cap) { Say("The lobby is full"); return; }
            Bots.Add(RandomBotChar());
            BroadcastBots();
        }

        public static void HostRemoveBot()
        {
            if (!IsHost || InMatch || Bots.Count == 0) return;
            Bots.RemoveAt(Bots.Count - 1);
            BroadcastBots();
        }

        private static CharPick RandomBotChar()
        {
            var gm = Singleton<GameManager>.Instance;
            var used = new HashSet<int>(Picks.Values.Select(p => p.Type));
            foreach (var b in Bots) used.Add(b.Type);
            used.Add(Me.Type);
            var pool = gm.characters.Where(c => gm.IsCharacterUnlocked(c.characterType) && !used.Contains((int)c.characterType)).ToList();
            if (pool.Count == 0) pool = gm.characters.Where(c => gm.IsCharacterUnlocked(c.characterType)).ToList();
            var pick = pool[UnityEngine.Random.Range(0, pool.Count)];
            int hat = 0;
            try { if (Singleton<SettingsManager>.Instance.GameOptions.botsWearHats) hat = (int)gm.GetRandomUnlockedHatForCharacter(pick.characterType); } catch (Exception) { }
            return new CharPick((int)pick.characterType, hat);
        }

        private static void BroadcastBots()
        {
            var w = new ByteWriter(24).U8(Msg.Bots).U8(Bots.Count);
            foreach (var b in Bots) w.U16(b.Type).U16(b.Hat);
            Client.SendReliable(w);
            BotsChanged?.Invoke();
        }

        // ================================================================= map choice

        /// <summary>Maps the host can pick: Death Match maps (no tutorial) from DLC the host owns.</summary>
        public static List<int> EligibleMaps()
        {
            var res = new List<int>();
            try
            {
                var lm = Singleton<LevelManager>.Instance; var gm = Singleton<GameManager>.Instance;
                for (int i = 0; i < lm.levelAssets.Count; i++)
                {
                    var a = lm.levelAssets[i];
                    if (a == null || a.complexity == LevelAsset.Complexity.Tutorial) continue;
                    if (!a.supportedMatchTypes.Contains(SettingsManager.MatchType.DeathMatch)) continue;
                    if (!gm.IsDLCUnlocked(a.requiredDLC)) continue;
                    res.Add(i);
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("EligibleMaps: " + e.Message); }
            return res;
        }

        public static LevelAsset MapAsset(int idx)
        {
            var lm = Singleton<LevelManager>.Instance;
            return idx >= 0 && idx < lm.levelAssets.Count ? lm.levelAssets[idx] : null;
        }

        public static string MapName(int idx)
        {
            if (idx < 0) return "Random";
            var a = MapAsset(idx);
            if (a == null) return "Random";
            try { string loc = a.levelName; if (!string.IsNullOrEmpty(loc)) return loc; } catch (Exception) { }
            var n = Pretty(a.name);
            return n.StartsWith("Level ") ? n.Substring(6) : n;
        }

        public static void HostSetMap(int idx)
        {
            if (!IsHost || InMatch) return;
            MapChoice = idx;
            SendMap();
            BotsChanged?.Invoke();
        }

        private static void SendMap() { Client.SendReliable(new ByteWriter(4).U8(Msg.Map).U16(MapChoice < 0 ? 0xFFFF : MapChoice)); }

        private static void BeginMatch(MatchStartMsg m)
        {
            try
            {
                if (InMatch) { Plugin.Log.LogWarning("MatchStart ignored: already in a match"); return; }
                if (!CanStartHere(out var why)) { Say("Can't join match: " + why); return; }

                var gm = Singleton<GameManager>.Instance;
                var sm = Singleton<SettingsManager>.Instance;
                var ui = Singleton<UIManager>.Instance;
                var lobby = ui.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;

                JsonUtility.FromJsonOverwrite(m.SettingsJson, sm.MatchSettings);
                sm.matchType = (SettingsManager.MatchType)m.MatchType;
                sm.teamMatch = m.TeamMatch;
                sm.matchScoreGoal = m.ScoreGoal;
                sm.numBots = m.Players.Count(p => p.IsBot);
                sm.numPlayers = m.Players.Count - sm.numBots;
                sm.showcaseMode = false;

                HostDlc = m.HostDlc;
                MatchSeed = RoundSeed = m.Seed;
                Names.Clear();
                NetBySlot.Clear();
                BotSlots.Clear(); HostedBots.Clear();
                foreach (var bs in m.Players) if (bs.IsBot) BotSlots.Add(bs.Slot);
                _pendingContinueSeed = null;

                ClearLobbyCharacters();
                SaveLobbySlots(lobby);
                lobby.ResetAllPlayers();
                _abortSent = false;
                var bySlot = new Dictionary<int, RosterSpec>();
                foreach (var p in m.Players) bySlot[p.Slot] = p;

                for (int i = 0; i < lobby.uiPlayers.Length; i++)
                {
                    var up = lobby.uiPlayers[i];
                    if (bySlot.TryGetValue(up.playerID, out var spec))
                    {
                        up.rewiredPlayer = null;           // CreatePlayer then uses Rewired player 0; remote slots are re-wired in our patch
                        up.playerType = spec.IsBot ? PlayerType.Bot : PlayerType.Human;
                        up.team = spec.Team;
                        up.character = MakeCharacter(spec.Type, spec.Hat);
                        up.readyState = UILobbyPlayer.ReadyState.Ready;
                        Names[spec.Slot] = spec.Name;
                    }
                    else
                    {
                        up.readyState = UILobbyPlayer.ReadyState.Disabled;
                    }
                }

                InMatch = true;
                BFOnline.Menu.OnlineUi.OnMatchStateChanged(true);
                Say("Match starting (" + m.Players.Count + " players)");
                ui.StartCoroutine(ui.WaitForMatchStartThenClose());
            }
            catch (Exception e)
            {
                InMatch = false;
                Plugin.Log.LogError("BeginMatch failed: " + e);
                Say("Couldn't start match: " + e.Message);
            }
        }

        /// <summary>Called by the CreatePlayer patch for each created player.</summary>
        public static void SetupPlayerControl(Player p)
        {
            int slot = p.playerID;
            bool isBot = BotSlots.Contains(slot);
            bool local = !isBot && slot == LocalSlot;
            var rc = p.GetComponent<RewiredController>();

            if (isBot && IsHost)
            {
                // The host runs the game's own PlayerAI for this bot and streams it to everyone else.
                if (rc != null) UnityEngine.Object.DestroyImmediate(rc);
                HostedBots[slot] = new BotSend();
                Plugin.Log.LogInfo("player slot " + slot + " = HOSTED BOT (" + p.name + ")");
                return;
            }
            if (local)
            {
                if (rc == null) rc = p.gameObject.AddComponent<RewiredController>();
                EnsureLocalControls();
                rc.rewiredID = 0;
            }
            else
            {
                if (rc != null) UnityEngine.Object.DestroyImmediate(rc);
                var ai = p.GetComponent<PlayerAI>();          // non-host copies of a bot are driven by the network, not by AI
                if (ai != null) UnityEngine.Object.DestroyImmediate(ai);
                var ni = p.GetComponent<NetInput>();
                if (ni == null) ni = p.gameObject.AddComponent<NetInput>();
                ni.Slot = slot;
                NetBySlot[slot] = ni;
            }
            Plugin.Log.LogInfo("player slot " + slot + (local ? " = LOCAL" : isBot ? " = remote bot" : " = remote") + " (" + p.name + ")");
        }

        /// <summary>Postfix of Player.Dash/Attack/ThrowDisc: count the successful actions of host-run bots so replicas can repeat them.</summary>
        public static void OnBotAction(Player p, int kind)
        {
            if (!InMatch || !IsHost || !HostedBots.TryGetValue(p.playerID, out var b)) return;
            if (kind == 0) b.Dash++; else if (kind == 1) b.Attack++; else b.Throw++;
            b.Dirty = true;
        }

        private static void EnsureLocalControls()
        {
            try
            {
                var rp = ReInput.players.GetPlayer(0);
                if (!rp.controllers.hasKeyboard) rp.controllers.hasKeyboard = true;
                bool keyboardMapOn = false;
                foreach (ControllerMap map in rp.controllers.maps.GetMaps(ControllerType.Keyboard, 0))
                    if (map.categoryId == SettingsManager.Rewired_MapID_Keyboard_One && map.enabled) keyboardMapOn = true;
                if (!keyboardMapOn) rp.controllers.maps.SetMapsEnabled(true, SettingsManager.Rewired_MapID_Keyboard_One);
            }
            catch (Exception e) { Plugin.Log.LogWarning("EnsureLocalControls: " + e.Message); }
        }

        // ================================================================= input / state streaming

        /// <summary>Postfix of RewiredController.Update: remember what the local player just did.</summary>
        public static void SampleLocalInput(PlayerInput pi)
        {
            if (pi.inputDash) { _dash++; _dirty = true; }
            if (pi.inputAttack) { _attack++; _dirty = true; }
            if (pi.inputThrow) { _throw++; _dirty = true; }
            if (pi.inputThrowHeld != _held || pi.inputWave != _wave) _dirty = true;
            if ((pi.inputMove - _move).sqrMagnitude > 0.0004f) _dirty = true;
            _held = pi.inputThrowHeld; _wave = pi.inputWave; _move = pi.inputMove;
        }

        private static void SendInput(int entity, Vector2 move, bool held, bool wave, byte dash, byte attack, byte thr, ref int seq)
        {
            var w = new ByteWriter(14).U8(Msg.Input).U8(entity).U16(++seq & 0xFFFF)
                .I8(Mathf.RoundToInt(Mathf.Clamp(move.x, -1f, 1f) * 127f))
                .I8(Mathf.RoundToInt(Mathf.Clamp(move.y, -1f, 1f) * 127f))
                .U8((held ? 1 : 0) | (wave ? 2 : 0)).U8(dash).U8(attack).U8(thr);
            Client.SendUnreliable(w);
        }

        private static void SendState(Player lp, int entity, ref int seq)
        {
            if (lp == null || lp.actorState != Actor.ActorState.Alive) return;
            if (Singleton<GameManager>.Instance.gameState != GameManager.GameState.Playing) return;

            var pos = lp.transform.position; var vel = lp.velocityStored;
            var w = new ByteWriter(72).U8(Msg.State).U8(entity).U16(++seq & 0xFFFF)
                .U8(Singleton<LevelManager>.Instance.matchIndex & 0xFF)
                .F32(pos.x).F32(pos.y).F32(vel.x).F32(vel.y).F32(lp.transform.eulerAngles.z);
            int n = Math.Min(lp.thrownDiscs.Count, 4);
            int count = 0;
            for (int i = 0; i < n; i++) if (lp.thrownDiscs[i] != null) count++;
            w.U8(count);
            for (int i = 0; i < n; i++)
            {
                var d = lp.thrownDiscs[i];
                if (d == null) continue;
                w.U8(i).F32(d.transform.position.x).F32(d.transform.position.y).F32(d.velocity.x).F32(d.velocity.y);
            }
            Client.SendUnreliable(w);
        }

        private static void OnUnreliable(int senderSlot, byte[] buf, int off, int cnt)
        {
            if (!InMatch || senderSlot == LocalSlot) return;
            var r = new ByteReader(buf, off, cnt);
            byte type = r.U8();
            int entity = r.U8();
            if (OwnerOf(entity) != senderSlot) return;                       // you may only speak for what you own
            if (!NetBySlot.TryGetValue(entity, out var ni) || ni == null) return;

            if (type == Msg.Input)
            {
                int seq = r.U16(); float mx = r.I8() / 127f, my = r.I8() / 127f; int flags = r.U8();
                byte d = r.U8(), a = r.U8(), t = r.U8();
                if (r.Ok) ni.ReceiveInput(seq, mx, my, (flags & 1) != 0, (flags & 2) != 0, d, a, t);
            }
            else if (type == Msg.State)
            {
                int seq = r.U16(); int round = r.U8();
                float x = r.F32(), y = r.F32(), vx = r.F32(), vy = r.F32(), rot = r.F32();
                int n = r.U8();
                if (!r.Ok) return;
                if (ni.StateSeq >= 0 && !Msg.NewerSeq(seq, ni.StateSeq)) return;
                if (round != (Singleton<LevelManager>.Instance.matchIndex & 0xFF)) return;
                ni.StateSeq = seq; ni.HasState = true; ni.RecvTime = Time.unscaledTime;
                ni.Pos = new Vector2(x, y); ni.Vel = new Vector2(vx, vy); ni.RotZ = rot;
                ni.Discs.Clear();
                for (int i = 0; i < n && r.Ok; i++)
                    ni.Discs.Add(new DiscState { Index = r.U8(), Pos = new Vector2(r.F32(), r.F32()), Vel = new Vector2(r.F32(), r.F32()) });
            }
        }

        // ================================================================= corrections (run in FixedUpdate)

        /// <summary>Pull a replica player toward the owner's last snapshot. Runs before the player's own physics step.</summary>
        public static void CorrectReplica(Player p)
        {
            if (!InMatch || !NetBySlot.TryGetValue(p.playerID, out var ni) || ni == null || !ni.HasState) return;
            if (p.actorState != Actor.ActorState.Alive) return;
            if (Singleton<GameManager>.Instance.gameState != GameManager.GameState.Playing) return;

            float age = Time.unscaledTime - ni.RecvTime + Client.RttMs * 0.0005f;
            if (age > 0.5f) return;                       // stale: owner probably stalled, don't drag the replica around
            Vector2 target = ni.Pos + ni.Vel * age;
            Vector2 cur = p.transform.position;
            Vector2 err = target - cur;
            float e2 = err.sqrMagnitude;
            if (e2 > 36f)
            {
                var t = p.transform.position; t.x = target.x; t.y = target.y; p.transform.position = t;
                p.interpolatedTransform.ForgetPreviousTransforms();
            }
            else if (e2 > 0.0004f)
            {
                var t = p.transform.position;
                float k = Mathf.Clamp01(Time.fixedDeltaTime * (e2 > 1f ? 14f : 8f));
                t.x += err.x * k; t.y += err.y * k;
                p.transform.position = t;
            }
        }

        public static void CorrectDiscs()
        {
            if (!InMatch) return;
            foreach (var kv in NetBySlot)
            {
                var ni = kv.Value;
                if (ni == null || !ni.HasState || ni.Discs.Count == 0) continue;
                var p = FindPlayer(kv.Key);
                if (p == null) continue;
                float age = Time.unscaledTime - ni.RecvTime + Client.RttMs * 0.0005f;
                if (age > 0.5f) continue;
                foreach (var ds in ni.Discs)
                {
                    if (ds.Index >= p.thrownDiscs.Count) continue;
                    var d = p.thrownDiscs[ds.Index];
                    if (d == null || !d.gameObject.activeInHierarchy) continue;
                    Vector2 target = ds.Pos + ds.Vel * age;
                    Vector2 err = target - (Vector2)d.transform.position;
                    float e2 = err.sqrMagnitude;
                    if (e2 < 0.0004f) continue;
                    var t = d.transform.position;
                    if (e2 > 36f) { t.x = target.x; t.y = target.y; }
                    else { float k = Mathf.Clamp01(Time.fixedDeltaTime * 12f); t.x += err.x * k; t.y += err.y * k; }
                    d.transform.position = t;
                    if (e2 > 36f) d.interpolatedTransform.ForgetPreviousTransforms();
                }
            }
        }

        // ================================================================= deaths

        /// <summary>Prefix of Player.Die. Returns false to suppress a locally-simulated death of someone else's player.</summary>
        public static bool GateDie(Player p, Actor.DeathType deathType)
        {
            if (!InMatch || BypassDieGate) return true;
            if (p.actorState == Actor.ActorState.Dead) return true;
            if (!OwnedByMe(p.playerID)) return false;       // the machine that owns the victim decides (the host, for bots)

            var gs = Singleton<GameManager>.Instance.gameState;
            if (gs != GameManager.GameState.Playing && gs != GameManager.GameState.TransitionIn) return true;

            var killerPlayer = p.killer as Player;
            Client.SendReliable(new DieMsg
            {
                Victim = p.playerID,
                DeathType = (int)deathType,
                Killer = killerPlayer != null ? killerPlayer.playerID : 255,
                KillerType = (int)KillerTypeRef(p),
                Round = Singleton<LevelManager>.Instance.matchIndex & 0xFF,
            }.Write());
            return true;
        }

        private static void ApplyRemoteDie(DieMsg m, int fromSlot)
        {
            if (!InMatch || OwnerOf(m.Victim) != fromSlot || OwnedByMe(m.Victim)) return;
            if (m.Round != (Singleton<LevelManager>.Instance.matchIndex & 0xFF)) { Plugin.Log.LogInfo("ignored stale death from round " + m.Round); return; }
            var victim = FindPlayer(m.Victim);
            if (victim == null || victim.actorState == Actor.ActorState.Dead) return;

            var killer = m.Killer != 255 ? FindPlayer(m.Killer) : null;
            victim.SetKiller(killer, (Actor.KillerType)m.KillerType, killer != null ? 1f : 0f);
            BypassDieGate = true;
            try { victim.Die((Actor.DeathType)m.DeathType); }
            finally { BypassDieGate = false; }
        }

        // ================================================================= rounds

        private static UIMenuRoundEnd RoundEndMenu()
        {
            if (!Singleton<UIManager>.InstanceExists) return null;
            return Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.RoundEnd) as UIMenuRoundEnd;
        }

        private static bool RoundEndReady(UIMenuRoundEnd m)
        {
            return m != null && m.isActiveAndEnabled && m.continueButton != null && m.continueButton.interactable;
        }

        private static void TickRoundFlow()
        {
            var menu = RoundEndMenu();
            bool ready = RoundEndReady(menu);

            if (_pendingContinueSeed.HasValue && ready)
            {
                RoundSeed = _pendingContinueSeed.Value;
                _pendingContinueSeed = null;
                BypassContinueGate = true;
                try { menu.UIResponse_Continue(); } finally { BypassContinueGate = false; }
                _hostContinueTimer = 0f;
                return;
            }

            if (IsHost && ready)
            {
                _hostContinueTimer += Time.unscaledDeltaTime;
                if (_hostContinueTimer >= Plugin.RoundEndSeconds.Value) menu.UIResponse_Continue();   // gate broadcasts the seed
            }
            else if (!ready) _hostContinueTimer = 0f;
        }

        /// <summary>Prefix of UIMenuRoundEnd.UIResponse_Continue.</summary>
        public static bool GateContinue()
        {
            if (!InMatch || BypassContinueGate) return true;
            if (!IsHost) return false;                                  // only the host advances the match
            uint seed = (uint)UnityEngine.Random.Range(1, int.MaxValue);
            RoundSeed = seed;
            Client.SendReliable(new ByteWriter(8).U8(Msg.NextRound).U32(seed));
            _hostContinueTimer = 0f;
            return true;
        }

        // ---- leaving mid-match: pausing is blocked online, so Esc twice leaves ----
        private static float _escAt = -10f;
        public static string Toast = ""; public static float ToastUntil;

        /// <summary>Called when the game wants to pause. Returns true if the normal pause should run (i.e. not online).</summary>
        public static bool OnPausePressed()
        {
            if (!InMatch) return true;
            float now = Time.unscaledTime;
            if (now - _escAt < 3f) { _escAt = -10f; if (IsHost) HostAbortMatch(); else LocalQuitToMenu(); }
            else
            {
                _escAt = now;
                Toast = IsHost ? "Press Esc again to end the match for everyone" : "Press Esc again to leave the match";
                ToastUntil = now + 3f;
            }
            return false;
        }

        public static void HostAbortMatch()
        {
            if (IsHost && InMatch && !_abortSent) { _abortSent = true; Client.SendReliable(new ByteWriter(2).U8(Msg.MatchAbort)); }
            LocalQuitToMenu();
        }

        public static void LocalQuitToMenu()
        {
            if (!InMatch) return;
            try { Singleton<UIManager>.Instance.QuitMatch(); }
            catch (Exception e) { Plugin.Log.LogError("QuitMatch: " + e); }
            OnMatchEnded();
        }

        public static void OnMatchEnded()
        {
            if (!InMatch) return;
            // If the host leaves the match by any route (menu buttons, Quit...), nobody else can carry on: end it for everyone.
            if (IsHost && !_abortSent) { _abortSent = true; Client.SendReliable(new ByteWriter(2).U8(Msg.MatchAbort)); }
            InMatch = false;
            NetBySlot.Clear(); HostedBots.Clear(); BotSlots.Clear();
            _pendingContinueSeed = null;
            ClearLobbyCharacters();
            RestoreLobbySlots();
            if (IsHost) Client.SetInMatch(false);
            BFOnline.Menu.OnlineUi.OnMatchStateChanged(false);
            Say("Match ended");
        }

        private static bool _abortSent;

        // ---- rematch: the match-end screen's Rematch button restarts for everyone, driven by the host ----
        private static float _rematchAt = -1f;

        /// <summary>Prefix of UIMenuMatchEnd.UIResponse_Rematch. Returns true if the normal (local) rematch should run.</summary>
        public static bool OnRematchPressed()
        {
            if (!InMatch) return true;
            if (!IsHost) { Say("Only the host can start a rematch"); return false; }
            _rematchAt = Time.unscaledTime + 2f;       // start again once everyone is back at the menu
            HostAbortMatch();
            return false;
        }

        private static void TickRematch()
        {
            if (_rematchAt < 0f || InMatch || !IsHost || Time.unscaledTime < _rematchAt) return;
            if (!CanStartHere(out _)) { if (Time.unscaledTime > _rematchAt + 8f) _rematchAt = -1f; return; }
            _rematchAt = -1f;
            HostStartMatch();
        }

        // ================================================================= room / messages

        private static void OnRoomChanged()
        {
            Names.Clear();
            foreach (var e in Client.Roster) Names[e.Slot] = e.Name;
            if (!Client.InRoom) { Bots.Clear(); MapChoice = -1; return; }

            // Newcomers can't know what was said before they joined, so everyone re-announces on every roster change.
            Picks[Client.Slot] = Me;
            SendMyPick();
            if (IsHost) { SendMap(); if (Bots.Count > 0) BroadcastBots(); }
        }

        private static void OnReliable(int slot, byte[] data)
        {
            var r = new ByteReader(data);
            byte type = r.U8();
            switch (type)
            {
                case Msg.MatchStart:
                    if (slot != Client.HostSlot) return;
                    var m = MatchStartMsg.Read(r);
                    if (m != null) BeginMatch(m);
                    break;
                case Msg.Die:
                    ApplyRemoteDie(DieMsg.Read(r), slot);
                    break;
                case Msg.NextRound:
                    if (slot != Client.HostSlot) return;
                    uint seed = r.U32();
                    if (r.Ok) _pendingContinueSeed = seed;
                    break;
                case Msg.MatchAbort:
                    if (slot != Client.HostSlot) return;
                    if (InMatch) { Say("Host ended the match"); LocalQuitToMenu(); }
                    break;
                case Msg.Pick:
                    var pk = new CharPick(r.U16(), r.U16());
                    if (r.Ok) { Picks[slot] = pk; BotsChanged?.Invoke(); }
                    break;
                case Msg.Bots:
                    if (slot != Client.HostSlot) return;
                    int nb = r.U8();
                    var list = new List<CharPick>();
                    for (int i = 0; i < nb && r.Ok; i++) list.Add(new CharPick(r.U16(), r.U16()));
                    if (r.Ok) { Bots.Clear(); Bots.AddRange(list); BotsChanged?.Invoke(); }
                    break;
                case Msg.Map:
                    if (slot != Client.HostSlot) return;
                    int mv = r.U16();
                    if (r.Ok) { MapChoice = mv == 0xFFFF ? -1 : mv; BotsChanged?.Invoke(); }
                    break;
            }
        }

        // ================================================================= helpers

        public static Player FindPlayer(int slot)
        {
            if (!Singleton<GameManager>.InstanceExists) return null;
            var list = Singleton<GameManager>.Instance.players;
            for (int i = 0; i < list.Count; i++) if (list[i] != null && list[i].playerID == slot) return list[i];
            return null;
        }

        public static NetInput NetFor(int slot)
        {
            NetBySlot.TryGetValue(slot, out var ni); return ni;
        }
    }
}
