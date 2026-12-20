using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using BFOnline.Net;

// Stand-in for the BepInEx logger the plugin code references.
namespace BFOnline
{
    internal sealed class StubLog { public void LogError(string s) { Console.WriteLine("  [log error] " + s); } public void LogWarning(string s) { Console.WriteLine("  [log warn] " + s); } }
    internal static class Plugin { public static StubLog Log = new StubLog(); }
}

namespace Harness
{
    internal static class Program
    {
        static int failures;
        static string Pin = Environment.GetEnvironmentVariable("BF_PIN") ?? "";
        static void Check(bool ok, string what) { Console.WriteLine((ok ? "  PASS  " : "  FAIL  ") + what); if (!ok) failures++; }

        static bool WaitFor(Func<bool> cond, RelayClient[] pump, int ms = 4000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                foreach (var c in pump) c.Pump();
                if (cond()) return true;
                Thread.Sleep(2);
            }
            return false;
        }

        static int Main(string[] args)
        {
            // Bot mode: `ClientHarness bot host:port ROOMCODE [seconds]` joins a room as a fake player that runs in
            // circles and dashes/attacks, using the plugin's real input packet format. For testing without a 2nd PC.
            if (args[0] == "bot") return RunBot(args[1], args[2], args.Length > 3 ? int.Parse(args[3]) : 60);

            // Remote mode: `ClientHarness host:port` tests an already-running relay (e.g. on your server).
            if (args[0].Contains(":") && !args[0].Contains("\\") && !args[0].Contains("/"))
            {
                var hp = args[0].Split(':');
                Run(hp[1], hp[0] == "" ? "127.0.0.1" : hp[0]);
                Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : "\n" + failures + " CHECK(S) FAILED");
                return failures == 0 ? 0 : 1;
            }
            string serverExe = args[0];
            int port = 17777;
            var psi = new ProcessStartInfo(serverExe) { UseShellExecute = false, CreateNoWindow = true };
            psi.Environment["PORT"] = port.ToString();
            psi.Environment["HTTP_PORT"] = "0";
            psi.Environment["SERVER_PIN"] = "test-pin-123";
            Pin = "test-pin-123";
            using var server = Process.Start(psi);
            Thread.Sleep(600);

            try { Run(port.ToString(), "127.0.0.1"); }
            finally { try { server.Kill(); } catch { } }
            Console.WriteLine(failures == 0 ? "\nALL CHECKS PASSED" : "\n" + failures + " CHECK(S) FAILED");
            return failures == 0 ? 0 : 1;
        }

        static int RunBot(string hostPort, string code, int seconds)
        {
            var hp = hostPort.Split(':');
            var c = new RelayClient();
            c.Error += m => Console.WriteLine("error: " + m);
            c.Reliable += (slot, data) => Console.WriteLine("reliable from slot " + slot + ": type " + data[0] + " (" + data.Length + " bytes)");
            int unreliable = 0; c.Unreliable += (slot, b, o, n) => unreliable++;
            c.Connect(hp[0], int.Parse(hp[1]), "TestBot", Pin);
            if (!WaitFor(() => c.Connected && c.UdpReady, new[] { c }, 5000)) { Console.WriteLine("bot: connect failed"); return 1; }
            c.JoinRoom(code);
            if (!WaitFor(() => c.InRoom, new[] { c }, 5000)) { Console.WriteLine("bot: join failed"); return 1; }
            Console.WriteLine("bot: joined room " + c.RoomCode + " as slot " + c.Slot + " (host slot " + c.HostSlot + ")");
            var sw = Stopwatch.StartNew(); int seq = 0; byte dash = 0, attack = 0, thr = 0; double nextDash = 2, nextAtk = 1.5, nextThr = 3;
            while (sw.Elapsed.TotalSeconds < seconds && c.InRoom)
            {
                c.Pump();
                double t = sw.Elapsed.TotalSeconds;
                if (t > nextDash) { dash++; nextDash = t + 2.5; }
                if (t > nextAtk) { attack++; nextAtk = t + 1.7; }
                if (t > nextThr) { thr++; nextThr = t + 3.3; }
                var w = new ByteWriter(12).U8(16).U16(++seq & 0xFFFF)
                    .I8((int)(Math.Cos(t * 1.3) * 127)).I8((int)(Math.Sin(t * 1.3) * 127)).U8(0).U8(dash).U8(attack).U8(thr);
                c.SendUnreliable(w);
                Thread.Sleep(33);
            }
            Console.WriteLine("bot: done; received " + unreliable + " udp packets from the game, rtt " + c.RttMs + " ms");
            c.Disconnect();
            return 0;
        }

        static void Run(string portStr, string host)
        {
            int port = int.Parse(portStr);
            Console.WriteLine("Wire format round trip");
            var w = new ByteWriter().U8(200).I8(-5).U16(54321).U32(0xDEADBEEF).U64(0x0102030405060708UL).F32(-12.5f).Str("héllo").LongStr(new string('x', 3000));
            var r = new ByteReader(w.ToArray());
            Check(r.U8() == 200 && r.I8() == -5 && r.U16() == 54321 && r.U32() == 0xDEADBEEF && r.U64() == 0x0102030405060708UL && r.F32() == -12.5f && r.Str() == "héllo" && r.LongStr().Length == 3000 && r.Ok, "writer/reader agree");

            if (Pin != "" && host == "127.0.0.1")
            {
                Console.WriteLine("PIN authentication (C# HMAC vs Go verifier)");
                var wrong = new RelayClient(); string wrongErr = null; wrong.Error += m => wrongErr = m;
                wrong.Connect(host, port, "Mallory", "not-the-pin");
                Check(WaitFor(() => wrongErr != null, new[] { wrong }, 4000) && wrongErr == "wrong server PIN", "wrong PIN is rejected: '" + wrongErr + "'");
                Check(!wrong.Connected, "wrong PIN never reaches Connected");
                var none = new RelayClient(); string noneErr = null; none.Error += m => noneErr = m;
                none.Connect(host, port, "NoPin", "");
                Check(WaitFor(() => noneErr != null, new[] { none }, 4000) && noneErr.Contains("needs a PIN"), "missing PIN is reported by the client: '" + noneErr + "'");
                var good = new RelayClient();
                good.Connect(host, port, "Zed Ünïcode", Pin);
                Check(WaitFor(() => good.Connected, new[] { good }, 4000), "correct PIN connects (also with a non-ASCII name)");
                good.Disconnect();
            }

            Console.WriteLine("Two clients against the real Go relay");
            var a = new RelayClient(); var b = new RelayClient();
            var all = new[] { a, b };
            string aErr = null; a.Error += m => aErr = m;

            a.Connect(host, port, "Alice", Pin); b.Connect(host, port, "Bob", Pin);
            Check(WaitFor(() => a.Connected && b.Connected, all), "both connect (TCP handshake + welcome)");
            Check(WaitFor(() => a.UdpReady && b.UdpReady, all), "UDP path binds (ack received)");

            a.CreateRoom(4);
            Check(WaitFor(() => a.InRoom, all), "alice creates a room");
            Check(a.Slot == 0 && a.IsHost && a.RoomCode != null && a.RoomCode.Length == 4, "alice is slot 0 + host, code=" + a.RoomCode);

            b.JoinRoom(a.RoomCode.ToLowerInvariant());
            Check(WaitFor(() => b.InRoom && a.Roster.Count == 2, all), "bob joins with lowercase code");
            Check(b.Slot == 1 && !b.IsHost && b.HostSlot == 0, "bob is slot 1, host is slot 0");
            Check(b.Roster.Count == 2 && b.Roster[0].Name == "Alice" && b.Roster[1].Name == "Bob", "roster has both names");

            // reliable
            int gotFrom = -1; byte[] gotPayload = null;
            b.Reliable += (s, p) => { gotFrom = s; gotPayload = p; };
            a.SendReliable(new ByteWriter().U8(1).Str("match-start"));
            Check(WaitFor(() => gotPayload != null, all), "reliable broadcast arrives");
            Check(gotFrom == 0 && new ByteReader(gotPayload).U8() == 1, "reliable carries sender slot + payload");

            // unreliable
            int uFrom = -1; byte[] uBuf = null; int uCnt = 0;
            b.Unreliable += (s, buf, off, cnt) => { uFrom = s; uBuf = buf; uCnt = cnt; };
            a.SendUnreliable(new ByteWriter().U8(17).F32(3.25f));
            Check(WaitFor(() => uBuf != null, all), "UDP packet arrives");
            Check(uFrom == 0 && uCnt == 5 && new ByteReader(uBuf, 1, 4).F32() == 3.25f, "UDP carries sender slot + payload intact");

            // rate: stream 2000 state-sized packets and see how many arrive on loopback
            int received = 0; b.Unreliable += (s, buf, off, cnt) => received++;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < 400; i++) { a.SendUnreliable(new ByteWriter(64).U8(17).U32((uint)i)); if (i % 20 == 0) { b.Pump(); Thread.Sleep(5); } }
            WaitFor(() => false, all, 300);
            Console.WriteLine("  info  rtt a=" + a.RttMs + " ms b=" + b.RttMs + " ms");
            Console.WriteLine("  info  streamed 400 packets, received " + received + " (server rate-limits bursts beyond 800/400 per s)");
            Check(received > 300 || host != "127.0.0.1", "high-rate streaming mostly arrives");

            // errors
            b.LeaveRoom();
            Check(WaitFor(() => !b.InRoom && a.Roster.Count == 1, all), "bob leaves, alice's roster shrinks");
            b.JoinRoom("ZZZZ");
            string bErr = null; b.Error += m => bErr = m;
            Check(WaitFor(() => bErr != null, all), "joining unknown room reports an error: " + bErr);

            // host migration
            b.JoinRoom(a.RoomCode);
            WaitFor(() => b.InRoom, all);
            a.Disconnect();
            Check(WaitFor(() => b.IsHost && b.Roster.Count == 1, all), "when host disconnects bob becomes host");

            b.Disconnect();
        }
    }
}
