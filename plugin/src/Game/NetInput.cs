using System.Collections.Generic;
using UnityEngine;

namespace BFOnline.Game
{
    /// <summary>
    /// Replaces RewiredController on a player that is controlled by someone else over the network.
    /// Holds the latest input + the latest authoritative state snapshot received from that player's machine.
    /// </summary>
    public sealed class NetInput : MonoBehaviour
    {
        public int Slot;

        // ---- input ----
        public Vector2 Move;
        public bool ThrowHeld, WaveHeld;
        public byte DashCnt, AttackCnt, ThrowCnt;
        private byte _appliedDash, _appliedAttack, _appliedThrow;
        private bool _haveCounters;
        public int InputSeq = -1;

        // ---- state snapshot (owner-authoritative) ----
        public bool HasState;
        public Vector2 Pos, Vel;
        public float RotZ;
        public float RecvTime;
        public int StateSeq = -1;
        public readonly List<DiscState> Discs = new List<DiscState>(4);

        public void ReceiveInput(int seq, float mx, float my, bool throwHeld, bool wave, byte dash, byte attack, byte thrw)
        {
            if (InputSeq >= 0 && !Msg.NewerSeq(seq, InputSeq)) return;
            InputSeq = seq;
            Move = new Vector2(mx, my);
            ThrowHeld = throwHeld; WaveHeld = wave;
            if (!_haveCounters)
            {
                _haveCounters = true;
                _appliedDash = dash; _appliedAttack = attack; _appliedThrow = thrw;
            }
            DashCnt = dash; AttackCnt = attack; ThrowCnt = thrw;
        }

        /// <summary>Called right before PlayerInput.Update so the game consumes network input like local input.</summary>
        public void ApplyTo(PlayerInput pi)
        {
            if (Singleton<GameManager>.Instance.gameState == GameManager.GameState.Playing ||
                Singleton<GameManager>.Instance.gameState == GameManager.GameState.TransitionIn)
            {
                pi.inputMove = Vector2.ClampMagnitude(Move, 1f);
                pi.inputThrowHeld = ThrowHeld;
                pi.inputWave = WaveHeld;
                pi.inputDash = DashCnt != _appliedDash;
                pi.inputAttack = AttackCnt != _appliedAttack;
                pi.inputThrow = ThrowCnt != _appliedThrow;
            }
            // Counters always catch up, so an edge is delivered at most once and never replayed later.
            _appliedDash = DashCnt; _appliedAttack = AttackCnt; _appliedThrow = ThrowCnt;
        }
    }
}
