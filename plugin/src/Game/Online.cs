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

        public static readonly Dictionary<int, int> Picks = new Dictionary<int, int>();  // slot -> index into unlocked characters
        public static readonly Dictionary<int, string> Names = new Dictionary<int, string>();
        public static int MyPick;

        /// <summary>Bots in the lobby (character pick for each). Owned by the host and mirrored to everyone.</summary>
        public static readonly List<int> Bots = new List<int>();
        public static event Action BotsChanged;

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
            Client.Disconnected += why => { Say("Disconnected: " + why); Names.Clear(); Picks.Clear(); };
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

            var sm = Singleton<SettingsManager>.Instance;
            var settings = JsonUtility.FromJson<MatchSettings>(JsonUtility.ToJson(sm.MatchSettings));
            settings.includeTutorial = false;
            if (!Plugin.AllowPowerups.Value) settings.availablePowerups = PowerupType.None;

            var m = new MatchStartMsg
            {
                Seed = (uint)UnityEngine.Random.Range(1, int.MaxValue),
                MatchType = (int)SettingsManager.MatchType.DeathMatch,
                TeamMatch = sm.teamMatch,
                ScoreGoal = Mathf.Clamp(Plugin.ScoreGoal.Value, 1, 50),
                SettingsJson = JsonUtility.ToJson(settings),
            };

            var cells = UnlockedCells();
            var taken = new HashSet<int>();
            foreach (var e in Client.Roster)
            {
                int pick = Picks.ContainsKey(e.Slot) ? Picks[e.Slot] : e.Slot;
                pick = ((pick % cells.Count) + cells.Count) % cells.Count;
                for (int guard = 0; guard < cells.Count && taken.Contains(pick); guard++) pick = (pick + 1) % cells.Count;
                taken.Add(pick);
                m.Players.Add(new RosterSpec
                {
                    Slot = e.Slot,
                    Cell = cells[pick],
                    Team = m.TeamMatch ? 1 + (e.Slot % 2) : 0,
                    Name = e.Name,
                });
            }

            // Bots take the lowest uiPlayer indices that no human is using.
            var usedSlots = new HashSet<int>(m.Players.Select(p => p.Slot));
            int nextFree = 0;
            for (int i = 0; i < Bots.Count; i++)
            {
                while (usedSlots.Contains(nextFree)) nextFree++;
                int pick = ((Bots[i] % cells.Count) + cells.Count) % cells.Count;
                for (int guard = 0; guard < cells.Count && taken.Contains(pick); guard++) pick = (pick + 1) % cells.Count;
                taken.Add(pick); usedSlots.Add(nextFree);
                m.Players.Add(new RosterSpec { Slot = nextFree, Cell = cells[pick], Team = m.TeamMatch ? 1 + (nextFree % 2) : 0, IsBot = true, Name = "Bot " + (i + 1) });
            }
            if (m.Players.Count < 2) { Say("Need at least 2 players in the lobby"); return; }
            if (m.Players.Count > 8) { Say("Too many players (max 8)"); return; }

            Client.SendReliable(m.Write());
            Client.SetInMatch(true);
            BeginMatch(m);   // the relay does not echo to the sender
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

        public static List<int> UnlockedCells()
        {
            var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
            var list = new List<int>();
            for (int i = 0; i < lobby.characterGridCells.Length; i++)
            {
                var c = lobby.characterGridCells[i];
                if (c != null && c.currentCharacter != null && Singleton<GameManager>.Instance.IsCharacterUnlocked(c.currentCharacter.characterType))
                    list.Add(i);
            }
            if (list.Count == 0) list.Add(0);
            return list;
        }

        public static string CharacterName(int unlockedIndex)
        {
            try
            {
                var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
                var cells = UnlockedCells();
                int idx = ((unlockedIndex % cells.Count) + cells.Count) % cells.Count;
                return lobby.characterGridCells[cells[idx]].currentCharacter.characterType.ToString();
            }
            catch (Exception) { return "?"; }
        }

        public static UICharacterGridCell CellFor(int pick)
        {
            try
            {
                var lobby = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
                var cells = UnlockedCells();
                int idx = ((pick % cells.Count) + cells.Count) % cells.Count;
                return lobby.characterGridCells[cells[idx]];
            }
            catch (Exception) { return null; }
        }

        public static Sprite CharacterSprite(int pick)
        {
            var c = CellFor(pick);
            return c != null && c.currentCharacter != null ? c.currentCharacter.lobbySpriteIdle : null;
        }

        // ---- bots (lobby side) ----

        public static void HostAddBot()
        {
            if (!IsHost || InMatch) return;
            int cap = Math.Min(Client.MaxPlayers, 8);
            if (Client.Roster.Count + Bots.Count >= cap) { Say("The lobby is full"); return; }
            int n = Math.Max(1, UnlockedCount());
            Bots.Add((Client.Roster.Count + Bots.Count * 3 + 2) % n);
            BroadcastBots();
        }

        public static void HostRemoveBot()
        {
            if (!IsHost || InMatch || Bots.Count == 0) return;
            Bots.RemoveAt(Bots.Count - 1);
            BroadcastBots();
        }

        private static void BroadcastBots()
        {
            var w = new ByteWriter(12).U8(Msg.Bots).U8(Bots.Count);
            foreach (var b in Bots) w.U8(b & 0xFF);
            Client.SendReliable(w);
            BotsChanged?.Invoke();
        }

        public static int UnlockedCount()
        {
            try { return UnlockedCells().Count; } catch (Exception) { return 1; }
        }

        public static void SetMyPick(int pick)
        {
            MyPick = pick;
            if (Client.InRoom) Client.SendReliable(new ByteWriter(4).U8(Msg.Pick).U8(pick & 0xFF));
            Picks[LocalSlot] = pick;
        }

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

                MatchSeed = RoundSeed = m.Seed;
                Names.Clear();
                NetBySlot.Clear();
                BotSlots.Clear(); HostedBots.Clear();
                foreach (var bs in m.Players) if (bs.IsBot) BotSlots.Add(bs.Slot);
                _pendingContinueSeed = null;

                lobby.ResetAllPlayers();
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
                        up.character = lobby.characterGridCells[spec.Cell].currentCharacter;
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
            if (IsHost && InMatch) Client.SendReliable(new ByteWriter(2).U8(Msg.MatchAbort));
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
            InMatch = false;
            NetBySlot.Clear(); HostedBots.Clear(); BotSlots.Clear();
            _pendingContinueSeed = null;
            if (IsHost) Client.SetInMatch(false);
            BFOnline.Menu.OnlineUi.OnMatchStateChanged(false);
            Say("Match ended");
        }

        // ================================================================= room / messages

        private static void OnRoomChanged()
        {
            Names.Clear();
            foreach (var e in Client.Roster) Names[e.Slot] = e.Name;
            if (Client.InRoom && !Picks.ContainsKey(Client.Slot)) SetMyPick(MyPick == 0 ? Client.Slot : MyPick);
            if (!Client.InRoom) Bots.Clear();
            else if (IsHost) { if (Bots.Count > 0) BroadcastBots(); }
            else if (Client.HostSlot < 0) Bots.Clear();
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
                    int pick = r.U8();
                    if (r.Ok) { Picks[slot] = pick; BotsChanged?.Invoke(); }
                    break;
                case Msg.Bots:
                    if (slot != Client.HostSlot) return;
                    int nb = r.U8();
                    var list = new List<int>();
                    for (int i = 0; i < nb && r.Ok; i++) list.Add(r.U8());
                    if (r.Ok) { Bots.Clear(); Bots.AddRange(list); BotsChanged?.Invoke(); }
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
