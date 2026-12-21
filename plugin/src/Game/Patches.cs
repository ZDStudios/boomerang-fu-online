using BFOnline.Game;
using HarmonyLib;
using UnityEngine;

namespace BFOnline
{
    // Each patch is its own class so one failing to resolve (e.g. after a game update) is logged
    // and skipped instead of taking the whole mod down. See Plugin.ApplyPatches.

    /// <summary>After the game builds a player from a lobby slot, wire it to local or network control.</summary>
    [HarmonyPatch(typeof(GameManager), "CreatePlayer")]
    internal static class Patch_CreatePlayer
    {
        private static void Postfix(GameManager __instance)
        {
            if (!Online.InMatch) return;
            var list = __instance.players;
            if (list.Count > 0) Online.SetupPlayerControl(list[list.Count - 1]);
        }
    }

    /// <summary>A player's death is only simulated by the machine that owns that player; everyone else waits for its event.</summary>
    [HarmonyPatch(typeof(Player), "Die", new[] { typeof(Actor.DeathType) })]
    internal static class Patch_PlayerDie
    {
        private static bool Prefix(Player __instance, Actor.DeathType deathType) { return Online.GateDie(__instance, deathType); }
    }

    /// <summary>Feed network input to replicas right before the game reads its input fields.</summary>
    [HarmonyPatch(typeof(PlayerInput), "Update")]
    internal static class Patch_PlayerInputUpdate
    {
        private static void Prefix(PlayerInput __instance)
        {
            if (!Online.InMatch) return;
            var ni = __instance.GetComponent<NetInput>();
            if (ni != null) ni.ApplyTo(__instance);
        }
    }

    /// <summary>Sample what the local player did this frame so it can be sent to everyone else.</summary>
    [HarmonyPatch(typeof(RewiredController), "Update")]
    internal static class Patch_RewiredControllerUpdate
    {
        private static void Postfix(RewiredController __instance)
        {
            if (!Online.InMatch) return;
            var gs = Singleton<GameManager>.Instance.gameState;
            var pi = __instance.GetComponent<PlayerInput>();
            if (pi == null) return;
            if (gs == GameManager.GameState.Playing || gs == GameManager.GameState.TransitionIn) Online.SampleLocalInput(pi);
        }
    }

    /// <summary>Nudge replicas onto the owner's snapshot just before their own physics step.</summary>
    [HarmonyPatch(typeof(Player), "FixedUpdate")]
    internal static class Patch_PlayerFixedUpdate
    {
        private static void Prefix(Player __instance) { Online.CorrectReplica(__instance); }
    }

    /// <summary>Only the host advances rounds; clients follow the host's NextRound message.</summary>
    [HarmonyPatch(typeof(UIMenuRoundEnd), nameof(UIMenuRoundEnd.UIResponse_Continue))]
    internal static class Patch_RoundEndContinue
    {
        private static bool Prefix() { return Online.GateContinue(); }
    }

    /// <summary>Same RNG seed on every machine => same map playlist.</summary>
    [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.BuildMatchPlaylist))]
    internal static class Patch_BuildPlaylist
    {
        private static void Prefix() { if (Online.InMatch) { Online.SeedAllRandoms(Online.MatchSeed); Online.PlaylistBuilding = true; } }
        private static void Postfix() { Online.PlaylistBuilding = false; }
        private static System.Exception Finalizer(System.Exception __exception) { Online.PlaylistBuilding = false; return __exception; }
    }

    /// <summary>While the playlist is built, a machine behaves as if it owned the host's DLC, so everyone gets the same maps.</summary>
    [HarmonyPatch(typeof(GameManager), nameof(GameManager.IsDLCUnlocked))]
    internal static class Patch_DlcForPlaylist
    {
        private static void Postfix(DownloadableContentID dlcID, ref bool __result)
        {
            if (Online.PlaylistBuilding) __result = dlcID == DownloadableContentID.None || Online.HostDlc.Contains((int)dlcID);
        }
    }

    /// <summary>The real character screen is reused for online character selection; bots are managed in our lobby instead.</summary>
    [HarmonyPatch(typeof(UIMenuLobby), nameof(UIMenuLobby.AddBot))]
    internal static class Patch_LobbyAddBot
    {
        private static bool Prefix(ref bool __result)
        {
            if (!BFOnline.Menu.OnlineUi.Selecting) return true;
            __result = false; return false;
        }
    }

    /// <summary>Same seed per round => same level setup / spawn assignment.</summary>
    [HarmonyPatch(typeof(LevelManager), nameof(LevelManager.LoadNewLevel))]
    internal static class Patch_LoadLevel
    {
        private static void Prefix() { if (Online.InMatch) Online.SeedAllRandoms(Online.RoundSeed); }
    }

    /// <summary>Pausing would freeze only this machine's simulation. Use the F9 overlay to leave instead.</summary>
    [HarmonyPatch(typeof(UIManager), nameof(UIManager.Pause))]
    internal static class Patch_Pause
    {
        private static bool Prefix() { return Online.OnPausePressed(); }
    }

    /// <summary>The first-match "Controls" popup pauses the game and waits for a click on each machine. Skip it online.</summary>
    [HarmonyPatch(typeof(UIMenuInstructions), nameof(UIMenuInstructions.ShowInstructionPanels))]
    internal static class Patch_Instructions
    {
        private static bool Prefix(UIMenuInstructions __instance)
        {
            if (!Online.InMatch) return true;
            __instance.UIResponse_Continue();   // closes the menu without ever pausing the simulation
            return false;
        }
    }

    /// <summary>Start now asks "Local or Online?" first. Local runs the game's normal lobby untouched.</summary>
    [HarmonyPatch(typeof(UIMenuMain), nameof(UIMenuMain.UIResponse_Start))]
    internal static class Patch_MenuStart
    {
        private static bool Prefix()
        {
            if (BFOnline.Menu.OnlineUi.BypassStart) return true;
            return !BFOnline.Menu.OnlineUi.TryOpen();   // if the screens can't be built, fall back to the normal Start
        }
    }

    // Host-run bots call these directly; each successful call is counted and replayed on everyone else's copy of the bot.
    [HarmonyPatch(typeof(Player), "Dash")]
    internal static class Patch_BotDash { private static void Postfix(Player __instance, bool __result) { if (__result) Online.OnBotAction(__instance, 0); } }

    [HarmonyPatch(typeof(Player), "Attack")]
    internal static class Patch_BotAttack { private static void Postfix(Player __instance, bool __result) { if (__result) Online.OnBotAction(__instance, 1); } }

    [HarmonyPatch(typeof(Player), "ThrowDisc")]
    internal static class Patch_BotThrow { private static void Postfix(Player __instance, bool __result) { if (__result) Online.OnBotAction(__instance, 2); } }

    /// <summary>"Rematch" online means: the host restarts the match for everybody.</summary>
    [HarmonyPatch(typeof(UIMenuMatchEnd), nameof(UIMenuMatchEnd.UIResponse_Rematch))]
    internal static class Patch_Rematch
    {
        private static bool Prefix() { return Online.OnRematchPressed(); }
    }

    [HarmonyPatch(typeof(UIManager), nameof(UIManager.QuitMatch))]
    internal static class Patch_QuitMatch
    {
        private static void Postfix() { Online.OnMatchEnded(); }
    }
}
