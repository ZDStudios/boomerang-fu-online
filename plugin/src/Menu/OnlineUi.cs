using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BFOnline.Game;
using BFOnline.Net;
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

            if (Input.GetKeyDown(KeyCode.Escape) && !_typing) BackPressed();

            if (_page == "browse" && Time.unscaledTime >= _nextListPoll && Online.Client.Connected)
            {
                _nextListPoll = Time.unscaledTime + 2f;
                Online.Client.ListRooms();
            }
        }

        private static void HardReset()
        {
            if (!IsOpen) return;
            IsOpen = false; _page = ""; _typing = false;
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
            c.Disconnected += why => { if (IsOpen) { SetStatus("Disconnected: " + why, true); if (_page != "server" && _page != "mode") Go("server", true, keepStatus: true); } };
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
                case "server": Go("mode", true); break;
                case "lobbies": Go("mode", true); break;
                case "browse":
                case "create":
                case "joincode": Go("lobbies", true); break;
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
                else if (Online.Client.Connected) Go("lobbies", true);
                else Go("server", true);
            });
            Button("Back", Close);
        }

        private static void PageServer()
        {
            Title("Online");
            _status = Label(_statusText, 40, error: _statusError);
            TextField("Server", _server, false, 80, v => _server = v);
            TextField("PIN", _pin, true, 64, v => _pin = v);
            TextField("Name", _name, false, 20, v => _name = v);
            Button(Online.Client.Connecting ? "Connecting..." : "Connect", DoConnect, interactable: !Online.Client.Connecting);
            LinkButton("No server address? Click here to set one up", OpenSetupGuide);
            Button("Back", () => Go("mode", true));
        }

        private static void PageLobbies()
        {
            var c = Online.Client;
            Title("Lobbies");
            _status = Label(_statusText.Length > 0 ? _statusText : "Connected" + (c.UdpReady ? "  -  " + Mathf.RoundToInt(c.RttMs) + " ms" : ""), 38, error: _statusError);
            CharacterSpinner();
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
            Title((string.IsNullOrEmpty(c.LobbyName) ? "Lobby" : c.LobbyName));
            _status = Label(_statusText.Length > 0 ? _statusText : "Code " + c.RoomCode + (c.RoomPublic ? "  -  public" : "  -  private"), 38, error: _statusError);
            BuildRoster();
            if (!Online.InMatch)
            {
                CharacterSpinner();
                if (c.IsHost)
                {
                    int total = c.Roster.Count + Online.Bots.Count;
                    int cap = Mathf.Min(c.MaxPlayers, 8);
                    Button("Add bot", () => Online.HostAddBot(), interactable: total < cap);
                    Button("Remove bot", () => Online.HostRemoveBot(), interactable: Online.Bots.Count > 0);
                    string why;
                    bool can = total >= 2 && Online.CanStartHere(out why);
                    Button(total >= 2 ? "Start match" : "Start match (need 2+)", () => Online.HostStartMatch(), interactable: can);
                }
                else Label("Waiting for the host to start...", 40);
            }
            Button("Leave lobby", () => { if (Online.InMatch) Online.LocalQuitToMenu(); c.LeaveRoom(); Go("lobbies", true); });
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

            foreach (var e in c.Roster.OrderBy(x => x.Slot))
            {
                int pick = Online.Picks.ContainsKey(e.Slot) ? Online.Picks[e.Slot] : e.Slot;
                Chip(_roster, e.Name, e.Slot == c.HostSlot ? "HOST" : (e.Slot == c.Slot ? "YOU" : ""), pick);
            }
            for (int i = 0; i < Online.Bots.Count; i++) Chip(_roster, "Bot " + (i + 1), "BOT", Online.Bots[i]);
            _roster.gameObject.SetActive(true);
        }

        private static void Chip(RectTransform parent, string name, string tag, int pick)
        {
            var go = new GameObject("Chip", typeof(RectTransform), typeof(Image), typeof(HorizontalLayoutGroup));
            go.transform.SetParent(parent, false);
            var cell = Online.CellFor(pick);
            var img = go.GetComponent<Image>(); img.sprite = _panelSprite; img.type = Image.Type.Sliced; img.raycastTarget = false;
            img.color = cell != null ? cell.backgroundColorCharacter : Teal;
            var h = go.GetComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(14, 22, 6, 6); h.spacing = 16; h.childAlignment = TextAnchor.MiddleLeft;
            h.childControlWidth = true; h.childControlHeight = true; h.childForceExpandWidth = false; h.childForceExpandHeight = false;

            var portrait = new GameObject("Portrait", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            portrait.transform.SetParent(go.transform, false);
            var pi = portrait.GetComponent<Image>(); pi.sprite = cell != null && cell.currentCharacter != null ? cell.currentCharacter.lobbySpriteIdle : null; pi.preserveAspect = true; pi.raycastTarget = false;
            pi.enabled = pi.sprite != null;
            var le = portrait.GetComponent<LayoutElement>(); le.preferredWidth = 92; le.preferredHeight = 92; le.minWidth = 92; le.minHeight = 92;

            var t = MakeText(go.transform, name, 46, Ink, false, TextAlignmentOptions.MidlineLeft);
            t.GetComponent<RectTransform>().sizeDelta = new Vector2(0, 0);
            var tle = t.gameObject.AddComponent<LayoutElement>(); tle.flexibleWidth = 1;
            if (!string.IsNullOrEmpty(tag)) MakeText(go.transform, tag, 30, new Color(Ink.r, Ink.g, Ink.b, 0.7f), false, TextAlignmentOptions.MidlineRight);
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
            var go = new GameObject("Portrait", typeof(RectTransform), typeof(Image), typeof(LayoutElement));
            go.transform.SetParent(button, false);
            go.transform.SetAsFirstSibling();
            var img = go.GetComponent<Image>(); img.sprite = icon; img.preserveAspect = true; img.raycastTarget = false;
            var le = go.GetComponent<LayoutElement>(); le.preferredWidth = 100; le.preferredHeight = 100; le.minWidth = 100; le.minHeight = 100;
            var hl = button.GetComponent<HorizontalLayoutGroup>();
            if (hl != null) { hl.spacing = 14; hl.childControlWidth = true; hl.childControlHeight = true; }
        }

        private static void CharacterSpinner()
        {
            int count = Math.Max(1, Online.UnlockedCount());
            UIButton btn = null;
            Action refresh = null;
            btn = Spinner(Pretty(Online.CharacterName(Online.MyPick)), Online.CharacterSprite(Online.MyPick), step =>
            {
                Online.SetMyPick(((Online.MyPick + step) % count + count) % count);
                refresh();
                if (_page == "room") BuildRosterOnly();
            });
            refresh = () =>
            {
                var t = btn.GetComponentInChildren<TextMeshProUGUI>(true);
                t.text = "<  " + Pretty(Online.CharacterName(Online.MyPick)) + "  >";
                var p = btn.transform.Find("Portrait");
                if (p != null) p.GetComponent<Image>().sprite = Online.CharacterSprite(Online.MyPick);
            };
            refresh();
        }

        private static void BuildRosterOnly()
        {
            if (_roster == null) return;
            // update chips in place (keeps selection/animation state)
            Object.DestroyImmediate(_roster.gameObject); _roster = null;
            BuildRoster();
        }

        private static string Pretty(string s)
        {
            return Regex.Replace(s ?? "", "(?<=[a-z])(?=[A-Z])", " ");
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
