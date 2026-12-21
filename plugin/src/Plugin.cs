using System;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BFOnline.Game;
using HarmonyLib;
using UnityEngine;

namespace BFOnline
{
    [BepInPlugin(Guid, "Boomerang Fu Online", "0.4.0")]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "com.bfonline.relay";
        public static ManualLogSource Log;

        public static ConfigEntry<string> Server, PlayerName, ServerPin;
        public static ConfigEntry<bool> AllowPowerups;
        public static ConfigEntry<int> ScoreGoal;
        public static ConfigEntry<float> RoundEndSeconds;
        public static ConfigEntry<bool> DumpUi;
        public static ConfigEntry<int> LastCharacter, LastHat;

        private void Awake()
        {
            Log = Logger;
            Server = Config.Bind("Network", "Server", "zdstudios37.duckdns.org:2846", "Relay server as host:port");
            ServerPin = Config.Bind("Network", "ServerPin", "", "The server's PIN (set by whoever runs the server). Stored here in plain text.");
            PlayerName = Config.Bind("Network", "PlayerName", Environment.UserName, "Name shown in lobbies");
            AllowPowerups = Config.Bind("Match", "AllowPowerups", false, "Powerups are NOT synchronised yet (each machine would spawn different ones). Leave off.");
            ScoreGoal = Config.Bind("Match", "ScoreGoal", 5, "Rounds needed to win (host's value is used)");
            RoundEndSeconds = Config.Bind("Match", "RoundEndSeconds", 4f, "Host auto-continues this long after the score screen appears");

            LastCharacter = Config.Bind("Profile", "Character", -1, "Your last chosen character (set from the character screen)");
            LastHat = Config.Bind("Profile", "Hat", 0, "Your last chosen hat");
            DumpUi = Config.Bind("Debug", "DumpUi", false, "Developer: write the game's UI hierarchy to BepInEx\\ui-dump.txt once the menus exist");
            ApplyPatches();
            Online.Init();
            gameObject.AddComponent<OnlineRuntime>();
            Logger.LogInfo("Boomerang Fu Online loaded. Press Start, then Online Multiplayer.");
        }

        private static void ApplyPatches()
        {
            var harmony = new Harmony(Guid);
            int ok = 0, failed = 0;
            foreach (var t in Assembly.GetExecutingAssembly().GetTypes().Where(x => x.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0))
            {
                try { harmony.CreateClassProcessor(t).Patch(); ok++; }
                catch (Exception e) { failed++; Log.LogError("Patch " + t.Name + " failed: " + e.Message); }
            }
            Log.LogInfo("Harmony patches applied: " + ok + " ok, " + failed + " failed");
        }
    }

    /// <summary>Lives on the BepInEx plugin object: drives networking and the online screens.</summary>
    public sealed class OnlineRuntime : MonoBehaviour
    {
        private bool _dumped;

        private void Update()
        {
            // An online player must not freeze when they alt-tab: everyone else is still playing.
            Application.runInBackground = Online.InMatch || Online.Client.InRoom;
            Online.Tick();
            BFOnline.Menu.OnlineUi.Tick();
            if (Plugin.DumpUi.Value && !_dumped && Time.realtimeSinceStartup > 12f && Singleton<UIManager>.InstanceExists)
            {
                _dumped = true;
                try { BFOnline.Menu.UiDump.Run(System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "ui-dump.txt")); Plugin.Log.LogInfo("UI dump written"); }
                catch (Exception e) { Plugin.Log.LogError("UI dump failed: " + e); }
            }
        }

        private void FixedUpdate() { Online.CorrectDiscs(); }

        // A quiet latency readout while a match is running. Everything else is in the game's own menus.
        private void OnGUI()
        {
            if (Time.unscaledTime < Online.ToastUntil)
            {
                var ts = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(Screen.height / 28f), alignment = TextAnchor.MiddleCenter, fontStyle = FontStyle.Bold };
                var r = new Rect(0, Screen.height * 0.08f, Screen.width, Screen.height / 12f);
                ts.normal.textColor = new Color(0f, 0f, 0f, 0.7f); GUI.Label(new Rect(r.x + 2, r.y + 2, r.width, r.height), Online.Toast, ts);
                ts.normal.textColor = Color.white; GUI.Label(r, Online.Toast, ts);
            }
            if (!Online.InMatch || !Online.Client.InRoom) return;
            var style = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(Screen.height / 70f), alignment = TextAnchor.LowerRight };
            style.normal.textColor = new Color(1f, 1f, 1f, 0.55f);
            GUI.Label(new Rect(Screen.width - 220, Screen.height - 36, 210, 30), Online.Client.UdpReady ? Mathf.RoundToInt(Online.Client.RttMs) + " ms" : "...", style);
        }

        private void OnApplicationQuit() { Online.Client.Disconnect(); BFOnline.Quick.QuickPlay.Stop(); }
    }
}
