using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BFOnline.Game;
using BFOnline.Net;
using BFOnline.Quick;
using BoomerangFu.Common.Helpers;
using DG.Tweening;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace BFOnline.Menu
{
    /// <summary>
    /// The online screens. They are built by cloning the Main menu's own button stack (UIButton + UIButtonStyle,
    /// MikadoBold text, teal rounded sprite) so they inherit the game's pop-in, select/submit bounce, sounds,
    /// camera shake, controller rumble and Rewired navigation. Every page is a sibling of the Main menu's Content.
    /// </summary>
    public static class OnlineUi
    {
        // ---------------------------------------------------------------- scaffolding
        private static UIMenuMain _main;
        private static RectTransform _wrapper, _mainContent, _content, _roster;
        private static GameObject _btnTemplate;
        private static TextMeshProUGUI _textTemplate;
        private static Material _outlineMat;
        private static Sprite _panelSprite;

        public static bool IsOpen { get; private set; }
        /// <summary>True while the game's own character screen is open for choosing our online character.</summary>
        public static bool Selecting { get; private set; }
        private static string _selectReturn;
        private static float _readyAt = -1f;
        private static UIMenuLobby _lobby;
        public static bool BypassStart;
        private static string _page = "";
        private static readonly List<Selectable> Sel = new List<Selectable>();
        private static TextMeshProUGUI _status;
        private static string _statusText = "";
        private static bool _statusError;
        private static bool _typing;
        private static int _backFrame = -1;
        private static float _nextListPoll;
        private static bool _subscribed;
        private static string _listSig;

        // form state that survives page rebuilds
        private static string _server, _pin, _name, _lobbyName, _code = "";
        private static bool _public = true;
        private static int _maxPlayers = 4;

        // Quick Play
        private static bool _quickSession;            // we are in (or entering) a Quick Play game
        private static string _quickPin, _quickCode = "";
        private static QuickState _lastQuickState = QuickState.Idle;
        private static bool _quickConnecting;
        private static float _quickRevertAt = -1f;

        private static readonly Color Cream = new Color(1f, 0.98f, 0.965f);
        private static readonly Color Ink = new Color(0.286f, 0.118f, 0.290f);
        private static readonly Color Teal = new Color(0.18f, 0.541f, 0.569f);

        // ---------------------------------------------------------------- entry points

        /// <summary>Called from the Start-button patch. Returns false if the screens couldn't be set up (then the normal Start runs).</summary>
        public static bool TryOpen()
        {
            try
            {
                if (!EnsureSetup()) return false;
                Subscribe();
                IsOpen = true;
                _mainContent.gameObject.SetActive(false);
                _content.gameObject.SetActive(true);
                SetDlcTextHidden(true);
                Go("mode", animate: true);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Online menu failed to open, falling back to the normal Start: " + e);
                IsOpen = false;
                try { _content?.gameObject.SetActive(false); _mainContent?.gameObject.SetActive(true); } catch { }
                return false;
            }
        }

        /// <summary>Back to the plain Main menu.</summary>
        public static void Close()
        {
            if (!IsOpen) return;
            IsOpen = false;
            _page = "";
            SetNav(true);
            ClearPage();
            SetDlcTextHidden(false);
            if (_content != null) _content.gameObject.SetActive(false);
            if (_mainContent != null)
            {
                _mainContent.gameObject.SetActive(true);
                var start = _mainContent.Find("BTN_Start");
                if (start != null) Singleton<UIManager>.Instance.SetSelectedGameObject(start.gameObject);
            }
        }

        /// <summary>Called when a match ends or a match starts, so the screens follow the game state.</summary>
        public static void OnMatchStateChanged(bool inMatch)
        {
            if (inMatch) { HardReset(); return; }
            _wantRoomPage = Online.Client.InRoom;
        }

        private static bool _wantRoomPage;
        private static GameObject _dlcText;
        private static bool _dlcWasActive;

        private static void SetDlcTextHidden(bool hidden)
        {
            try
            {
                if (_dlcText == null && _wrapper != null)
                {
                    var hdr = _wrapper.Find("Header");
                    var t = hdr != null ? hdr.GetComponentsInChildren<Transform>(true).FirstOrDefault(x => x.name == "DLCs" && x.parent != null && x.parent.name == "Header_Logo") : null;
                    _dlcText = t != null ? t.gameObject : null;
                }
                if (_dlcText == null) return;
                if (hidden) { _dlcWasActive = _dlcText.activeSelf; _dlcText.SetActive(false); }
                else if (_dlcWasActive) _dlcText.SetActive(true);
            }
            catch (Exception) { }
        }

        /// <summary>Per-frame housekeeping from OnlineRuntime.Update.</summary>
        public static void Tick()
        {
            if (IsOpen && Selecting) { SelectTick(); return; }
            if (!IsOpen)
            {
                // After a match, return to the lobby screen once the Main menu is showing again.
                if (_wantRoomPage && Online.Client.InRoom && !Online.InMatch && _main != null && _main.gameObject.activeInHierarchy && Singleton<GameManager>.Instance.gameState == GameManager.GameState.Menu)
                {
                    _wantRoomPage = false;
                    if (EnsureSetup()) { Subscribe(); IsOpen = true; _mainContent.gameObject.SetActive(false); _content.gameObject.SetActive(true); SetDlcTextHidden(true); Go("room", true); }
                }
                return;
            }

            if (_main == null || !_main.gameObject.activeInHierarchy) { HardReset(); return; }

            TickQuick();
            if (Input.GetKeyDown(KeyCode.Escape) && !_typing) BackPressed();

            if (_page == "browse" && Time.unscaledTime >= _nextListPoll && Online.Client.Connected)
            {
                _nextListPoll = Time.unscaledTime + 2f;
                Online.Client.ListRooms();
            }
        }

        // ---------------------------------------------------------------- the game's own character screen

        /// <summary>Opens the real lobby screen (grid, hats, alt characters, DLC locks) so you pick exactly as you would locally.</summary>
        private static void OpenCharacterSelect()
        {
            var ui = Singleton<UIManager>.Instance;
            _lobby = ui.GetMenu(UIMenuBase.MenuType.Lobby) as UIMenuLobby;
            if (_lobby == null) { SetStatus("Couldn't open the character screen", true); return; }
            Selecting = true; _selectReturn = _page; _readyAt = -1f;
            SetNav(true);
            ui.PushMenu(_lobby);
            _lobby.ResetAllPlayers();
            try
            {
                var sb = new System.Text.StringBuilder("character screen slots:");
                foreach (var up in _lobby.uiPlayers)
                    sb.Append(" [").Append(up.playerID).Append(' ').Append(up.readyState).Append(' ').Append(up.inputDevice).Append(" active=").Append(up.gameObject.activeSelf)
                      .Append(" rw=").Append(up.rewiredPlayer != null ? up.rewiredPlayer.id.ToString() : "null").Append(']');
                Plugin.Log.LogInfo(sb.ToString());
            }
            catch (Exception) { }
        }

        private static void SelectTick()
        {
            var ui = Singleton<UIManager>.Instance;
            if (ui.GetCurrentMenu() != _lobby) { FinishSelect(); return; }   // the player backed out, or we closed it

            UILobbyPlayer ready = null;
            foreach (var up in _lobby.uiPlayers)
                if (up.readyState == UILobbyPlayer.ReadyState.Ready && up.playerType == PlayerType.Human && up.character != null) { ready = up; break; }
            if (ready == null) { _readyAt = -1f; return; }

            // Let the game's "ready" pop play for a moment, then take the choice and go back.
            if (_readyAt < 0f) _readyAt = Time.unscaledTime + 0.9f;
            if (Time.unscaledTime < _readyAt) return;
            _readyAt = -1f;
            Online.SetMyChar(new CharPick((int)ready.character.characterType, (int)ready.character.equippedHat));
            _lobby.UIResponse_Close();
        }

        private static void FinishSelect()
        {
            Selecting = false; _readyAt = -1f;
            if (!IsOpen || _main == null) return;
            _mainContent.gameObject.SetActive(false);
            _content.gameObject.SetActive(true);
            SetDlcTextHidden(true);
            Go(string.IsNullOrEmpty(_selectReturn) ? "lobbies" : _selectReturn, true);
        }

        private static void HardReset()
        {
            if (!IsOpen) return;
            IsOpen = false; _page = ""; _typing = false; Selecting = false;
            SetNav(true);
            try { ClearPage(); } catch { }
            SetDlcTextHidden(false);
            if (_content != null) _content.gameObject.SetActive(false);
            if (_mainContent != null) _mainContent.gameObject.SetActive(true);
        }

        // ---------------------------------------------------------------- setup

        private static bool EnsureSetup()
        {
            if (_content != null && _btnTemplate != null) return true;
            if (!Singleton<UIManager>.InstanceExists) return false;

            _main = Singleton<UIManager>.Instance.GetMenu(UIMenuBase.MenuType.Main) as UIMenuMain;
            if (_main == null) return false;
            _wrapper = _main.transform.Find("Wrapper") as RectTransform;
            _mainContent = _wrapper != null ? _wrapper.Find("Content") as RectTransform : null;
            var optionsBtn = _mainContent != null ? _mainContent.Find("BTN_Options") : null;
            if (optionsBtn == null) { Plugin.Log.LogWarning("Main menu layout not as expected (no Wrapper/Content/BTN_Options)"); return false; }

            // A pristine, inactive copy of one of the game's buttons that every online button is stamped from.
            _btnTemplate = Object.Instantiate(optionsBtn.gameObject, _wrapper);
            _btnTemplate.name = "OnlineButtonTemplate";
            _btnTemplate.SetActive(false);
            _btnTemplate.transform.localScale = Vector3.one;
            foreach (var l in _btnTemplate.GetComponentsInChildren<MonoBehaviour>(true).Where(m => m != null && m.GetType().Name == "Localize").ToList())
                Object.DestroyImmediate(l);
            var tb = _btnTemplate.GetComponent<UIButton>();
            DisablePersistent(tb.onClick);
            _textTemplate = _btnTemplate.GetComponentInChildren<TextMeshProUGUI>(true);
            _panelSprite = _btnTemplate.GetComponent<Image>().sprite;
            _outlineMat = Resources.FindObjectsOfTypeAll<Material>().FirstOrDefault(m => m.name == "MikadoBold SDF Material Outline");

            // The page container: the Main menu's Content (same anchors, right-aligned vertical layout), minus its buttons.
            var go = Object.Instantiate(_mainContent.gameObject, _wrapper);
            go.name = "OnlineContent";
            go.SetActive(false);
            foreach (var r in go.GetComponents<UINavigationRefresher>()) Object.DestroyImmediate(r);
            for (int i = go.transform.childCount - 1; i >= 0; i--) Object.DestroyImmediate(go.transform.GetChild(i).gameObject);
            _content = (RectTransform)go.transform;

            _server = Plugin.Server.Value; _pin = Plugin.ServerPin.Value; _name = Plugin.PlayerName.Value;
            _lobbyName = _name + "'s lobby";
            return true;
        }

        private static void Subscribe()
        {
            if (_subscribed) return;
            _subscribed = true;
            var c = Online.Client;
            c.Connected_ += () => { if (IsOpen && (_page == "server")) Go("lobbies", true); };
            c.Disconnected += why =>
            {
                if (!IsOpen) return;
                _quickConnecting = false;
                SetStatus(_quickSession ? "Couldn't connect: " + why : "Disconnected: " + why, true);
                if (_quickSession) { QuickPlay.Stop(); if (_page != "mode" && _page != "online" && _page != "quick" && _page != "quickjoin") Go("quick", true, keepStatus: true); else if (_page == "quickjoin") Refresh(); }
                else if (_page != "server" && _page != "mode" && _page != "online") Go("server", true, keepStatus: true);
            };
            c.RoomChanged += () =>
            {
                if (!IsOpen) return;
                if (_page != "room") Go("room", true); else RefreshRoom();
                if (Online.Client.InRoom && _statusText.Length > 0 && !_statusError) { _statusText = ""; }
            };
            c.RoomLeft += why => { if (IsOpen && _page == "room") Go("lobbies", true); };
            c.LobbyListChanged += () =>
            {
                if (!IsOpen || _page != "browse") return;
                // Only rebuild when something actually changed: a rebuild would swallow a button press in flight.
                string sig = string.Join("|", c.Lobbies.Select(l => l.Code + l.Name + l.Players + "/" + l.Max + l.InMatch));
                if (sig == _listSig) return;
                _listSig = sig;
                Refresh();
            };
            c.Error += m => { if (IsOpen) SetStatus(m, true); };
            Online.BotsChanged += () => { if (IsOpen && _page == "room") RefreshRoom(); };
        }

        public static void SetStatus(string text, bool error = false)
        {
            _statusText = text ?? ""; _statusError = error;
            if (_status != null)
            {
                _status.text = _statusText;
                _status.color = error ? new Color(0.62f, 0.1f, 0.12f) : Ink;
            }
        }

        // ---------------------------------------------------------------- page switching

        private static void Go(string page, bool animate, bool keepStatus = false)
        {
            if (!IsOpen) return;
            if (animate && !keepStatus && page != _page) { _statusText = ""; _statusError = false; }
            int keep = animate ? -1 : SelectedIndex();
            if (page == "browse" && animate) _listSig = null;
            _page = page;
            _typing = false;
            SetNav(true);
            ClearPage();

            switch (page)
            {
                case "mode": PageMode(); break;
                case "server": PageServer(); break;
                case "lobbies": PageLobbies(); break;
                case "browse": PageBrowse(); break;
                case "create": PageCreate(); break;
                case "joincode": PageJoinCode(); break;
                case "room": PageRoom(); break;
                case "map": PageMap(); break;
                case "online": PageOnline(); break;
                case "quickinstall": PageQuickInstall(); break;
                case "quick": PageQuick(); break;
                case "quickhost": PageQuickHost(); break;
                case "quickjoin": PageQuickJoin(); break;
            }
            FinishPage(animate, keep);
        }

        private static void Refresh() { Go(_page, animate: false); }

        private static void RefreshRoom() { Go("room", animate: false); }

        private static void BackPressed()
        {
            if (Time.frameCount == _backFrame) return;
            _backFrame = Time.frameCount;
            switch (_page)
            {
                case "mode": Close(); break;
                case "server": Go("online", true); break;
                case "lobbies": Go("online", true); break;
                case "browse":
                case "create":
                case "joincode": Go("lobbies", true); break;
                case "map": Go("room", true); break;
                case "online": Go("mode", true); break;
                case "quickinstall":
                case "quick": Go("online", true); break;
                case "quickhost":
                case "quickjoin": if (!QuickPlay.Busy) Go("quick", true); break;
                case "room": break; // leaving a lobby is deliberate: use the Leave button
            }
        }

        private static int SelectedIndex()
        {
            var cur = EventSystem.current != null ? EventSystem.current.currentSelectedGameObject : null;
            if (cur == null) return -1;
            for (int i = 0; i < Sel.Count; i++) if (Sel[i] != null && Sel[i].gameObject == cur) return i;
            return -1;
        }

        private static void ClearPage()
        {
            Sel.Clear();
            _status = null;
            if (_content != null)
                for (int i = _content.childCount - 1; i >= 0; i--) Object.DestroyImmediate(_content.GetChild(i).gameObject);
            if (_roster != null) { Object.DestroyImmediate(_roster.gameObject); _roster = null; }
        }

        private static void FinishPage(bool animate, int keepIndex)
        {
            if (Sel.Count > 1) NavigationHelper.SetupVerticalNavigation(Sel.ToArray(), wrap: false);

            int pick = keepIndex >= 0 ? Mathf.Min(keepIndex, Sel.Count - 1) : FirstInteractable();
            if (pick >= 0 && Sel.Count > 0) Singleton<UIManager>.Instance.SetSelectedGameObject(Sel[pick].gameObject);

            LayoutRebuilder.ForceRebuildLayoutImmediate(_content);

            if (!animate) return;
            // Same pop-in the Main menu uses for its buttons: scale 0 -> 1, OutBack, staggered.
            var targets = new List<RectTransform>();
            foreach (Transform t in _content) targets.Add((RectTransform)t);
            if (_roster != null) targets.Add(_roster);
            float delay = 0.05f;
            SetNav(false);
            for (int i = 0; i < targets.Count; i++)
            {
                var rt = targets[i];
                rt.DOKill();
                rt.localScale = Vector3.zero;
                rt.DOScale(Vector3.one, 0.3f).SetEase(Ease.OutBack).SetDelay(delay).SetUpdate(true);
                delay += 0.06f;
            }
            DOVirtual.DelayedCall(delay + 0.3f, () => { if (IsOpen && !_typing) SetNav(true); }).SetUpdate(true);
        }

        private static int FirstInteractable()
        {
            for (int i = 0; i < Sel.Count; i++) if (Sel[i] != null && Sel[i].interactable) return i;
            return Sel.Count > 0 ? 0 : -1;
        }

        private static void SetNav(bool on)
        {
            try { var es = Singleton<UIManager>.Instance.eventSystem; if (es != null) es.sendNavigationEvents = on; } catch { }
        }

        // ---------------------------------------------------------------- pages

        private static void PageMode()
        {
            Title("Choose a mode");
            Button("Local Multiplayer", () => { Close(); BypassStart = true; try { _main.UIResponse_Start(); } finally { BypassStart = false; } });
            Button("Online Multiplayer", () =>
            {
                if (Online.Client.InRoom) Go("room", true);
                else Go("online", true);
            });
            Button("Back", Close);
        }

        // ---------------------------------------------------------------- Quick Play

        /// <summary>The first online choice: Quick Play (recommended, free, no server) or a dedicated server.</summary>
        private static void PageOnline()
        {
            Title("Play online");
            Button("Quick Play  (recommended)", () => { _quickSession = true; Go(QuickPlay.IsInstalled ? "quick" : "quickinstall", true); }, size: 50f);
            Label("Free and simple: host from your PC, friends join with a code", 30);
            Button("Dedicated server", () =>
            {
                _quickSession = false;
                if (Online.Client.Connected && !Online.Client.IsWebSocket) Go("lobbies", true); else Go("server", true);
            }, size: 50f);
            Label("Your own always-on server: lobby list, saved settings", 30);
            Button("Back", () => Go("mode", true));
        }

        private static void PageQuickInstall()
        {
            Title("Quick Play");
            Label("One-time setup: a small helper is downloaded from GitHub", 34);
            Label("(about 55 MB, then you never need to do this again)", 30);
            _status = Label(QuickPlay.State == QuickState.Failed ? QuickPlay.Failure : QuickPlay.Status, 36, error: QuickPlay.State == QuickState.Failed);
            Button(QuickPlay.State == QuickState.Installing ? "Installing..." : "Install", () => { QuickPlay.BeginInstall(); Refresh(); }, interactable: !QuickPlay.Busy);
            Button("Back", () => { if (!QuickPlay.Busy) Go("online", true); }, interactable: !QuickPlay.Busy);
        }

        private static void PageQuick()
        {
            Title("Quick Play");
            _status = Label(_statusText, 34, error: _statusError);
            Button("Host a game", () => Go("quickhost", true));
            Button("Join with a code", () => Go("quickjoin", true));
            Button("Back", () => Go("online", true));
        }

        private static void PageQuickHost()
        {
            Title("Host a game");
            if (string.IsNullOrEmpty(_quickPin)) _quickPin = QuickPlay.RandomPin();
            bool busy = QuickPlay.Busy || _quickConnecting;
            _status = Label(QuickPlay.State == QuickState.Failed ? QuickPlay.Failure : (busy ? QuickPlay.Status : (_statusText.Length > 0 ? _statusText : "Pick a PIN for your friends, then start")), 34, error: QuickPlay.State == QuickState.Failed || _statusError);
            TextField("PIN", _quickPin, false, 12, v => _quickPin = v);
            TextField("Name", _name, false, 20, v => _name = v);
            Button(busy ? "Starting..." : "Start game", DoQuickHost, interactable: !busy);
            Button("Back", () => { if (!busy) Go("quick", true); }, interactable: !busy);
        }

        private static void PageQuickJoin()
        {
            Title("Join a game");
            _status = Label(_statusText.Length > 0 ? _statusText : "Type or paste the code your friend gave you", 34, error: _statusError);
            TextField("Code", _quickCode, false, 90, v => _quickCode = v);
            TextField("Name", _name, false, 20, v => _name = v);
            bool busy = Online.Client.Connecting;
            Button(busy ? "Joining..." : "Join", DoQuickJoin, interactable: !busy);
            Button("Back", () => Go("quick", true));
        }

        private static void DoQuickHost()
        {
            var pin = QuickPlay.CleanPin(_quickPin);
            if (pin.Length < 4) { SetStatus("The PIN needs at least 4 letters or numbers", true); return; }
            _quickPin = pin;
            if (string.IsNullOrWhiteSpace(_name)) _name = "Player";
            Plugin.PlayerName.Value = _name;
            _quickConnecting = false; _lastQuickState = QuickState.Starting;
            SetStatus("", false);
            QuickPlay.BeginHost(pin);
            Refresh();
        }

        private static void DoQuickJoin()
        {
            string url, pin, err;
            if (!QuickPlay.TryParseCode(_quickCode, out url, out pin, out err)) { SetStatus(err, true); return; }
            if (string.IsNullOrWhiteSpace(_name)) _name = "Player";
            Plugin.PlayerName.Value = _name;
            SetStatus("Connecting...", false);
            _quickSession = true;
            Online.Client.ConnectWebSocket(url, _name.Trim(), pin);
            Refresh();
        }

        /// <summary>Per-frame follow-up of the background install / host start.</summary>
        private static void TickQuick()
        {
            if (_quickRevertAt > 0 && Time.unscaledTime >= _quickRevertAt) { _quickRevertAt = -1f; if (_page == "room") RefreshRoom(); }

            var st = QuickPlay.State;
            if (_page == "quickinstall" || _page == "quickhost")
            {
                if (_status != null)
                {
                    string text = st == QuickState.Failed ? QuickPlay.Failure : QuickPlay.Status;
                    if (_status.text != text && (QuickPlay.Busy || st == QuickState.Failed)) { _status.text = text; _status.color = st == QuickState.Failed ? new Color(0.62f, 0.1f, 0.12f) : Ink; }
                }
                if (st != _lastQuickState)
                {
                    var was = _lastQuickState; _lastQuickState = st;
                    if (_page == "quickinstall" && was == QuickState.Installing && st == QuickState.Idle && QuickPlay.IsInstalled) { SetStatus("Quick Play is ready!", false); Go("quick", true, keepStatus: true); return; }
                    if (st == QuickState.Failed) { Refresh(); return; }
                }
                if (_page == "quickhost" && st == QuickState.Running && !_quickConnecting)
                {
                    // The host connects straight to its own server (no need to go out through the tunnel and back).
                    _quickConnecting = true;
                    Online.Client.ConnectWebSocket(QuickPlay.LocalUrl, _name.Trim(), QuickPlay.CleanPin(_quickPin));
                }
            }
        }

        private static void PageServer()
        {
            Title("Dedicated server");
            _status = Label(_statusText, 40, error: _statusError);
            TextField("Server", _server, false, 80, v => _server = v);
            TextField("PIN", _pin, true, 64, v => _pin = v);
            TextField("Name", _name, false, 20, v => _name = v);
            Button(Online.Client.Connecting ? "Connecting..." : "Connect", DoConnect, interactable: !Online.Client.Connecting);
            LinkButton("No server address? Click here to set one up", OpenSetupGuide);
            Button("Back", () => Go("online", true));
        }

        private static void PageLobbies()
        {
            var c = Online.Client;
            Title("Lobbies");
            _status = Label(_statusText.Length > 0 ? _statusText : "Connected" + (c.UdpReady ? "  -  " + Mathf.RoundToInt(c.RttMs) + " ms" : ""), 38, error: _statusError);
            CharacterButton();
            Button("Browse public lobbies", () => { Online.Client.ListRooms(); _nextListPoll = Time.unscaledTime + 2f; Go("browse", true); });
            Button("Create lobby", () => { _lobbyName = _name + "'s lobby"; Go("create", true); });
            Button("Join with code", () => Go("joincode", true));
            Button("Disconnect", () => { Online.Client.Disconnect(); SetStatus("", false); Go("server", true); });
        }

        private static void PageBrowse()
        {
            var list = Online.Client.Lobbies;
            Title("Public lobbies");
            if (list.Count == 0) Label("No public lobbies yet. Make one!", 42);
            foreach (var l in list.Take(6))
            {
                var lobby = l;
                bool full = lobby.Players >= lobby.Max;
                string text = lobby.Name + "   " + lobby.Players + "/" + lobby.Max + (lobby.InMatch ? "  (playing)" : full ? "  (full)" : "");
                Button(text, () => { SetStatus("Joining...", false); Online.Client.JoinRoom(lobby.Code); }, interactable: !full && !lobby.InMatch, size: 46);
            }
            Button("Back", () => Go("lobbies", true));
        }

        private static void PageCreate()
        {
            Title("New lobby");
            _status = Label(_statusText, 38, error: _statusError);
            TextField("Name", _lobbyName, false, 28, v => _lobbyName = v);
            TextMeshProUGUI vis = null;
            var visBtn = Button(_public ? "Public: anyone can join" : "Private: join code only", null);
            vis = visBtn.GetComponentInChildren<TextMeshProUGUI>(true);
            visBtn.onClick.AddListener(() => { _public = !_public; vis.text = _public ? "Public: anyone can join" : "Private: join code only"; });
            TextMeshProUGUI pl = null;
            var plBtn = Spinner("Players: " + _maxPlayers, null, step =>
            {
                _maxPlayers = Mathf.Clamp(_maxPlayers + step, 2, 8);
                pl.text = "Players: " + _maxPlayers;
            });
            pl = plBtn.GetComponentInChildren<TextMeshProUGUI>(true);
            Button("Create", () =>
            {
                SetStatus("Creating...", false);
                Online.Client.CreateRoom(_maxPlayers, _public, string.IsNullOrWhiteSpace(_lobbyName) ? _name + "'s lobby" : _lobbyName.Trim());
            });
            Button("Back", () => Go("lobbies", true));
        }

        private static void PageJoinCode()
        {
            Title("Join lobby");
            _status = Label(_statusText, 38, error: _statusError);
            TextField("Code", _code, false, 4, v => _code = (v ?? "").ToUpperInvariant());
            Button("Join", () =>
            {
                if ((_code ?? "").Trim().Length != 4) { SetStatus("Codes are 4 characters", true); return; }
                SetStatus("Joining...", false);
                Online.Client.JoinRoom(_code.Trim());
            });
            Button("Back", () => Go("lobbies", true));
        }

        private static void PageRoom()
        {
            var c = Online.Client;
            bool quick = c.IsWebSocket;
            if (quick)
            {
                Title("Quick Play");
                _status = Label(c.IsHost && !string.IsNullOrEmpty(QuickPlay.ShareCode) ? "Game code:  " + QuickPlay.ShareCode : "Waiting for the host to start", 36, error: false);
                if (c.IsHost && !string.IsNullOrEmpty(QuickPlay.ShareCode))
                {
                    string code = QuickPlay.ShareCode;
                    LinkButton("Copy the code", () =>
                    {
                        GUIUtility.systemCopyBuffer = code;
                        if (_status != null) _status.text = "Copied! Send it to your friends";
                        _quickRevertAt = Time.unscaledTime + 2.5f;
                    });
                }
            }
            else
            {
                Title((string.IsNullOrEmpty(c.LobbyName) ? "Lobby" : c.LobbyName));
                _status = Label(_statusText.Length > 0 ? _statusText : "Code " + c.RoomCode + (c.RoomPublic ? "  -  public" : "  -  private"), 38, error: _statusError);
            }
            BuildRoster();
            if (!Online.InMatch)
            {
                CharacterButton();
                if (c.IsHost)
                {
                    // Map: opens the picker page (preview images + Random)
                    var mapAsset = Online.MapAsset(Online.MapChoice);
                    var mapBtn = Button("Map: " + Online.MapName(Online.MapChoice), () => Go("map", true));
                    if (mapAsset != null && mapAsset.mapSprite != null) AddPortrait(mapBtn.transform, mapAsset.mapSprite);

                    // Bots: Right adds one, Left removes one (or press to add)
                    int total = c.Roster.Count + Online.Bots.Count;
                    int cap = Mathf.Min(c.MaxPlayers, 8);
                    TextMeshProUGUI botText = null;
                    var botBtn = Spinner("Bots: " + Online.Bots.Count, null, step =>
                    {
                        if (step > 0) Online.HostAddBot(); else Online.HostRemoveBot();
                    });
                    botText = botBtn.GetComponentInChildren<TextMeshProUGUI>(true);
                    botBtn.interactable = true;

                    string why;
                    bool can = total >= 2 && Online.CanStartHere(out why);
                    Button(total >= 2 ? "Start match" : "Start match (need 2+)", () => Online.HostStartMatch(), interactable: can);
                }
                else
                {
                    Label("Map: " + Online.MapName(Online.MapChoice) + "   -   waiting for the host", 38);
                }
            }
            Button(quick ? "Leave game" : "Leave lobby", () =>
            {
                if (Online.InMatch) Online.LocalQuitToMenu();
                if (quick) { c.Disconnect(); QuickPlay.Stop(); _quickConnecting = false; SetStatus("", false); Go("quick", true); }
                else { c.LeaveRoom(); Go("lobbies", true); }
            });
        }

        // ---------------------------------------------------------------- map picker

        private static Image _mapImage;
        private static TextMeshProUGUI _mapCaption, _mapQuestion;

        private static void PageMap()
        {
            Title("Choose the map");
            var options = new List<int> { -1 };
            options.AddRange(Online.EligibleMaps());

            BuildMapPreview();
            Action refreshPreview = () => UpdateMapPreview(Online.MapChoice);

            TextMeshProUGUI txt = null;
            var spin = Spinner("", null, step =>
            {
                int pos = options.IndexOf(Online.MapChoice); if (pos < 0) pos = 0;
                pos = ((pos + step) % options.Count + options.Count) % options.Count;
                Online.HostSetMap(options[pos]);              // also tells everyone in the lobby
                txt.text = "<  " + Online.MapName(options[pos]) + "  >";
                refreshPreview();
            });
            txt = spin.GetComponentInChildren<TextMeshProUGUI>(true);
            txt.text = "<  " + Online.MapName(Online.MapChoice) + "  >";
            refreshPreview();
            Button("Random every round", () =>
            {
                Online.HostSetMap(-1); txt.text = "<  Random  >"; refreshPreview();
            });
            Button("Done", () => Go("room", true));
        }

        private static void BuildMapPreview()
        {
            var go = new GameObject("OnlineMapPreview", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            go.transform.SetParent(_wrapper, false);
            _roster = (RectTransform)go.transform;    // reuse the left-hand panel slot so it is cleaned up and animated like the roster
            _roster.anchorMin = _roster.anchorMax = new Vector2(0f, 0.5f);
            _roster.pivot = new Vector2(0f, 0.5f);
            _roster.anchoredPosition = new Vector2(90f, -70f);
            _roster.sizeDelta = new Vector2(760f, 0f);
            var bg = go.GetComponent<Image>(); bg.sprite = _panelSprite; bg.type = Image.Type.Sliced; bg.color = new Color(0.07f, 0.16f, 0.2f, 0.7f); bg.raycastTarget = false;
            var v = go.GetComponent<VerticalLayoutGroup>();
            v.spacing = 12; v.padding = new RectOffset(26, 26, 26, 22); v.childAlignment = TextAnchor.UpperCenter;
            v.childControlWidth = true; v.childControlHeight = true; v.childForceExpandWidth = true; v.childForceExpandHeight = false;
            go.GetComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var frame = new GameObject("Frame", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            frame.transform.SetParent(go.transform, false);
            var fi = frame.GetComponent<Image>(); fi.sprite = _panelSprite; fi.type = Image.Type.Sliced; fi.color = new Color(0.95f, 0.93f, 0.88f, 1f); fi.raycastTarget = false;
            var fle = frame.GetComponent<LayoutElement>(); fle.preferredWidth = 708; fle.preferredHeight = 398; fle.minHeight = 398;

            var imgGo = new GameObject("Map", typeof(RectTransform), typeof(Image));
            imgGo.transform.SetParent(frame.transform, false);
            var ir = (RectTransform)imgGo.transform; ir.anchorMin = Vector2.zero; ir.anchorMax = Vector2.one; ir.offsetMin = new Vector2(12, 12); ir.offsetMax = new Vector2(-12, -12);
            _mapImage = imgGo.GetComponent<Image>(); _mapImage.preserveAspect = true; _mapImage.raycastTarget = false;

            _mapQuestion = MakeText(frame.transform, "?", 200, Ink, false, TextAlignmentOptions.Center);
            Stretch((RectTransform)_mapQuestion.transform, 0, 0, 0, 0);

            _mapCaption = MakeText(go.transform, "", 46, Cream, false, TextAlignmentOptions.Center);
        }

        private static void UpdateMapPreview(int idx)
        {
            var a = Online.MapAsset(idx);
            bool has = idx >= 0 && a != null && a.mapSprite != null;
            if (_mapImage != null) { _mapImage.sprite = has ? a.mapSprite : null; _mapImage.enabled = has; }
            if (_mapQuestion != null) _mapQuestion.gameObject.SetActive(!has);
            if (_mapCaption != null) _mapCaption.text = idx < 0 ? "A different map every round" : Online.MapName(idx);
        }

        // ---------------------------------------------------------------- roster panel

        private static void BuildRoster()
        {
            var c = Online.Client;
            var go = new GameObject("OnlineRoster", typeof(RectTransform), typeof(Image), typeof(VerticalLayoutGroup), typeof(ContentSizeFitter));
            go.transform.SetParent(_wrapper, false);
            _roster = (RectTransform)go.transform;
            _roster.anchorMin = _roster.anchorMax = new Vector2(0f, 0.5f);
            _roster.pivot = new Vector2(0f, 0.5f);
            _roster.anchoredPosition = new Vector2(120f, -90f);
            _roster.sizeDelta = new Vector2(640f, 0f);
            var bg = go.GetComponent<Image>(); bg.sprite = _panelSprite; bg.type = Image.Type.Sliced; bg.color = new Color(0.07f, 0.16f, 0.2f, 0.62f); bg.raycastTarget = false;
            var v = go.GetComponent<VerticalLayoutGroup>();
            v.spacing = 12; v.padding = new RectOffset(24, 24, 24, 24); v.childAlignment = TextAnchor.UpperLeft;
            v.childControlWidth = true; v.childControlHeight = true; v.childForceExpandWidth = true; v.childForceExpandHeight = false;
            go.GetComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            var seen = new HashSet<int>();
            foreach (var e in c.Roster.OrderBy(x => x.Slot))
            {
                var pick = Online.PickFor(e.Slot);
                bool dup = !seen.Add(pick.Type);
                Chip(_roster, e.Name, e.Slot == c.HostSlot ? "HOST" : (e.Slot == c.Slot ? "YOU" : ""), pick, dup);
            }
            for (int i = 0; i < Online.Bots.Count; i++)
            {
                bool dup = !seen.Add(Online.Bots[i].Type);
                Chip(_roster, "Bot " + (i + 1), "BOT", Online.Bots[i], dup);
            }
            _roster.gameObject.SetActive(true);
        }

        private static void Chip(RectTransform parent, string name, string tag, CharPick pick, bool duplicate)
        {
            var go = new GameObject("Chip", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>(); img.sprite = _panelSprite; img.type = Image.Type.Sliced; img.raycastTarget = false;
            img.color = Online.ColorOf(pick);
            var h = go.GetComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(14, 22, 6, 6); h.spacing = 16; h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = true; h.childControlHeight = true; h.childForceExpandWidth = false; h.childForceExpandHeight = false;

            var portrait = new GameObject("Portrait", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            portrait.transform.SetParent(go.transform, false);
            var pi = portrait.GetComponent<Image>(); pi.sprite = Online.SpriteOf(pick); pi.preserveAspect = true; pi.raycastTarget = false;
            pi.enabled = pi.sprite != null;
            var le = portrait.GetComponent<LayoutElement>(); le.preferredWidth = 92; le.preferredHeight = 92; le.minWidth = 92; le.minHeight = 92;

            // name on top, character (+ hat) underneath
            var col = new GameObject("Names", typeof(RectTransform), typeof(VerticalLayoutGroup), typeof(LayoutElement));
            col.transform.SetParent(go.transform, false);
            var vl = col.GetComponent<VerticalLayoutGroup>(); vl.childAlignment = TextAnchor.MiddleLeft; vl.spacing = -4;
            vl.childControlWidth = true; vl.childControlHeight = true; vl.childForceExpandWidth = true; vl.childForceExpandHeight = false;
            col.GetComponent<LayoutElement>().flexibleWidth = 1;
            MakeText(col.transform, name, 44, Ink, false, TextAlignmentOptions.MidlineLeft);
            string sub = Online.NameOf(pick) + (pick.Hat != 0 ? "  +  " + Online.HatNameOf(pick) : "");
            MakeText(col.transform, sub, 28, new Color(Ink.r, Ink.g, Ink.b, 0.75f), false, TextAlignmentOptions.MidlineLeft);

            string right = duplicate ? "SWAPPED" : tag;
            if (!string.IsNullOrEmpty(right)) MakeText(go.transform, right, 28, duplicate ? new Color(0.62f, 0.1f, 0.12f) : new Color(Ink.r, Ink.g, Ink.b, 0.7f), false, TextAlignmentOptions.MidlineRight);
        }

        // ---------------------------------------------------------------- building blocks

        private static void Title(string text)
        {
            if (text.Length > 22) text = text.Substring(0, 21) + "...";
            MakeText(_content, text, 60, Ink, true, TextAlignmentOptions.MidlineRight);
        }

        private static TextMeshProUGUI Label(string text, float size, bool dark = true, bool error = false)
        {
            var t = MakeText(_content, text, size, error ? new Color(0.62f, 0.1f, 0.12f) : (dark ? Ink : Cream), true, TextAlignmentOptions.MidlineRight);
            return t;
        }

        private static TextMeshProUGUI MakeText(Transform parent, string text, float size, Color color, bool outline, TextAlignmentOptions align)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(TextMeshProUGUI));
            go.transform.SetParent(parent, false);
            var t = go.GetComponent<TextMeshProUGUI>();
            t.font = _textTemplate.font;
            t.fontSharedMaterial = outline && _outlineMat != null ? _outlineMat : _textTemplate.fontSharedMaterial;
            t.fontSize = size; t.color = color; t.alignment = align; t.text = text;
            t.enableWordWrapping = false; t.raycastTarget = false; t.overflowMode = TextOverflowModes.Overflow;
            return t;
        }

        private static UIButton Button(string label, Action onClick, bool interactable = true, float size = 54f, UIButtonStyle.Style? style = null)
        {
            var go = Object.Instantiate(_btnTemplate, _content);
            go.name = "BTN_Online";
            var b = go.GetComponent<UIButton>();
            DisablePersistent(b.onClick);
            if (onClick != null) b.onClick.AddListener(() => onClick());
            var t = go.GetComponentInChildren<TextMeshProUGUI>(true);
            t.text = label; t.fontSize = size;
            if (style.HasValue) go.GetComponent<UIButtonStyle>().style = style.Value;
            b.interactable = interactable;
            if (!interactable) t.color = new Color(t.color.r, t.color.g, t.color.b, 0.55f);
            go.AddComponent<CancelRelay>();
            go.SetActive(true);
            Sel.Add(b);
            return b;
        }

        /// <summary>A small text-only button (the game's "Popup" style), used for links.</summary>
        private static UIButton LinkButton(string label, Action onClick)
        {
            var b = Button(label, onClick, true, 34f, UIButtonStyle.Style.Popup);
            b.GetComponent<Image>().color = new Color(0, 0, 0, 0);
            var t = b.GetComponentInChildren<TextMeshProUGUI>(true);
            t.fontStyle = FontStyles.Underline;
            return b;
        }

        /// <summary>A button you step with Left/Right (or click to advance), with an optional character portrait.</summary>
        private static UIButton Spinner(string label, Sprite icon, Action<int> onStep)
        {
            var b = Button(label, () => onStep(1));
            if (icon != null) AddPortrait(b.transform, icon);
            var s = b.gameObject.AddComponent<SpinnerHandler>();
            s.OnStep = onStep;
            return b;
        }

        private static void AddPortrait(Transform button, Sprite icon)
        {
            if (icon == null) return;
            var go = new GameObject("Portrait", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            go.transform.SetParent(button, false);
            go.transform.SetAsFirstSibling();
            var img = go.GetComponent<Image>(); img.sprite = icon; img.preserveAspect = true; img.raycastTarget = false;
            var le = go.GetComponent<LayoutElement>(); le.preferredWidth = 100; le.preferredHeight = 100; le.minWidth = 100; le.minHeight = 100;
            var hl = button.GetComponent<HorizontalLayoutGroup>();
            if (hl != null) { hl.spacing = 14; hl.childControlWidth = true; hl.childControlHeight = true; }
        }

        /// <summary>Shows your character + hat and opens the game's own character screen when pressed.</summary>
        private static void CharacterButton()
        {
            var me = Online.Me;
            string label = Online.NameOf(me) + (me.Hat != 0 ? "  +  " + Online.HatNameOf(me) : "");
            var b = Button(label, OpenCharacterSelect, size: 46f);
            AddPortrait(b.transform, Online.SpriteOf(me));
        }

        // ---------------------------------------------------------------- text input

        private static void TextField(string caption, string value, bool password, int maxLen, Action<string> onChange)
        {
            var row = new GameObject("InputRow", typeof(RectTransform), typeof(HorizontalLayoutGroup));
            row.transform.SetParent(_content, false);
            var h = row.GetComponent<HorizontalLayoutGroup>();
            h.spacing = 34; h.childAlignment = TextAnchor.MiddleRight;
            h.childControlWidth = true; h.childControlHeight = true; h.childForceExpandWidth = false; h.childForceExpandHeight = false;

            var cap = MakeText(row.transform, caption, 40, Ink, true, TextAlignmentOptions.MidlineRight);

            var go = new GameObject("INP_" + caption, typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            go.SetActive(false);
            go.transform.SetParent(row.transform, false);
            var img = go.GetComponent<Image>(); img.sprite = _panelSprite; img.type = Image.Type.Sliced; img.color = new Color(0.09f, 0.28f, 0.3f, 1f);
            var le = go.GetComponent<LayoutElement>(); le.minWidth = 560; le.preferredWidth = 560; le.minHeight = 86; le.preferredHeight = 86;

            var vp = new GameObject("Text Area", typeof(RectTransform), typeof(RectMask2D));
            vp.transform.SetParent(go.transform, false);
            var vpr = (RectTransform)vp.transform; Stretch(vpr, 26, 8, 26, 8);

            var ph = MakeText(vp.transform, caption, 46, new Color(Cream.r, Cream.g, Cream.b, 0.35f), false, TextAlignmentOptions.MidlineLeft);
            ph.fontStyle = FontStyles.Italic; Stretch((RectTransform)ph.transform, 0, 0, 0, 0);
            var txt = MakeText(vp.transform, "", 46, Cream, false, TextAlignmentOptions.MidlineLeft);
            Stretch((RectTransform)txt.transform, 0, 0, 0, 0);

            var f = go.AddComponent<TMP_InputField>();
            f.targetGraphic = img;
            f.textViewport = vpr; f.textComponent = txt; f.placeholder = ph;
            f.fontAsset = txt.font; f.pointSize = 46;
            f.contentType = password ? TMP_InputField.ContentType.Password : TMP_InputField.ContentType.Standard;
            f.lineType = TMP_InputField.LineType.SingleLine;
            f.characterLimit = maxLen;
            f.richText = false;
            f.caretColor = Cream; f.customCaretColor = true; f.caretWidth = 4;
            f.selectionColor = new Color(1f, 1f, 1f, 0.3f);
            f.transition = Selectable.Transition.None;
            f.text = value ?? "";
            f.onValueChanged.AddListener(v => onChange(v));
            go.AddComponent<InputPop>();
            go.AddComponent<CancelRelay>();
            go.SetActive(true);
            Sel.Add(f);
        }

        private static void Stretch(RectTransform rt, float l, float b, float r, float t)
        {
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(-r, -t);
        }

        internal static void TypingChanged(bool typing)
        {
            _typing = typing;
            // The Rewired UI map would otherwise treat typed letters as menu input.
            SetNav(!typing);
        }

        internal static void FieldSubmitted(Selectable field)
        {
            TypingChanged(false);
            int i = Sel.IndexOf(field);
            if (i >= 0 && i + 1 < Sel.Count) Singleton<UIManager>.Instance.SetSelectedGameObject(Sel[i + 1].gameObject);
        }

        // ---------------------------------------------------------------- actions

        private static void DoConnect()
        {
            var raw = (_server ?? "").Trim();
            if (raw.Length == 0) { SetStatus("Enter the server address", true); return; }
            string host = raw; int port = 2846;
            int colon = raw.LastIndexOf(':');
            if (colon > 0 && !raw.EndsWith("]"))
            {
                host = raw.Substring(0, colon);
                if (!int.TryParse(raw.Substring(colon + 1), out port) || port < 1 || port > 65535) { SetStatus("That port number isn't valid", true); return; }
            }
            if (string.IsNullOrWhiteSpace(_name)) _name = "Player";
            Plugin.Server.Value = raw; Plugin.PlayerName.Value = _name; Plugin.ServerPin.Value = _pin ?? "";
            SetStatus("Connecting to " + host + "...", false);
            Online.Client.Connect(host, port, _name.Trim(), _pin ?? "");
            Refresh();
        }

        private static void OpenSetupGuide()
        {
            try
            {
                var dir = System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                var local = System.IO.Path.Combine(dir ?? "", "SETUP-SERVER.html");
                if (System.IO.File.Exists(local)) { Application.OpenURL("file:///" + local.Replace('\\', '/')); SetStatus("Opened the setup guide in your browser", false); }
                else SetStatus("Setup guide not found: SETUP-SERVER.html should sit next to the mod's .dll", true);
            }
            catch (Exception e) { SetStatus("Couldn't open the guide: " + e.Message, true); }
        }

        private static void DisablePersistent(UnityEngine.Events.UnityEvent ev)
        {
            for (int i = 0; i < ev.GetPersistentEventCount(); i++)
                ev.SetPersistentListenerState(i, UnityEngine.Events.UnityEventCallState.Off);
        }
    }

    // -------------------------------------------------------------------- helper components

    /// <summary>Routes the game's Cancel (Back) event, which only reaches the selected object, to the current page.</summary>
    internal sealed class CancelRelay : MonoBehaviour, ICancelHandler
    {
        public void OnCancel(BaseEventData eventData)
        {
            var m = typeof(OnlineUi).GetMethod("BackPressed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            m.Invoke(null, null);
        }
    }

    /// <summary>Left/Right on a button steps its value (character picker, player count...).</summary>
    internal sealed class SpinnerHandler : MonoBehaviour, IMoveHandler
    {
        public Action<int> OnStep;
        public void OnMove(AxisEventData e)
        {
            if (e.moveDir == MoveDirection.Left) { OnStep?.Invoke(-1); e.Use(); }
            else if (e.moveDir == MoveDirection.Right) { OnStep?.Invoke(1); e.Use(); }
        }
    }

    /// <summary>Gives a text field the same springy pop as the game's buttons and manages typing vs. menu navigation.</summary>
    internal sealed class InputPop : MonoBehaviour, ISelectHandler, IDeselectHandler, ISubmitHandler
    {
        private TMP_InputField _f;
        private Image _img;
        private Tweener _t;

        private void Awake()
        {
            _f = GetComponent<TMP_InputField>(); _img = GetComponent<Image>();
            _f.onSubmit.AddListener(_ => OnlineUi.FieldSubmitted(_f));
            _f.onEndEdit.AddListener(_ => OnlineUi.TypingChanged(false));
        }

        public void OnSelect(BaseEventData e)
        {
            transform.DOKill(); _t = transform.DOScale(1.03f, 0.16f).SetEase(Ease.OutBack).SetUpdate(true);
            _img.color = new Color(0.13f, 0.38f, 0.4f, 1f);
            OnlineUi.TypingChanged(true);
        }

        public void OnDeselect(BaseEventData e)
        {
            transform.DOKill(); transform.DOScale(1f, 0.12f).SetUpdate(true);
            _img.color = new Color(0.09f, 0.28f, 0.3f, 1f);
            OnlineUi.TypingChanged(false);
        }

        public void OnSubmit(BaseEventData e) { }
    }
}
