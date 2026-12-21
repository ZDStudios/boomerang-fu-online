using System;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;

namespace BFOnline.Net
{
    /// <summary>
    /// A small WebSocket (RFC 6455) client: connect (optionally over TLS), then exchange binary messages.
    /// Written by hand so the mod ships no extra DLLs and behaves the same on the game's Mono runtime.
    /// </summary>
    internal sealed class WsStream
    {
        private const int MaxMessage = 1 << 20;
        private readonly TcpClient _tcp;
        private readonly Stream _s;
        private readonly object _wlock = new object();
        private readonly RandomNumberGenerator _rng = RandomNumberGenerator.Create();

        private WsStream(TcpClient tcp, Stream s) { _tcp = tcp; _s = s; }

        public static WsStream Connect(string host, int port, bool tls, string path, int timeoutMs = 10000)
        {
            var tcp = new TcpClient { NoDelay = true };
            try
            {
                var ar = tcp.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs)) throw new TimeoutException("connection timed out");
                tcp.EndConnect(ar);
                tcp.ReceiveTimeout = timeoutMs;

                Stream s = tcp.GetStream();
                if (tls)
                {
                    var ssl = new SslStream(s, false);
                    ssl.AuthenticateAsClient(host, null, SslProtocols.Tls12, false);
                    s = ssl;
                }

                var keyBytes = new byte[16];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(keyBytes);
                string key = Convert.ToBase64String(keyBytes);
                string req = "GET " + path + " HTTP/1.1\r\nHost: " + host + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                             "Sec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\nUser-Agent: BoomerangFuOnline\r\n\r\n";
                var reqBytes = Encoding.ASCII.GetBytes(req);
                s.Write(reqBytes, 0, reqBytes.Length);
                s.Flush();

                // Read the response headers one byte at a time so we never swallow the first frame.
                var sb = new StringBuilder();
                while (!(sb.Length >= 4 && sb[sb.Length - 1] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 4] == '\r'))
                {
                    int b = s.ReadByte();
                    if (b < 0) throw new EndOfStreamException("server closed during the WebSocket handshake");
                    sb.Append((char)b);
                    if (sb.Length > 8192) throw new InvalidDataException("handshake response too long");
                }
                string resp = sb.ToString();
                if (!resp.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
                    throw new InvalidDataException("the server didn't accept the connection (" + resp.Split('\r')[0] + ")");
                string accept;
                using (var sha = SHA1.Create()) accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                if (resp.IndexOf(accept, StringComparison.Ordinal) < 0) throw new InvalidDataException("bad WebSocket handshake");

                tcp.ReceiveTimeout = 0; // from now on reads block until data arrives
                return new WsStream(tcp, s);
            }
            catch
            {
                try { tcp.Close(); } catch { }
                throw;
            }
        }

        private int ReadByteOrThrow()
        {
            int b = _s.ReadByte();
            if (b < 0) throw new EndOfStreamException("server closed the connection");
            return b;
        }

        private void ReadExact(byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = _s.Read(buf, got, count - got);
                if (n <= 0) throw new EndOfStreamException("server closed the connection");
                got += n;
            }
        }

        /// <summary>Blocks for the next complete message (reassembling fragments, answering pings).</summary>
        public byte[] ReadMessage()
        {
            using (var ms = new MemoryStream())
            {
                while (true)
                {
                    int b0 = ReadByteOrThrow(), b1 = ReadByteOrThrow();
                    bool fin = (b0 & 0x80) != 0;
                    int op = b0 & 0x0F;
                    bool masked = (b1 & 0x80) != 0;
                    long len = b1 & 0x7F;
                    if (len == 126) { var e = new byte[2]; ReadExact(e, 2); len = (e[0] << 8) | e[1]; }
                    else if (len == 127)
                    {
                        var e = new byte[8]; ReadExact(e, 8);
                        len = 0; for (int i = 0; i < 8; i++) len = (len << 8) | e[i];
                    }
                    if (len > MaxMessage || ms.Length + len > MaxMessage) throw new InvalidDataException("message too large");
                    var mask = new byte[4];
                    if (masked) ReadExact(mask, 4);
                    var payload = new byte[len];
                    if (len > 0) ReadExact(payload, (int)len);
                    if (masked) for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i & 3];

                    switch (op)
                    {
                        case 0x8: throw new EndOfStreamException("server closed the connection");
                        case 0x9: WriteFrame(0xA, payload, 0, payload.Length); continue;
                        case 0xA: continue;
                        case 0x0: case 0x1: case 0x2:
                            ms.Write(payload, 0, payload.Length);
                            if (fin) return ms.ToArray();
                            continue;
                        default: throw new InvalidDataException("unsupported WebSocket opcode");
                    }
                }
            }
        }

        public void WriteBinary(byte[] data, int offset, int count) { WriteFrame(0x2, data, offset, count); }

        private void WriteFrame(int op, byte[] data, int offset, int count)
        {
            var mask = new byte[4];
            _rng.GetBytes(mask);
            int hdr = count < 126 ? 2 : 4;
            var frame = new byte[hdr + 4 + count];
            frame[0] = (byte)(0x80 | op);
            if (count < 126) frame[1] = (byte)(0x80 | count);
            else { frame[1] = 0x80 | 126; frame[2] = (byte)(count >> 8); frame[3] = (byte)count; }
            Buffer.BlockCopy(mask, 0, frame, hdr, 4);
            for (int i = 0; i < count; i++) frame[hdr + 4 + i] = (byte)(data[offset + i] ^ mask[i & 3]);
            lock (_wlock) { _s.Write(frame, 0, frame.Length); _s.Flush(); }
        }

        public void Close()
        {
            try { _s.Close(); } catch { }
            try { _tcp.Close(); } catch { }
        }
    }
}
