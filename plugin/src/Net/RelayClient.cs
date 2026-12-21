using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace BFOnline.Net
{
    public struct RosterEntry
    {
        public int Slot;
        public string Name;
    }

    public sealed class LobbyInfo
    {
        public string Code, Name;
        public int Players, Max;
        public bool InMatch;
    }

    /// <summary>
    /// Client for the bf-relay server. TCP carries reliable control + match events; UDP carries realtime
    /// input/position traffic. All callbacks are marshalled to the Unity main thread through Pump().
    /// </summary>
    public sealed class RelayClient
    {
        // ---- state (read from the main thread) ----
        public bool Connecting { get; private set; }
        public bool Connected { get; private set; }
        public bool UdpReady => _udpReady;
        public string RoomCode { get; private set; }
        public int Slot { get; private set; } = -1;
        public int HostSlot { get; private set; } = -1;
        public int MaxPlayers { get; private set; }
        public string LobbyName { get; private set; }
        public bool RoomPublic { get; private set; }
        public bool RoomInMatch { get; private set; }
        public List<LobbyInfo> Lobbies { get; private set; } = new List<LobbyInfo>();
        public List<RosterEntry> Roster { get; private set; } = new List<RosterEntry>();
        public float RttMs => _rtt;
        public bool InRoom => RoomCode != null;
        public bool IsHost => InRoom && Slot == HostSlot;

        // ---- events (raised on the main thread) ----
        public event Action Connected_;
        public event Action<string> Error;
        public event Action<string> Disconnected;
        public event Action RoomChanged;
        public event Action LobbyListChanged;
        public event Action<string> RoomLeft;
        public event Action<int, byte[]> Reliable;             // from slot, payload
        public event Action<int, byte[], int, int> Unreliable;  // from slot, buffer, offset, count

        private readonly ConcurrentQueue<Action> _mainQ = new ConcurrentQueue<Action>();
        private struct UdpIn { public int Slot; public byte[] Data; }
        private readonly ConcurrentQueue<UdpIn> _udpQ = new ConcurrentQueue<UdpIn>();

        private TcpClient _tcp;
        private NetworkStream _ns;
        private Socket _udp;
        private ulong _token;
        private BlockingCollection<byte[]> _sendQ;
        private volatile bool _stop = true;
        private volatile bool _udpReady;
        private float _rtt;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private int _gen;
        private bool _wsMode;
        private WsStream _wsConn;
        /// <summary>True when connected over a WebSocket (Quick Play) instead of raw TCP + UDP.</summary>
        public bool IsWebSocket { get { return _wsMode; } }
        private string _name = "Player", _pin = "";
        public string LastError { get; private set; }

        // ------------------------------------------------------------------ API

        public void Connect(string host, int port, string playerName, string pin = "")
        {
            if (Connecting || Connected) return;
            _wsMode = false;
            Connecting = true;
            LastError = null;
            _name = playerName ?? "Player";
            _pin = pin ?? "";
            _stop = false;
            int gen = ++_gen;
            new Thread(() => ConnectThread(gen, host, port, playerName)) { IsBackground = true, Name = "bf-tcp" }.Start();
        }

        /// <summary>Connect over a WebSocket (ws:// or wss://), e.g. through a Cloudflare quick tunnel. All traffic uses this one connection.</summary>
        public void ConnectWebSocket(string url, string playerName, string pin = "")
        {
            if (Connecting || Connected) return;
            Connecting = true;
            LastError = null;
            _name = playerName ?? "Player";
            _pin = pin ?? "";
            _stop = false;
            int gen = ++_gen;
            new Thread(() => ConnectWsThread(gen, url)) { IsBackground = true, Name = "bf-ws" }.Start();
        }

        private void ConnectWsThread(int gen, string url)
        {
            try
            {
                var uri = new Uri(url);
                bool tls = uri.Scheme == "wss" || uri.Scheme == "https";
                int port = uri.Port > 0 ? uri.Port : (tls ? 443 : 80);
                string path = string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/" ? "/ws" : uri.AbsolutePath;
                var ws = WsStream.Connect(uri.Host, port, tls, path);
                if (gen != _gen) { ws.Close(); return; }
                _wsMode = true;
                _wsConn = ws;
                _sendQ = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), 512);
                var q = _sendQ;
                new Thread(() => WriterLoop(gen, q)) { IsBackground = true, Name = "bf-ws-w" }.Start();
                ReaderLoop(gen, null);
            }
            catch (Exception e)
            {
                if (gen == _gen) Teardown(e.Message, raise: true);
            }
        }

        public void Disconnect()
        {
            Teardown("disconnected", raise: false);
        }

        public void CreateRoom(int maxPlayers, bool isPublic = false, string lobbyName = "")
        {
            SendFrame(Proto.cCreateRoom, new ByteWriter().U8(maxPlayers).U8(isPublic ? 1 : 0).Str(lobbyName ?? ""));
        }
        public void ListRooms() { SendFrame(Proto.cListRooms, new ByteWriter()); }
        /// <summary>Host only: tells the server (and so the public list) that a match is running.</summary>
        public void SetInMatch(bool inMatch) { SendFrame(Proto.cSetStatus, new ByteWriter().U8(inMatch ? 1 : 0)); }
        public void JoinRoom(string code) { SendFrame(Proto.cJoinRoom, new ByteWriter().Str(code)); }
        public void LeaveRoom() { SendFrame(Proto.cLeaveRoom, new ByteWriter()); }

        /// <summary>Reliable ordered broadcast (or to one slot) over TCP.</summary>
        public void SendReliable(ByteWriter payload, int targetSlot = Proto.TargetAll)
        {
            var w = new ByteWriter(payload.Length + 1).U8(targetSlot).Raw(payload.Buffer, 0, payload.Length);
            SendFrame(Proto.cRelay, w);
        }

        /// <summary>Unreliable broadcast over UDP. Silently dropped until the UDP path is bound.</summary>
        public void SendUnreliable(ByteWriter payload)
        {
            if (_wsMode)
            {
                // No UDP through a tunnel: realtime data rides the same WebSocket as everything else.
                var q = _sendQ;
                if (q == null || !_udpReady || payload.Length > Proto.MaxUdpPayload) return;
                try { q.TryAdd(Frame(Proto.cData, payload)); } catch (InvalidOperationException) { }
                return;
            }
            var s = _udp;
            if (s == null || !_udpReady || payload.Length > Proto.MaxUdpPayload) return;
            var pkt = new byte[9 + payload.Length];
            WriteToken(pkt);
            pkt[8] = Proto.uData;
            Buffer.BlockCopy(payload.Buffer, 0, pkt, 9, payload.Length);
            try { s.Send(pkt); } catch (Exception) { /* transient (e.g. ICMP reset); next packet will retry */ }
        }

        /// <summary>Run queued callbacks on the calling (main) thread. Call every frame.</summary>
        public void Pump()
        {
            int guard = 0;
            while (guard++ < 512 && _mainQ.TryDequeue(out var a))
            {
                try { a(); } catch (Exception e) { Plugin.Log?.LogError("relay callback: " + e); }
            }
            guard = 0;
            while (guard++ < 1024 && _udpQ.TryDequeue(out var u))
            {
                try { Unreliable?.Invoke(u.Slot, u.Data, 0, u.Data.Length); } catch (Exception e) { Plugin.Log?.LogError("udp callback: " + e); }
            }
        }

        // ------------------------------------------------------------------ TCP

        private void ConnectThread(int gen, string host, int port, string name)
        {
            try
            {
                IPAddress ip = ResolveV4(host);
                var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
                var ar = tcp.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(6000)) { tcp.Close(); throw new TimeoutException("connection timed out"); }
                tcp.EndConnect(ar);
                if (gen != _gen) { tcp.Close(); return; }
                _tcp = tcp;
                _ns = tcp.GetStream();
                _sendQ = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>(), 512);

                var q = _sendQ;
                new Thread(() => WriterLoop(gen, q)) { IsBackground = true, Name = "bf-tcp-w" }.Start();

                // The server speaks first (sChallenge); ReaderLoop answers it with the hello.
                var serverEp = new IPEndPoint(ip, port);
                ReaderLoop(gen, serverEp);
            }
            catch (Exception e)
            {
                if (gen == _gen) Teardown(e.Message, raise: true);
            }
        }

        private static IPAddress ResolveV4(string host)
        {
            if (IPAddress.TryParse(host, out var parsed)) return parsed;
            foreach (var a in Dns.GetHostAddresses(host))
                if (a.AddressFamily == AddressFamily.InterNetwork) return a;
            throw new SocketException((int)SocketError.HostNotFound);
        }

        private void WriterLoop(int gen, BlockingCollection<byte[]> q)
        {
            try
            {
                var lastBeat = _clock.ElapsedMilliseconds;
                while (gen == _gen && !_stop)
                {
                    if (q.TryTake(out var frame, _wsMode ? 1000 : 5000))
                    {
                        WriteRaw(frame);
                    }
                    int beatEvery = _wsMode ? 1000 : 9000;
                    if (_clock.ElapsedMilliseconds - lastBeat > beatEvery)
                    {
                        lastBeat = _clock.ElapsedMilliseconds;
                        // Over a WebSocket there is no UDP ping, so the heartbeat doubles as the latency probe.
                        var pw = new ByteWriter(4);
                        if (_wsMode) pw.U32((uint)_clock.ElapsedMilliseconds);
                        WriteRaw(Frame(Proto.cPing, pw));
                    }
                }
            }
            catch (Exception e) { if (gen == _gen) Teardown(e.Message, raise: true); }
        }

        /// <summary>Send one frame (in TCP form: u16 length | type | payload) on whichever transport is in use.</summary>
        private void WriteRaw(byte[] frame)
        {
            if (_wsMode) _wsConn.WriteBinary(frame, 2, frame.Length - 2);   // a WebSocket message needs no length prefix
            else _ns.Write(frame, 0, frame.Length);
        }

        /// <summary>Read one frame body (type | payload).</summary>
        private byte[] ReadBody()
        {
            if (_wsMode)
            {
                var m = _wsConn.ReadMessage();
                if (m.Length < 1) throw new System.IO.InvalidDataException("empty message");
                return m;
            }
            var hdr = new byte[2];
            ReadExact(hdr, 2);
            int len = hdr[0] | (hdr[1] << 8);
            if (len < 1 || len > 16 * 1024) throw new System.IO.InvalidDataException("bad frame");
            var body = new byte[len];
            ReadExact(body, len);
            return body;
        }

        private void ReaderLoop(int gen, IPEndPoint serverEp)
        {
            while (gen == _gen && !_stop)
            {
                var body = ReadBody();
                int len = body.Length;
                byte type = body[0];
                var r = new ByteReader(body, 1, len - 1);

                switch (type)
                {
                    case Proto.sChallenge:
                        {
                            int serverVer = r.U8(); bool needPin = r.U8() != 0;
                            var nonce = new byte[16];
                            for (int i = 0; i < 16; i++) nonce[i] = r.U8();
                            if (!r.Ok) throw new System.IO.InvalidDataException("bad challenge");
                            if (serverVer != Proto.Version)
                            {
                                string msg = "Server speaks protocol v" + serverVer + ", this mod speaks v" + Proto.Version + ". Update the " + (serverVer > Proto.Version ? "mod" : "server") + ".";
                                _mainQ.Enqueue(() => { LastError = msg; Error?.Invoke(msg); });
                                throw new System.IO.InvalidDataException(msg);
                            }
                            if (needPin && _pin.Length == 0)
                            {
                                string msg = "This server needs a PIN.";
                                _mainQ.Enqueue(() => { LastError = msg; Error?.Invoke(msg); });
                                throw new System.IO.InvalidDataException(msg);
                            }
                            var hello = new ByteWriter().U8(Proto.Version).Str(_name);
                            if (needPin)
                            {
                                // HMAC-SHA256(key = PIN, msg = nonce || name). The PIN itself never goes over the network.
                                var nameBytes = Encoding.UTF8.GetBytes(_name.Length > 255 ? _name.Substring(0, 255) : _name);
                                var msgBytes = new byte[16 + nameBytes.Length];
                                Buffer.BlockCopy(nonce, 0, msgBytes, 0, 16);
                                Buffer.BlockCopy(nameBytes, 0, msgBytes, 16, nameBytes.Length);
                                byte[] mac;
                                using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(_pin))) mac = h.ComputeHash(msgBytes);
                                hello.U8(mac.Length).Raw(mac, 0, mac.Length);
                            }
                            else hello.U8(0);
                            SendFrame(Proto.cHello, hello);
                            break;
                        }

                    case Proto.sWelcome:
                        r.U32();
                        _token = r.U64();
                        if (_wsMode) _udpReady = true; else StartUdp(gen, serverEp);
                        _mainQ.Enqueue(() => { Connecting = false; Connected = true; Connected_?.Invoke(); });
                        break;

                    case Proto.sRoomState:
                        {
                            string code = r.Str();
                            int slot = r.U8(), host = r.U8(), max = r.U8(), flags = r.U8();
                            string lobby = r.Str();
                            int n = r.U8();
                            var roster = new List<RosterEntry>(n);
                            for (int i = 0; i < n; i++) roster.Add(new RosterEntry { Slot = r.U8(), Name = r.Str() });
                            if (!r.Ok) break;
                            _mainQ.Enqueue(() =>
                            {
                                RoomCode = code; Slot = slot; HostSlot = host; MaxPlayers = max; Roster = roster;
                                RoomPublic = (flags & 1) != 0; RoomInMatch = (flags & 2) != 0; LobbyName = lobby;
                                RoomChanged?.Invoke();
                            });
                            break;
                        }

                    case Proto.sRelayFrom:
                        {
                            int from = r.U8();
                            var payload = new byte[r.Remaining];
                            Buffer.BlockCopy(body, len - payload.Length, payload, 0, payload.Length);
                            _mainQ.Enqueue(() => Reliable?.Invoke(from, payload));
                            break;
                        }

                    case Proto.sRoomList:
                        {
                            int n = r.U8();
                            var list = new List<LobbyInfo>(n);
                            for (int i = 0; i < n && r.Ok; i++)
                                list.Add(new LobbyInfo { Code = r.Str(), Name = r.Str(), Players = r.U8(), Max = r.U8(), InMatch = (r.U8() & 1) != 0 });
                            if (!r.Ok) break;
                            _mainQ.Enqueue(() => { Lobbies = list; LobbyListChanged?.Invoke(); });
                            break;
                        }

                    case Proto.sData:
                        {
                            int from = r.U8();
                            var data = new byte[r.Remaining];
                            Buffer.BlockCopy(body, len - data.Length, data, 0, data.Length);
                            _udpQ.Enqueue(new UdpIn { Slot = from, Data = data });
                            break;
                        }

                    case Proto.sPong:
                        if (_wsMode && r.Remaining >= 4)
                        {
                            uint sent = r.U32();
                            float rtt = (uint)_clock.ElapsedMilliseconds - sent;
                            _rtt = _rtt <= 0 ? rtt : _rtt * 0.8f + rtt * 0.2f;
                        }
                        break;

                    case Proto.sError:
                        { string msg = r.Str(); _mainQ.Enqueue(() => { LastError = msg; Error?.Invoke(msg); }); break; }

                    case Proto.sRoomLeft:
                        {
                            string why = r.Str();
                            _mainQ.Enqueue(() =>
                            {
                                RoomCode = null; Slot = -1; HostSlot = -1; Roster = new List<RosterEntry>();
                                RoomLeft?.Invoke(why);
                            });
                            break;
                        }
                    // sPong: nothing to do, receiving it is enough to keep the connection alive
                }
            }
        }

        private void ReadExact(byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = _ns.Read(buf, got, count - got);
                if (n <= 0) throw new System.IO.EndOfStreamException("server closed the connection");
                got += n;
            }
        }

        private static byte[] Frame(byte type, ByteWriter payload)
        {
            int n = 1 + payload.Length;
            var f = new byte[2 + n];
            f[0] = (byte)n; f[1] = (byte)(n >> 8); f[2] = type;
            Buffer.BlockCopy(payload.Buffer, 0, f, 3, payload.Length);
            return f;
        }

        private void SendFrame(byte type, ByteWriter payload)
        {
            var q = _sendQ;
            if (q == null) return;
            try { if (!q.TryAdd(Frame(type, payload))) Plugin.Log?.LogWarning("send queue full"); }
            catch (InvalidOperationException) { }
        }

        // ------------------------------------------------------------------ UDP

        private void StartUdp(int gen, IPEndPoint serverEp)
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(serverEp);
            s.ReceiveTimeout = 250;
            _udp = s;
            _udpReady = false;
            new Thread(() => UdpLoop(gen, s)) { IsBackground = true, Name = "bf-udp" }.Start();
        }

        private void WriteToken(byte[] pkt)
        {
            ulong t = _token;
            for (int i = 0; i < 8; i++) pkt[i] = (byte)(t >> (8 * i));
        }

        private void UdpLoop(int gen, Socket s)
        {
            var buf = new byte[2048];
            long lastBind = -1000, lastPing = -1000;
            while (gen == _gen && !_stop)
            {
                long now = _clock.ElapsedMilliseconds;
                try
                {
                    if (!_udpReady && now - lastBind > 250)
                    {
                        lastBind = now;
                        var pkt = new byte[9]; WriteToken(pkt); pkt[8] = Proto.uBind; s.Send(pkt);
                    }
                    if (_udpReady && now - lastPing > 1000)
                    {
                        lastPing = now;
                        var pkt = new byte[13]; WriteToken(pkt); pkt[8] = Proto.uPing;
                        uint t = (uint)now;
                        pkt[9] = (byte)t; pkt[10] = (byte)(t >> 8); pkt[11] = (byte)(t >> 16); pkt[12] = (byte)(t >> 24);
                        s.Send(pkt);
                    }
                    int n = s.Receive(buf);
                    if (n < 1) continue;
                    switch (buf[0])
                    {
                        case Proto.uBind: _udpReady = true; break;
                        case Proto.uPing:
                            if (n >= 5)
                            {
                                uint sent = (uint)(buf[1] | (buf[2] << 8) | (buf[3] << 16) | (buf[4] << 24));
                                float rtt = (uint)_clock.ElapsedMilliseconds - sent;
                                _rtt = _rtt <= 0 ? rtt : _rtt * 0.8f + rtt * 0.2f;
                            }
                            break;
                        case Proto.uData:
                            if (n >= 2)
                            {
                                var data = new byte[n - 2];
                                Buffer.BlockCopy(buf, 2, data, 0, data.Length);
                                _udpQ.Enqueue(new UdpIn { Slot = buf[1], Data = data });
                            }
                            break;
                    }
                }
                catch (SocketException) { /* receive timeout or ICMP unreachable: keep looping */ }
                catch (ObjectDisposedException) { return; }
            }
        }

        // ------------------------------------------------------------------ teardown

        private void Teardown(string reason, bool raise)
        {
            _gen++;
            _stop = true;
            _udpReady = false;
            try { _udp?.Close(); } catch { }
            try { _ns?.Close(); } catch { }
            try { _tcp?.Close(); } catch { }
            try { _wsConn?.Close(); } catch { }
            try { _sendQ?.CompleteAdding(); } catch { }
            _udp = null; _ns = null; _tcp = null; _sendQ = null; _wsConn = null;
            _mainQ.Enqueue(() =>
            {
                bool was = Connected || Connecting;
                Connected = false; Connecting = false;
                RoomCode = null; Slot = -1; HostSlot = -1; Roster = new List<RosterEntry>();
                if (raise && was) Disconnected?.Invoke(reason);
            });
        }
    }
}
