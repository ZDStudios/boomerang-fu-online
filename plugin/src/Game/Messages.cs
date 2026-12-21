using System.Collections.Generic;
using BFOnline.Net;
using UnityEngine;

namespace BFOnline.Game
{
    /// <summary>Game-level message ids carried inside relay payloads.</summary>
    public static class Msg
    {
        // reliable (TCP)
        public const byte MatchStart = 1;   // host -> all
        public const byte Die = 2;          // victim's owner -> all
        public const byte NextRound = 3;    // host -> all
        public const byte MatchAbort = 4;   // host -> all
        public const byte Pick = 5;         // anyone -> all (character choice in the room)
        public const byte Bots = 6;         // host -> all (the bots in the lobby: character + hat each)
        public const byte Map = 7;          // host -> all (chosen map, or random)
        // unreliable (UDP)
        public const byte Input = 16;       // every machine -> all, ~30 Hz
        public const byte State = 17;       // every machine -> all, ~20 Hz, about the sender's own entities

        public static bool NewerSeq(int a, int b) { return (ushort)(a - b) < 32768 && a != b; }
    }

    /// <summary>A player's look: a CharacterType and a HatType (both stored as their enum ints).</summary>
    public struct CharPick
    {
        public int Type, Hat;
        public CharPick(int type, int hat) { Type = type; Hat = hat; }
    }

    public sealed class RosterSpec
    {
        public int Slot;
        public int Type;     // CharacterType
        public int Hat;      // HatType
        public int Team;
        public bool IsBot;
        public string Name;
    }

    public sealed class MatchStartMsg
    {
        public uint Seed;
        public int MatchType;
        public bool TeamMatch;
        public int ScoreGoal;
        public string SettingsJson;
        public int MapIndex = -1;                                  // index into LevelManager.levelAssets, or -1 = random each round
        public List<int> HostDlc = new List<int>();                // DLC the host owns: everyone filters the map playlist by THIS
        public List<RosterSpec> Players = new List<RosterSpec>();

        public ByteWriter Write()
        {
            var w = new ByteWriter(256).U8(Msg.MatchStart).U32(Seed).U8(MatchType).U8(TeamMatch ? 1 : 0).U16(ScoreGoal).LongStr(SettingsJson).U16(MapIndex < 0 ? 0xFFFF : MapIndex).U8(HostDlc.Count);
            foreach (var d in HostDlc) w.U8(d);
            w.U8(Players.Count);
            foreach (var p in Players) w.U8(p.Slot).U16(p.Type).U16(p.Hat).U8(p.Team).U8(p.IsBot ? 1 : 0).Str(p.Name);
            return w;
        }

        public static MatchStartMsg Read(ByteReader r)
        {
            var m = new MatchStartMsg { Seed = r.U32(), MatchType = r.U8(), TeamMatch = r.U8() != 0, ScoreGoal = r.U16(), SettingsJson = r.LongStr() };
            int map = r.U16(); m.MapIndex = map == 0xFFFF ? -1 : map;
            int nd = r.U8();
            for (int i = 0; i < nd; i++) m.HostDlc.Add(r.U8());
            int n = r.U8();
            for (int i = 0; i < n; i++) m.Players.Add(new RosterSpec { Slot = r.U8(), Type = r.U16(), Hat = r.U16(), Team = r.U8(), IsBot = r.U8() != 0, Name = r.Str() });
            return r.Ok ? m : null;
        }
    }

    public struct DieMsg
    {
        public int Victim, DeathType, Killer, KillerType, Round;

        public ByteWriter Write()
        {
            return new ByteWriter(8).U8(Msg.Die).U8(Victim).U8(DeathType).U8(Killer).U8(KillerType).U8(Round);
        }

        public static DieMsg Read(ByteReader r)
        {
            return new DieMsg { Victim = r.U8(), DeathType = r.U8(), Killer = r.U8(), KillerType = r.U8(), Round = r.U8() };
        }
    }

    public struct DiscState
    {
        public int Index;
        public Vector2 Pos, Vel;
    }
}
