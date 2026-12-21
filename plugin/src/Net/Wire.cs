using System;
using System.Text;

namespace BFOnline.Net
{
    /// <summary>Constants shared with the Go relay (server/proto.go). Keep in sync.</summary>
    public static class Proto
    {
        public const byte Version = 3;

        // client -> server (TCP)
        public const byte cHello = 1, cCreateRoom = 2, cJoinRoom = 3, cLeaveRoom = 4, cRelay = 5, cPing = 6, cSetStatus = 7, cListRooms = 8, cData = 9;
        // server -> client (TCP)
        public const byte sWelcome = 101, sRoomState = 102, sRelayFrom = 103, sError = 104, sRoomLeft = 105, sPong = 106, sRoomList = 107, sChallenge = 108, sData = 109;
        // UDP kinds
        public const byte uBind = 1, uData = 2, uPing = 3;

        public const byte TargetAll = 0xFF;
        public const int MaxUdpPayload = 1100;
    }

    /// <summary>Little-endian binary writer with a fixed-growth buffer.</summary>
    public sealed class ByteWriter
    {
        private byte[] _b;
        private int _n;

        public ByteWriter(int capacity = 64) { _b = new byte[capacity]; }

        public int Length => _n;
        public byte[] Buffer => _b;
        public void Reset() { _n = 0; }

        private void Ensure(int extra)
        {
            if (_n + extra <= _b.Length) return;
            Array.Resize(ref _b, Math.Max(_b.Length * 2, _n + extra));
        }

        public ByteWriter U8(int v) { Ensure(1); _b[_n++] = (byte)v; return this; }
        public ByteWriter I8(int v) { return U8((byte)(sbyte)v); }
        public ByteWriter U16(int v) { Ensure(2); _b[_n++] = (byte)v; _b[_n++] = (byte)(v >> 8); return this; }
        public ByteWriter U32(uint v)
        {
            Ensure(4);
            _b[_n++] = (byte)v; _b[_n++] = (byte)(v >> 8); _b[_n++] = (byte)(v >> 16); _b[_n++] = (byte)(v >> 24);
            return this;
        }
        public ByteWriter U64(ulong v) { U32((uint)v); U32((uint)(v >> 32)); return this; }
        public ByteWriter F32(float v) { return U32(BitConverter.ToUInt32(BitConverter.GetBytes(v), 0)); }

        public ByteWriter Str(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "");
            int len = Math.Min(bytes.Length, 255);
            U8(len); Ensure(len); Array.Copy(bytes, 0, _b, _n, len); _n += len;
            return this;
        }

        /// <summary>Length-prefixed (u16) string for larger payloads such as settings JSON.</summary>
        public ByteWriter LongStr(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s ?? "");
            int len = Math.Min(bytes.Length, 12000);
            U16(len); Ensure(len); Array.Copy(bytes, 0, _b, _n, len); _n += len;
            return this;
        }

        public ByteWriter Raw(byte[] data, int offset, int count)
        {
            Ensure(count); Array.Copy(data, offset, _b, _n, count); _n += count; return this;
        }

        public byte[] ToArray() { var r = new byte[_n]; Array.Copy(_b, r, _n); return r; }
    }

    public sealed class ByteReader
    {
        private readonly byte[] _b;
        private int _p;
        private readonly int _end;
        public bool Ok = true;

        public ByteReader(byte[] data, int offset = 0, int count = -1)
        {
            _b = data; _p = offset; _end = count < 0 ? data.Length : offset + count;
        }

        public int Remaining => _end - _p;

        private bool Need(int n)
        {
            if (_end - _p >= n) return true;
            Ok = false; return false;
        }

        public byte U8() { return Need(1) ? _b[_p++] : (byte)0; }
        public int I8() { return (sbyte)U8(); }
        public int U16() { if (!Need(2)) return 0; int v = _b[_p] | (_b[_p + 1] << 8); _p += 2; return v; }
        public uint U32()
        {
            if (!Need(4)) return 0;
            uint v = (uint)(_b[_p] | (_b[_p + 1] << 8) | (_b[_p + 2] << 16) | (_b[_p + 3] << 24));
            _p += 4; return v;
        }
        public ulong U64() { ulong lo = U32(); ulong hi = U32(); return lo | (hi << 32); }
        public float F32() { return BitConverter.ToSingle(BitConverter.GetBytes(U32()), 0); }

        public string Str()
        {
            int n = U8();
            if (!Need(n)) return "";
            var s = Encoding.UTF8.GetString(_b, _p, n); _p += n; return s;
        }

        public string LongStr()
        {
            int n = U16();
            if (!Need(n)) return "";
            var s = Encoding.UTF8.GetString(_b, _p, n); _p += n; return s;
        }
    }
}
