using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using BFOnline.Net;
using Newtonsoft.Json.Linq;

namespace BFOnline.Quick
{
    public enum QuickState { Idle, Installing, Starting, Running, Failed }

    /// <summary>
    /// Quick Play: host a game from your own PC with no server to rent. It runs the relay (in its "quick" mode)
    /// and a free Cloudflare quick tunnel in the background, and turns the tunnel's address plus the PIN into one
    /// short code. Friends type that code and are connected straight into your game.
    /// </summary>
    public static class QuickPlay
    {
        public const string OwnRepo = "ZDStudios/boomerang-fu-online";
        public const string CloudflaredRepo = "cloudflare/cloudflared";
        public const string CloudflaredAsset = "cloudflared-windows-amd64.exe";
        public const string RelayAsset = "bfrelay.exe";

        // ---- state read by the menu every frame ----
        public static volatile QuickState State = QuickState.Idle;
        public static volatile string Status = "";
        public static volatile string Failure = "";
        public static volatile string ShareCode = "";
        public static volatile string LocalUrl = "";
        public static volatile int Percent = -1;

        private static readonly object Gate = new object();
        private static Process _relay, _tunnel;
        private static IntPtr _job = IntPtr.Zero;

        private static string PluginDir
        {
            get { return Path.GetDirectoryName(typeof(QuickPlay).Assembly.Location) ?? "."; }
        }
        public static string DataDir { get { return Path.Combine(PluginDir, "quickplay"); } }
        private static string CloudflaredPath { get { return Path.Combine(DataDir, "cloudflared.exe"); } }

        /// <summary>The relay ships next to the mod (the installer puts it there); otherwise it is downloaded.</summary>
        private static string RelayPath
        {
            get
            {
                string bundled = Path.Combine(PluginDir, RelayAsset);
                return File.Exists(bundled) ? bundled : Path.Combine(DataDir, RelayAsset);
            }
        }

        public static bool IsInstalled { get { return File.Exists(CloudflaredPath) && File.Exists(RelayPath); } }
        public static bool Busy { get { return State == QuickState.Installing || State == QuickState.Starting; } }

        // =============================================================== codes

        /// <summary>Make the single shareable code: the tunnel's name plus the PIN, e.g. "red-fox-cloud-river-4829".</summary>
        public static string MakeCode(string tunnelLabel, string pin) { return tunnelLabel + "-" + pin; }

        /// <summary>Turn a typed/pasted code back into the websocket address and PIN. Forgiving about case and spaces.</summary>
        public static bool TryParseCode(string code, out string wsUrl, out string pin, out string error)
        {
            wsUrl = null; pin = null; error = null;
            string c = (code ?? "").Trim().ToLowerInvariant();
            // pasting a full address is fine too
            c = Regex.Replace(c, @"^(https?|wss?)://", "");
            c = c.Replace(".trycloudflare.com", "").Replace("/ws", "").Replace(" ", "");
            int cut = c.LastIndexOf('-');
            if (cut <= 0 || cut >= c.Length - 1) { error = "That doesn't look like a game code."; return false; }
            string label = c.Substring(0, cut), p = c.Substring(cut + 1);
            if (!Regex.IsMatch(label, "^[a-z0-9]+(-[a-z0-9]+)*$") || label.Length < 5) { error = "That doesn't look like a game code."; return false; }
            if (!Regex.IsMatch(p, "^[a-z0-9]{4,32}$")) { error = "The end of the code (the PIN) looks wrong."; return false; }
            wsUrl = "wss://" + label + ".trycloudflare.com/ws";
            pin = p;
            return true;
        }

        /// <summary>A PIN is part of the code, so keep it to letters and digits.</summary>
        public static string CleanPin(string pin)
        {
            return Regex.Replace((pin ?? "").Trim().ToLowerInvariant(), "[^a-z0-9]", "");
        }

        public static string RandomPin()
        {
            var b = new byte[4];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
            return (BitConverter.ToUInt32(b, 0) % 90000 + 10000).ToString();
        }

        // =============================================================== install

        /// <summary>Download the helper programs (once), then prove the whole chain works. Runs in the background.</summary>
        public static void BeginInstall()
        {
            if (Busy) return;
            State = QuickState.Installing; Failure = ""; Percent = -1; Status = "Starting...";
            new Thread(() =>
            {
                try
                {
                    Directory.CreateDirectory(DataDir);
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; // TLS 1.2

                    if (!File.Exists(Path.Combine(PluginDir, RelayAsset)) && !File.Exists(Path.Combine(DataDir, RelayAsset)))
                        Download(OwnRepo, RelayAsset, Path.Combine(DataDir, RelayAsset), "the Quick Play server");
                    if (!File.Exists(CloudflaredPath))
                        Download(CloudflaredRepo, CloudflaredAsset, CloudflaredPath, "the Cloudflare tunnel helper");

                    Percent = -1;
                    SelfTest();
                    Status = "Quick Play is ready!";
                    State = QuickState.Idle;
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Quick Play install failed: " + e);
                    Fail("Couldn't set up Quick Play: " + e.Message);
                }
                finally { Stop(); }
            }) { IsBackground = true, Name = "bf-quick-install" }.Start();
        }

        private static void Download(string repo, string asset, string dest, string what)
        {
            Status = "Looking up " + what + "...";
            var rel = JObject.Parse(HttpGetString("https://api.github.com/repos/" + repo + "/releases/latest"));
            JToken a = null;
            foreach (var x in (JArray)rel["assets"]) if ((string)x["name"] == asset) { a = x; break; }
            if (a == null) throw new InvalidOperationException(asset + " isn't in the latest " + repo + " release.");
            string url = (string)a["browser_download_url"];
            long size = (long)a["size"];
            string digest = (string)a["digest"];   // "sha256:..." (GitHub computes it for every release asset)

            string part = dest + ".part";
            if (File.Exists(part)) File.Delete(part);
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "BoomerangFuOnline";
            req.AllowAutoRedirect = true;
            req.Timeout = 30000; req.ReadWriteTimeout = 30000;
            using (var resp = req.GetResponse())
            using (var src = resp.GetResponseStream())
            using (var dst = File.Create(part))
            {
                var buf = new byte[64 * 1024]; long got = 0; int n;
                while ((n = src.Read(buf, 0, buf.Length)) > 0)
                {
                    dst.Write(buf, 0, n); got += n;
                    Percent = size > 0 ? (int)(got * 100 / size) : -1;
                    Status = "Downloading " + what + " (" + (size / (1024 * 1024)) + " MB)... " + (Percent >= 0 ? Percent + "%" : "");
                }
            }

            Status = "Checking the download...";
            var info = new FileInfo(part);
            if (size > 0 && info.Length != size) throw new InvalidDataException("the download was incomplete");
            using (var fs = File.OpenRead(part)) { if (fs.ReadByte() != 'M' || fs.ReadByte() != 'Z') throw new InvalidDataException("the download isn't a program"); }
            if (!string.IsNullOrEmpty(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                string want = digest.Substring(7).ToLowerInvariant();
                string have;
                using (var fs = File.OpenRead(part)) using (var sha = SHA256.Create()) have = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
                if (have != want) { File.Delete(part); throw new InvalidDataException("the download's checksum didn't match, so it was discarded"); }
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
        }

        /// <summary>Start everything, connect to it through the public address, then shut it down again.</summary>
        private static void SelfTest()
        {
            string pin = RandomPin();
            string label = Launch(pin);
            Status = "Making sure it works...";
            var probe = new RelayClient();
            try
            {
                // If this PC's DNS can't see the tunnel name, test through the local address (still proves relay + protocol).
                probe.ConnectWebSocket(PublicReachable ? "wss://" + label + ".trycloudflare.com/ws" : LocalUrl, "selftest", pin);
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 25 && !probe.Connected && probe.LastError == null) { probe.Pump(); Thread.Sleep(50); }
                if (!probe.Connected) throw new InvalidOperationException(probe.LastError ?? "the test connection timed out");
            }
            finally { try { probe.Disconnect(); } catch { } }
        }

        // =============================================================== hosting

        /// <summary>Start the server + tunnel for a hosted game. On success State=Running and ShareCode/LocalUrl are set.</summary>
        public static void BeginHost(string pin)
        {
            if (Busy) return;
            pin = CleanPin(pin);
            State = QuickState.Starting; Failure = ""; ShareCode = ""; LocalUrl = ""; Percent = -1; Status = "Starting your game...";
            new Thread(() =>
            {
                try
                {
                    ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
                    string label = Launch(pin);
                    ShareCode = MakeCode(label, pin);
                    State = QuickState.Running;
                    Status = "Your game is ready.";
                }
                catch (Exception e)
                {
                    Plugin.Log.LogError("Quick Play host failed: " + e);
                    Stop();
                    Fail("Couldn't start your game: " + e.Message);
                }
            }) { IsBackground = true, Name = "bf-quick-host" }.Start();
        }

        /// <summary>Launch relay + tunnel and wait until the tunnel's public address answers. Returns the tunnel's name.</summary>
        private static string Launch(string pin)
        {
            KillProcesses();   // not Stop(): that would reset State while we are still mid-start
            if (!IsInstalled) throw new FileNotFoundException("the Quick Play files are missing");
            int port = FreePort();

            Status = "Starting the game server...";
            var psi = new ProcessStartInfo(RelayPath)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(RelayPath),
            };
            psi.EnvironmentVariables["QUICK"] = "1";
            psi.EnvironmentVariables["HTTP_PORT"] = port.ToString();
            psi.EnvironmentVariables["SERVER_PIN"] = pin;
            var relay = Process.Start(psi);
            relay.OutputDataReceived += (s, e) => { };
            relay.ErrorDataReceived += (s, e) => { if (e.Data != null) Plugin.Log.LogInfo("[quick relay] " + e.Data); };
            relay.BeginOutputReadLine(); relay.BeginErrorReadLine();
            lock (Gate) { _relay = relay; }
            JobAttach(relay);

            string local = "http://127.0.0.1:" + port;
            if (!WaitFor(() => TryGet(local + "/healthz", 1500) == "ok", 8000)) throw new InvalidOperationException("the game server didn't start");
            LocalUrl = "ws://127.0.0.1:" + port + "/ws";

            Status = "Opening a free Cloudflare tunnel (a few seconds)...";
            var tpsi = new ProcessStartInfo(CloudflaredPath, "tunnel --url " + local + " --no-autoupdate")
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = DataDir,
            };
            var tunnel = Process.Start(tpsi);
            string label = null;
            bool registered = false;
            DataReceivedEventHandler onLine = (s, e) =>
            {
                if (e.Data == null) return;
                var m = Regex.Match(e.Data, @"https://([a-z0-9-]+)\.trycloudflare\.com");
                if (m.Success && label == null) label = m.Groups[1].Value;
                if (e.Data.IndexOf("Registered tunnel connection", StringComparison.OrdinalIgnoreCase) >= 0) registered = true;
            };
            tunnel.OutputDataReceived += onLine; tunnel.ErrorDataReceived += onLine;
            tunnel.BeginOutputReadLine(); tunnel.BeginErrorReadLine();
            lock (Gate) { _tunnel = tunnel; }
            JobAttach(tunnel);

            if (!WaitFor(() => label != null || tunnel.HasExited, 45000) || label == null)
                throw new InvalidOperationException("Cloudflare didn't give us a tunnel address (is the internet working?)");

            Status = "Waiting for the tunnel to come online...";
            // The tunnel's public name is published a moment after Cloudflare hands it out. Looking it up too early
            // makes Windows remember "no such name" for minutes, so wait for the tunnel to register, then a few seconds more.
            if (!WaitFor(() => registered || tunnel.HasExited, 30000) || !registered)
                throw new InvalidOperationException("the tunnel didn't connect to Cloudflare (is the internet working?)");
            Thread.Sleep(3000);
            string pub = "https://" + label + ".trycloudflare.com/healthz";
            _lastGetError = null; PublicReachable = false;
            // Some home networks (a router or Pi-hole as DNS server) are slow or unable to look up fresh tunnel names.
            // That only affects this PC: the tunnel is up (it registered), so don't fail the whole thing over it.
            bool ok = WaitFor(() => TryGet(pub, 5000) == "ok", 20000);
            if (ok) PublicReachable = true;
            else if (_lastGetError == null || !_lastGetError.Contains("NameResolution"))
                throw new InvalidOperationException("the tunnel address isn't reachable yet; try again in a minute");
            else Plugin.Log.LogWarning("[quick] this PC's DNS can't resolve the tunnel name yet; other players' DNS usually can. Continuing.");
            return label;
        }

        private static void KillProcesses()
        {
            lock (Gate)
            {
                foreach (var p in new[] { _tunnel, _relay })
                {
                    try { if (p != null && !p.HasExited) p.Kill(); } catch { }
                    try { p?.Dispose(); } catch { }
                }
                _tunnel = null; _relay = null;
            }
        }

        /// <summary>Shut the hosted game and its tunnel down.</summary>
        public static void Stop()
        {
            KillProcesses();
            if (State == QuickState.Running || State == QuickState.Starting) { State = QuickState.Idle; ShareCode = ""; LocalUrl = ""; }
        }

        private static void Fail(string why) { Failure = why; Status = why; State = QuickState.Failed; }

        // =============================================================== helpers

        private static int FreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
        }

        private static bool WaitFor(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { try { if (cond()) return true; } catch { } Thread.Sleep(400); }
            return false;
        }

        private static string _lastGetError;
        /// <summary>True if the tunnel's public address answered from this PC (false when only this PC's DNS is the problem).</summary>
        public static volatile bool PublicReachable;
        private static string TryGet(string url, int timeoutMs)
        {
            try { return HttpGetString(url, timeoutMs); }
            catch (Exception e)
            {
                string msg = e.GetType().Name + ": " + e.Message + (e.InnerException != null ? " / " + e.InnerException.Message : "");
                if (msg != _lastGetError) { _lastGetError = msg; Plugin.Log.LogInfo("[quick] GET " + url + " failed: " + msg); }
                return null;
            }
        }

        private static string HttpGetString(string url, int timeoutMs = 20000)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "BoomerangFuOnline"; req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            using (var resp = req.GetResponse()) using (var rd = new StreamReader(resp.GetResponseStream())) return rd.ReadToEnd();
        }

        // ---- a Windows "job" that kills the helpers if the game closes or crashes, so no tunnel is left running ----

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS { public ulong A, B, C, D, E, F; }
        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION Basic; public IO_COUNTERS Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attrs, string name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint size);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        private static void JobAttach(Process p)
        {
            try
            {
                if (_job == IntPtr.Zero)
                {
                    _job = CreateJobObject(IntPtr.Zero, null);
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.Basic.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                    int len = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
                    IntPtr ptr = Marshal.AllocHGlobal(len);
                    try { Marshal.StructureToPtr(info, ptr, false); SetInformationJobObject(_job, 9, ptr, (uint)len); }
                    finally { Marshal.FreeHGlobal(ptr); }
                }
                AssignProcessToJobObject(_job, p.Handle);
            }
            catch (Exception e) { Plugin.Log.LogWarning("job object: " + e.Message); }
        }
    }
}
