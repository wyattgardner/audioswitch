using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Timer = System.Windows.Forms.Timer;

namespace AudioSwitch
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool quit = Environment.GetCommandLineArgs().Skip(1).Contains("--quit");
            bool created;
            using (var m = new Mutex(true, "AudioSwitchTray-" + DirId, out created))
            {
                // --quit asks the running instance to exit cleanly (restoring any mutes); used by the installer.
                // A second launch (Start menu, double-clicking the exe) brings up the running copy's status window.
                if (!created)
                {
                    if (quit) AskRunning("QUIT");
                    else
                    {
                        try { EventWaitHandle.OpenExisting(ShowEventName).Set(); } catch { }
                    }
                    return;
                }
                if (quit) return;
                Application.EnableVisualStyles();
                Application.Run(new TrayContext());
            }
        }

        // One instance per install folder.
        public static readonly string DirId = MakeDirId();
        public static string ShowEventName { get { return "AudioSwitchShow-" + DirId; } }

        static string MakeDirId()
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(AppDomain.CurrentDomain.BaseDirectory.ToLowerInvariant())), 0, 6).Replace("-", "");
        }

        static void AskRunning(string cmd)
        {
            int port = 8091;
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "local", "network.json");
                var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path));
                if (root.ContainsKey("controlPort")) port = Convert.ToInt32(root["controlPort"]);
            }
            catch { }
            PeerLink.Ask(SwitchCrypto.Load(AppDomain.CurrentDomain.BaseDirectory), "127.0.0.1", port, cmd);
        }
    }

    class HotKeyWindow : NativeWindow, IDisposable
    {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mod, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
        public const int Push = 1, Pull = 2;
        public event Action<int> Pressed;
        public bool Registered;

        public HotKeyWindow(uint mod, uint vk)
        {
            CreateHandle(new CreateParams());
            Rebind(mod, vk);
        }

        public static uint PullMod(uint mod) { return mod ^ 0x0004; }

        public void Unregister()
        {
            UnregisterHotKey(Handle, Push);
            UnregisterHotKey(Handle, Pull);
            Registered = false;
        }

        public bool Rebind(uint mod, uint vk)
        {
            UnregisterHotKey(Handle, Push);
            UnregisterHotKey(Handle, Pull);
            Registered = RegisterHotKey(Handle, Push, mod | 0x4000, vk);
            if (Registered) RegisterHotKey(Handle, Pull, PullMod(mod) | 0x4000, vk);
            return Registered;
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 && Pressed != null) Pressed((int)m.WParam);
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            UnregisterHotKey(Handle, Push);
            UnregisterHotKey(Handle, Pull);
            DestroyHandle();
        }
    }

    // Client for the Audio Over IP sender (github.com/ElTheLedge/Audio-Over-IP):
    // GET /getAudioConfig for the format, then interleaved float32 PCM frames over the /audio websocket.
    class Receiver
    {
        public volatile bool Feed;
        public volatile string Status = "starting";
        public long Bytes;

        readonly Func<string> host;
        readonly Func<int> port;
        readonly Func<SwitchCrypto> crypto;
        readonly Func<bool> requireEncryption;
        readonly Health health;
        volatile bool stop;
        ClientWebSocket ws;
        readonly AutoResetEvent wake = new AutoResetEvent(false);

        // host and port are read on every connection attempt, so a peer that moves is followed.
        public Receiver(Func<string> host, Func<int> port, Func<SwitchCrypto> crypto, Func<bool> requireEncryption, Health health)
        {
            this.health = health;
            this.host = host;
            this.port = port;
            this.crypto = crypto;
            this.requireEncryption = requireEncryption;
        }

        // Drop the current connection and reconnect now (the peer's address changed).
        public void Kick()
        {
            wake.Set();
            var w = ws;
            if (w != null) { try { w.Abort(); } catch { } }
        }

        public bool Connected { get { return Status.StartsWith("connected"); } }

        public void Start()
        {
            var t = new Thread(Loop);
            t.IsBackground = true;
            t.Start();
        }

        public void Stop()
        {
            stop = true;
            wake.Set();
            var w = ws;
            if (w != null) { try { w.Abort(); } catch { } }
        }

        void Loop()
        {
            // After a working stream ends (device change, sender restart), reconnect quickly: 300 ms, then
            // every second for a few tries while the other side settles, then back to every 3 s.
            int quickRetries = 0;
            while (!stop)
            {
                WasapiOut output = null;
                bool wasConnected = false;
                try
                {
                    string h = host();
                    if (string.IsNullOrEmpty(h)) throw new StatusException("looking for the other machine on the LAN");
                    Status = "connecting";
                    string baseHost = h + ":" + port();

                    // An AudioSwitch sender says whether it encrypts. A plain Audio Over IP sender has no
                    // such endpoint (404) and always sends unencrypted audio.
                    bool encrypted = false;
                    try
                    {
                        using (var wc = new WebClient())
                        {
                            var info = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(
                                wc.DownloadString("http://" + baseHost + "/audioswitch/info"));
                            encrypted = Convert.ToBoolean(info["encrypted"]);
                        }
                    }
                    catch (WebException we)
                    {
                        var r404 = we.Response as HttpWebResponse;
                        if (r404 == null || (int)r404.StatusCode != 404) throw;
                    }
                    SwitchCrypto keys = crypto();
                    if (encrypted && keys == null)
                        throw new StatusException("peer encrypts its audio, but this machine has no pairing code");
                    if (!encrypted && requireEncryption())
                        throw new StatusException("peer sends unencrypted audio: turn on Encrypt audio there, or off here");

                    string json;
                    using (var wc = new WebClient())
                        json = wc.DownloadString("http://" + baseHost + "/getAudioConfig?deviceID=default");
                    var cfg = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(json);
                    int rate = Convert.ToInt32(cfg["SamplesPerSec"]);
                    int channels = Convert.ToInt32(cfg["Channels"]);
                    var fmt = WaveFormat.CreateIeeeFloatWaveFormat(rate, channels);

                    var buf = new BufferedWaveProvider(fmt);
                    buf.BufferDuration = TimeSpan.FromMilliseconds(500);
                    buf.DiscardOnBufferOverflow = true;
                    output = new WasapiOut(AudioClientShareMode.Shared, true, 50);
                    output.Init(buf);
                    // The output device failing (unplugged, invalidated) stops playback with an error: reconnect,
                    // which opens the current default output. Our own Stop() reports no error and is ignored.
                    output.PlaybackStopped += (sender, e) => { if (e.Exception != null && !stop) Kick(); };
                    output.Play();

                    ws = new ClientWebSocket();
                    ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
                    using (var cts = new CancellationTokenSource(5000))
                        ws.ConnectAsync(new Uri("ws://" + baseHost + "/audio?deviceID=default"), cts.Token).Wait();

                    Status = "connected " + rate + " Hz " + channels + " ch, " + (encrypted ? "encrypted" : "unencrypted");
                    wasConnected = true;
                    quickRetries = 6;
                    var recentTrims = new Queue<double>();
                    int maxLag = fmt.AverageBytesPerSecond * 150 / 1000;
                    double bytesPerMs = fmt.AverageBytesPerSecond / 1000.0;
                    var rx = new byte[1 << 16];
                    var msg = new MemoryStream();
                    int badFrames = 0;

                    // Stall detection (see Health). A gap over StallMs opens a check: if, within the next
                    // BurstWindowMs, clearly more audio arrives than real time would deliver, the frames were
                    // held up in transit. Otherwise the source just went quiet and resumed.
                    const double StallMs = 120, BurstWindowMs = 60;
                    var clock = Stopwatch.StartNew();
                    double lastArrival = -1, gapStart = -1, gapMs = 0, burstAudioMs = 0, depthAtGap = 0;
                    bool gapFeeding = false;
                    double depthAfterAdd = 0;

                    while (!stop && ws.State == WebSocketState.Open)
                    {
                        WebSocketReceiveResult r;
                        using (var cts = new CancellationTokenSource(60000))
                            r = ws.ReceiveAsync(new ArraySegment<byte>(rx), cts.Token).Result;
                        if (r.MessageType == WebSocketMessageType.Close) break;
                        msg.Write(rx, 0, r.Count);
                        if (!r.EndOfMessage) continue;

                        byte[] data = msg.ToArray();
                        msg.SetLength(0);
                        Interlocked.Add(ref Bytes, data.Length);
                        if (data.Length == 0) continue;
                        if (encrypted)
                        {
                            data = keys.Decrypt(data);
                            if (data == null)
                            {
                                health.DecryptFail();
                                if (++badFrames >= 25) throw new StatusException("can't decrypt the peer's audio: the pairing codes don't match");
                                continue;
                            }
                            badFrames = 0;
                        }

                        bool feeding = Feed;
                        double now = clock.Elapsed.TotalMilliseconds;
                        double frameMs = data.Length / bytesPerMs;
                        if (gapStart >= 0)
                        {
                            burstAudioMs += frameMs;
                            double elapsed = now - gapStart;
                            if (burstAudioMs >= elapsed + 0.4 * gapMs)
                            {
                                // Held-up audio arrived in a burst: a network stall. While playing, the buffer
                                // covered depthAtGap of it; the rest was silence.
                                health.Stall(gapMs, gapFeeding ? Math.Max(0, gapMs - depthAtGap) : 0, gapFeeding);
                                gapStart = -1;
                            }
                            else if (elapsed > BurstWindowMs) gapStart = -1;   // normal rate: the source was quiet
                        }
                        if (lastArrival >= 0 && now - lastArrival > StallMs && gapStart < 0)
                        {
                            gapStart = now;
                            gapMs = now - lastArrival;
                            burstAudioMs = frameMs;
                            depthAtGap = depthAfterAdd;
                            gapFeeding = feeding;
                            // A single frame that already carries the whole gap's worth of audio settles it at once.
                            if (burstAudioMs >= 0.4 * gapMs + 20)
                            {
                                health.Stall(gapMs, feeding ? Math.Max(0, gapMs - depthAtGap) : 0, feeding);
                                gapStart = -1;
                            }
                        }
                        lastArrival = now;

                        if (!feeding)
                        {
                            if (buf.BufferedBytes > 0) buf.ClearBuffer();
                            depthAfterAdd = 0;
                            health.Frame(0, false);
                            continue;
                        }
                        // Drop the backlog instead of letting latency creep up.
                        if (buf.BufferedBytes > maxLag)
                        {
                            health.Trim(buf.BufferedBytes / bytesPerMs, true);
                            buf.ClearBuffer();
                            // Trims spread over time (3 within 2 s, at least 250 ms apart end to end) mean the output
                            // isn't playing what we give it: its device went away or stalled. Reconnect, which reopens
                            // the current default output. A backlog landing all at once after a stall trims several
                            // times within milliseconds and doesn't count.
                            recentTrims.Enqueue(now);
                            while (recentTrims.Count > 0 && now - recentTrims.Peek() > 2000) recentTrims.Dequeue();
                            if (recentTrims.Count >= 3 && now - recentTrims.Peek() >= 250) throw new Exception("the output device isn't playing (3 trims in 2 s), reopening it");
                        }
                        buf.AddSamples(data, 0, data.Length);
                        depthAfterAdd = buf.BufferedBytes / bytesPerMs;
                        health.Frame(depthAfterAdd, true);
                    }
                    Status = "disconnected";
                    if (wasConnected && !stop) health.Disconnected("peer closed the stream");
                    wasConnected = false;
                }
                catch (Exception e)
                {
                    Exception inner = e;
                    while (inner.InnerException != null) inner = inner.InnerException;
                    if (wasConnected && !stop) health.Disconnected(inner.Message);
                    if (inner is StatusException) { Status = inner.Message; goto retry; }
                    var http = inner as WebException;
                    var resp = http != null ? http.Response as HttpWebResponse : null;
                    if (resp != null && (int)resp.StatusCode == 500)
                        Status = "sender error 500: peer has no active playback device?";
                    else
                        Status = "offline: " + inner.Message;
                }
                finally
                {
                    var w = ws;
                    ws = null;
                    if (w != null) { try { w.Abort(); w.Dispose(); } catch { } }
                    if (output != null) { try { output.Stop(); output.Dispose(); } catch { } }
                }
            retry:
                int delay = 3000;
                if (quickRetries > 0) { delay = quickRetries == 6 ? 300 : 1000; quickRetries--; }
                if (!stop) wake.WaitOne(delay);
            }
        }
    }

    // Connection health for the incoming stream and the path to the peer.
    //
    // Audio rides a websocket (TCP), so a lost packet never shows up as missing audio: TCP resends it and
    // everything behind it waits. What you hear is one of these, and each is counted:
    //   stall    frames stop arriving, then the backlog lands in a burst (a lost packet or a busy link).
    //            A pause followed by audio at the normal rate is the source going quiet, not a stall.
    //   dropout  the playback buffer ran dry during a stall: a gap in the sound.
    //   trim     the buffer passed 150 ms (a burst after a stall, or clock drift) and the backlog was
    //            thrown away to keep latency down: a skip.
    // UDP probes on the discovery port measure real packet loss and round-trip time on the LAN path.
    class Health
    {
        public class Window
        {
            public int Frames, Stalls, Dropouts, Trims, DecryptFails, Disconnects;
            public double MaxGapMs, DropoutMs, TrimmedMs;
            public double DepthSum, DepthMax; public int DepthN;
            public int ProbesSent, ProbesLost, ProbesOk; public double RttSum, RttMax;
            public int CtlAsks, CtlMisses; public double CtlSum, CtlMax;
            // Audio lost inside the senders this minute (-1: unknown, sender older than 1.3.1 or unreachable).
            public long OwnGaps = -1, OwnDrops = -1, PeerGaps = -1, PeerDrops = -1;
        }

        // Cumulative loss counters a sender reports on /audioswitch/info (sender 1.3.1+).
        class SenderCounters
        {
            public long Gaps = -1, Drops = -1, GapsAtRoll = -1, DropsAtRoll = -1;
            public static long Delta(long now, long before)
            {
                if (now < 0) return -1;
                if (before < 0) return 0;
                return now >= before ? now - before : now;   // lower than before: the sender restarted
            }
        }
        readonly SenderCounters own = new SenderCounters(), peer = new SenderCounters();

        readonly object l = new object();
        Window minute = new Window(), lastMinute, total = new Window();
        public volatile string LastProblem;
        public volatile bool PeerAnswersProbes;
        public double DepthMs;   // current playback buffer, ms (receiver thread writes, UI reads)
        readonly Action<string> log;
        DateTime lastDropoutLog = DateTime.MinValue; int unloggedDropouts;

        public Health(Action<string> log) { this.log = log; }

        void Both(Action<Window> a) { lock (l) { a(minute); a(total); } }

        void Problem(string what)
        {
            LastProblem = DateTime.Now.ToString("HH:mm:ss") + " " + what;
        }

        public void Frame(double depthMs, bool feeding)
        {
            Volatile.Write(ref DepthMs, depthMs);
            Both(w =>
            {
                w.Frames++;
                if (feeding) { w.DepthSum += depthMs; w.DepthN++; if (depthMs > w.DepthMax) w.DepthMax = depthMs; }
            });
        }

        public void Stall(double gapMs, double dropoutMs, bool feeding)
        {
            Both(w =>
            {
                w.Stalls++;
                if (gapMs > w.MaxGapMs) w.MaxGapMs = gapMs;
                if (dropoutMs > 0) { w.Dropouts++; w.DropoutMs += dropoutMs; }
            });
            string what = "stall " + (int)gapMs + " ms" + (dropoutMs > 0 ? ", " + (int)dropoutMs + " ms of silence" : "");
            Problem(what);
            // Every stall while playing is worth a line; while not playing, only the long ones.
            if (feeding || gapMs >= 500)
            {
                if (dropoutMs > 0 && (DateTime.UtcNow - lastDropoutLog).TotalSeconds < 5) { unloggedDropouts++; return; }
                lastDropoutLog = DateTime.UtcNow;
                log("health: " + what + (feeding ? "" : " (not playing)") +
                    (unloggedDropouts > 0 ? " (+" + unloggedDropouts + " more in the last 5 s)" : ""));
                unloggedDropouts = 0;
            }
        }

        public void Trim(double trimmedMs, bool feeding)
        {
            Both(w => { w.Trims++; w.TrimmedMs += trimmedMs; });
            if (!feeding) return;
            Problem("trimmed " + (int)trimmedMs + " ms backlog");
            log("health: buffer reached " + (int)trimmedMs + " ms, dropped the backlog (audible skip)");
        }

        public void DecryptFail() { Both(w => w.DecryptFails++); }

        public void Disconnected(string why)
        {
            Both(w => w.Disconnects++);
            Problem("stream dropped: " + why);
            log("health: stream dropped: " + why);
        }

        // Latest cumulative counters from a sender; gaps < 0 means it didn't report them.
        public void Sender(bool isPeer, long gaps, long drops)
        {
            long newGaps, newDrops;
            lock (l)
            {
                var c = isPeer ? peer : own;
                newGaps = c.Gaps >= 0 && gaps >= 0 ? SenderCounters.Delta(gaps, c.Gaps) : 0;
                newDrops = c.Drops >= 0 && drops >= 0 ? SenderCounters.Delta(drops, c.Drops) : 0;
                if (gaps >= 0 && c.GapsAtRoll < 0) { c.GapsAtRoll = gaps; c.DropsAtRoll = drops; }
                c.Gaps = gaps;
                c.Drops = drops;
            }
            if (newGaps > 0 || newDrops > 0)
            {
                string who = isPeer ? "the other machine's sender" : "this machine's sender";
                string what = who + ": " + newGaps + " capture gap" + (newGaps == 1 ? "" : "s") + ", " + newDrops + " dropped frame" + (newDrops == 1 ? "" : "s");
                Problem(what);
                log("health: " + what);
            }
        }

        public void ProbeSent() { Both(w => w.ProbesSent++); }

        public void ProbeReply(double rttMs)
        {
            PeerAnswersProbes = true;
            Both(w => { w.ProbesOk++; w.RttSum += rttMs; if (rttMs > w.RttMax) w.RttMax = rttMs; });
            if (rttMs >= 50) { Problem("LAN round trip " + (int)rttMs + " ms"); log("health: slow LAN round trip " + (int)rttMs + " ms"); }
        }

        int lostRun;
        public void ProbeLost()
        {
            if (!PeerAnswersProbes) return;   // an older peer that doesn't answer probes isn't packet loss
            Both(w => w.ProbesLost++);
            Problem("probe lost");
            if (++lostRun == 3) log("health: 3+ UDP probes in a row lost to the peer");
        }

        public void ProbeRunOk() { lostRun = 0; }

        public void Control(double ms)
        {
            Both(w =>
            {
                w.CtlAsks++;
                if (ms < 0) { w.CtlMisses++; return; }
                w.CtlSum += ms; if (ms > w.CtlMax) w.CtlMax = ms;
            });
        }

        // Called once a minute: closes the current window and returns it.
        public Window Roll()
        {
            lock (l)
            {
                foreach (var c in new[] { own, peer })
                {
                    long g = SenderCounters.Delta(c.Gaps, c.GapsAtRoll), d = SenderCounters.Delta(c.Drops, c.DropsAtRoll);
                    if (c == own) { minute.OwnGaps = g; minute.OwnDrops = d; } else { minute.PeerGaps = g; minute.PeerDrops = d; }
                    c.GapsAtRoll = c.Gaps;
                    c.DropsAtRoll = c.Drops;
                }
                lastMinute = minute;
                minute = new Window();
                return lastMinute;
            }
        }

        static string Ms(double v) { return v < 10 ? v.ToString("0.0") : ((int)v).ToString(); }

        static string StreamLine(Window w)
        {
            string s = w.Stalls + " stall" + (w.Stalls == 1 ? "" : "s");
            if (w.Stalls > 0) s += " (worst " + (int)w.MaxGapMs + " ms)";
            s += ", " + w.Dropouts + " dropout" + (w.Dropouts == 1 ? "" : "s");
            if (w.Dropouts > 0) s += " (" + (int)w.DropoutMs + " ms)";
            s += ", " + w.Trims + " trim" + (w.Trims == 1 ? "" : "s");
            if (w.Disconnects > 0) s += ", " + w.Disconnects + " reconnect" + (w.Disconnects == 1 ? "" : "s");
            if (w.DecryptFails > 0) s += ", " + w.DecryptFails + " bad frames";
            return s;
        }

        static string NetLine(Window w, bool answers)
        {
            string s;
            if (w.ProbesSent == 0) s = "no probes yet";
            else if (!answers) s = "peer doesn't answer UDP probes (needs AudioSwitch 1.3+)";
            else
            {
                s = "UDP " + w.ProbesLost + "/" + w.ProbesSent + " lost";
                if (w.ProbesSent > 0) s += " (" + (100.0 * w.ProbesLost / w.ProbesSent).ToString("0.#") + "%)";
                if (w.ProbesOk > 0) s += ", RTT " + Ms(w.RttSum / w.ProbesOk) + " avg / " + Ms(w.RttMax) + " max ms";
            }
            if (w.CtlAsks > 0)
                s += "; control " + (w.CtlAsks - w.CtlMisses > 0 ? Ms(w.CtlSum / (w.CtlAsks - w.CtlMisses)) + " ms" : "-") +
                     (w.CtlMisses > 0 ? ", " + w.CtlMisses + "/" + w.CtlAsks + " unanswered" : "");
            return s;
        }

        public string StreamText(bool feeding)
        {
            lock (l)
            {
                string depth = feeding ? "buffer " + (int)Volatile.Read(ref DepthMs) + " ms now" : "not playing";
                if (lastMinute != null && lastMinute.DepthN > 0)
                    depth += ", " + (int)(lastMinute.DepthSum / lastMinute.DepthN) + " avg / " + (int)lastMinute.DepthMax + " max last min";
                return depth + "\nLast minute: " + (lastMinute != null ? StreamLine(lastMinute) : "collecting...") +
                       "\nSince start: " + StreamLine(total);
            }
        }

        static string SenderLine(long gaps, long drops)
        {
            if (gaps < 0) return "not reported (needs sender 1.3.1+)";
            return gaps + " capture gap" + (gaps == 1 ? "" : "s") + ", " + drops + " dropped frame" + (drops == 1 ? "" : "s");
        }

        // Audio each sender lost before sending: capture gaps (the capture buffer overflowed) and
        // dropped frames (a client's send queue was full).
        public string SenderText()
        {
            lock (l)
            {
                Func<bool, string> one = isPeer =>
                {
                    var c = isPeer ? peer : own;
                    string last = lastMinute == null ? "collecting..." :
                        SenderLine(isPeer ? lastMinute.PeerGaps : lastMinute.OwnGaps, isPeer ? lastMinute.PeerDrops : lastMinute.OwnDrops);
                    return (isPeer ? "Other machine: " : "This machine: ") + "last minute " + last +
                           (c.Gaps >= 0 ? "; since it started " + c.Gaps + " / " + c.Drops : "");
                };
                return one(true) + "\n" + one(false);
            }
        }

        public string NetText()
        {
            lock (l)
                return "Last minute: " + (lastMinute != null ? NetLine(lastMinute, PeerAnswersProbes) : "collecting...") +
                       "\nSince start: " + NetLine(total, PeerAnswersProbes);
        }

        public string StateText()
        {
            lock (l)
                return "stalls=" + total.Stalls + " dropouts=" + total.Dropouts + " trims=" + total.Trims +
                       " reconnects=" + total.Disconnects + " probes-lost=" + total.ProbesLost + "/" + total.ProbesSent +
                       " buffer-ms=" + (int)Volatile.Read(ref DepthMs) +
                       " peer-sender=" + (peer.Gaps >= 0 ? peer.Gaps + "gaps/" + peer.Drops + "drops" : "n/a") +
                       " own-sender=" + (own.Gaps >= 0 ? own.Gaps + "gaps/" + own.Drops + "drops" : "n/a") +
                       " last-problem=[" + (LastProblem ?? "none") + "]";
        }

        public const string CsvHeader = "time,mode,frames,stalls,worst_gap_ms,dropouts,dropout_ms,trims,trimmed_ms,avg_buffer_ms,max_buffer_ms," +
                                        "reconnects,bad_frames,probes_sent,probes_lost,rtt_avg_ms,rtt_max_ms,ctl_avg_ms,ctl_unanswered,tcp_resent_whole_pc," +
                                        "peer_capture_gaps,peer_send_drops,own_capture_gaps,own_send_drops";

        public static string CsvRow(Window w, string mode, long tcpResent)
        {
            Func<double, string> f = v => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return string.Join(",", new[]
            {
                DateTime.Now.ToString("s"), mode, w.Frames.ToString(), w.Stalls.ToString(), f(w.MaxGapMs), w.Dropouts.ToString(), f(w.DropoutMs),
                w.Trims.ToString(), f(w.TrimmedMs), w.DepthN > 0 ? f(w.DepthSum / w.DepthN) : "", w.DepthN > 0 ? f(w.DepthMax) : "",
                w.Disconnects.ToString(), w.DecryptFails.ToString(), w.ProbesSent.ToString(), w.ProbesLost.ToString(),
                w.ProbesOk > 0 ? f(w.RttSum / w.ProbesOk) : "", w.ProbesOk > 0 ? f(w.RttMax) : "",
                w.CtlAsks > w.CtlMisses ? f(w.CtlSum / (w.CtlAsks - w.CtlMisses)) : "", w.CtlMisses.ToString(),
                tcpResent >= 0 ? tcpResent.ToString() : "",
                w.PeerGaps >= 0 ? w.PeerGaps.ToString() : "", w.PeerDrops >= 0 ? w.PeerDrops.ToString() : "",
                w.OwnGaps >= 0 ? w.OwnGaps.ToString() : "", w.OwnDrops >= 0 ? w.OwnDrops.ToString() : "",
            });
        }
    }

    // A status message for the tray and state.txt rather than an "offline" error.
    class StatusException : Exception
    {
        public StatusException(string message) : base(message) { }
    }

    // Keys derived from the pairing code both machines share (local\key.txt): AES-256-CTR plus an HMAC-SHA256
    // tag for audio frames (must match sender/audioswitch.go), and HMAC-SHA256 for control messages.
    class SwitchCrypto
    {
        readonly byte[] macKey, ctlKey, discKey;
        readonly ICryptoTransform ecb;
        readonly Dictionary<string, long> seenNonces = new Dictionary<string, long>();
        public readonly string Code;

        SwitchCrypto(string code)
        {
            Code = code;
            var ikm = Encoding.ASCII.GetBytes(code);
            var salt = Encoding.ASCII.GetBytes("audioswitch-v1");
            var aes = new AesCryptoServiceProvider { Key = Hkdf32(ikm, salt, "audio-enc"), Mode = CipherMode.ECB, Padding = PaddingMode.None };
            ecb = aes.CreateEncryptor();
            macKey = Hkdf32(ikm, salt, "audio-mac");
            ctlKey = Hkdf32(ikm, salt, "control");
            discKey = Hkdf32(ikm, salt, "discovery");
        }

        public string BeaconMac(string body)
        {
            using (var h = new HMACSHA256(discKey))
                return BitConverter.ToString(h.ComputeHash(Encoding.ASCII.GetBytes(body)), 0, 16).Replace("-", "").ToLowerInvariant();
        }

        public bool CheckBeacon(string body, string mac) { return SameText(BeaconMac(body), mac); }

        public static string Normalize(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s.ToUpperInvariant())
                if ((ch >= 'A' && ch <= 'Z') || (ch >= '2' && ch <= '7')) sb.Append(ch);
            return sb.ToString();
        }

        public static string Grouped(string code)
        {
            var parts = new List<string>();
            for (int i = 0; i < code.Length; i += 4) parts.Add(code.Substring(i, Math.Min(4, code.Length - i)));
            return string.Join("-", parts.ToArray());
        }

        public static SwitchCrypto Load(string dir)
        {
            try
            {
                string code = Normalize(File.ReadAllText(Path.Combine(dir, "local", "key.txt")));
                return code.Length >= 16 ? new SwitchCrypto(code) : null;
            }
            catch { return null; }
        }

        static byte[] Hkdf32(byte[] ikm, byte[] salt, string info)
        {
            byte[] prk;
            using (var h = new HMACSHA256(salt)) prk = h.ComputeHash(ikm);
            var inf = Encoding.ASCII.GetBytes(info);
            var buf = new byte[inf.Length + 1];
            Buffer.BlockCopy(inf, 0, buf, 0, inf.Length);
            buf[inf.Length] = 1;
            using (var h = new HMACSHA256(prk)) return h.ComputeHash(buf);
        }

        static bool SameTag(byte[] a, int aOff, byte[] b, int bOff, int n)
        {
            int d = 0;
            for (int i = 0; i < n; i++) d |= a[aOff + i] ^ b[bOff + i];
            return d == 0;
        }

        // Frame: 0xA5 | 0x01 | IV (16) | ciphertext | tag (16). Returns the plaintext, or null if it doesn't verify.
        public byte[] Decrypt(byte[] f)
        {
            if (f.Length < 34 || f[0] != 0xA5 || f[1] != 1) return null;
            int n = f.Length - 34;
            byte[] tag;
            using (var h = new HMACSHA256(macKey)) tag = h.ComputeHash(f, 0, 18 + n);
            if (!SameTag(tag, 0, f, 18 + n, 16)) return null;

            // CTR: keystream = AES-ECB of the counter blocks, counter = IV as a 128-bit big-endian number.
            int blocks = (n + 15) / 16;
            var ctr = new byte[blocks * 16];
            var iv = new byte[16];
            Buffer.BlockCopy(f, 2, iv, 0, 16);
            for (int b = 0; b < blocks; b++)
            {
                Buffer.BlockCopy(iv, 0, ctr, b * 16, 16);
                for (int i = 15; i >= 0; i--) if (++iv[i] != 0) break;
            }
            var ks = new byte[ctr.Length];
            ecb.TransformBlock(ctr, 0, ctr.Length, ks, 0);
            var p = new byte[n];
            for (int i = 0; i < n; i++) p[i] = (byte)(f[18 + i] ^ ks[i]);
            return p;
        }

        string Mac(string s)
        {
            using (var h = new HMACSHA256(ctlKey))
                return BitConverter.ToString(h.ComputeHash(Encoding.ASCII.GetBytes(s)), 0, 16).Replace("-", "").ToLowerInvariant();
        }

        static bool SameText(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        static long NowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        // Signed line: command|unix-ms|nonce|mac
        public string Sign(string cmd, out string nonce)
        {
            var r = new byte[8];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(r);
            nonce = BitConverter.ToString(r).Replace("-", "").ToLowerInvariant();
            string body = cmd + "|" + NowMs() + "|" + nonce;
            return body + "|" + Mac(body);
        }

        // Returns the command if the line is signed with our key, fresh (2 min) and not a replay; otherwise null.
        public string Verify(string line, out string nonce)
        {
            nonce = null;
            if (line == null) return null;
            var p = line.Split('|');
            long ts;
            if (p.Length != 4 || !long.TryParse(p[1], out ts)) return null;
            if (!SameText(Mac(p[0] + "|" + p[1] + "|" + p[2]), p[3])) return null;
            long now = NowMs();
            if (Math.Abs(now - ts) > 120000) return null;
            lock (seenNonces)
            {
                foreach (var old in seenNonces.Where(kv => now - kv.Value > 300000).Select(kv => kv.Key).ToList()) seenNonces.Remove(old);
                if (seenNonces.ContainsKey(p[2])) return null;
                seenNonces[p[2]] = now;
            }
            nonce = p[2];
            return p[0];
        }

        public string SignReply(string reply, string nonce) { return reply + "|" + Mac("R|" + reply + "|" + nonce); }

        public string VerifyReply(string line, string nonce)
        {
            if (line == null) return null;
            int bar = line.LastIndexOf('|');
            if (bar < 0) return null;
            string reply = line.Substring(0, bar);
            return SameText(Mac("R|" + reply + "|" + nonce), line.Substring(bar + 1)) ? reply : null;
        }
    }

    // LAN discovery, so nobody has to configure an address. Every 3 s each AudioSwitch broadcasts
    //   AS1|instance-id|sender-port|control-port|unix-ms|nonce|mac
    // on UDP discoveryPort to every local IPv4 subnet, signed with a key derived from the pairing code.
    // The peer is wherever a valid, fresh beacon from another install came from; other pairs on the same
    // LAN use other codes and are ignored.
    //
    // The same socket carries health probes once a second, sent to the peer's discovery port:
    //   AP1|instance-id|seq|mac   probe; the peer answers with
    //   AR1|instance-id|seq|mac   echoing the prober's id and seq. Unanswered after 2 s = lost.
    // Peers older than 1.3 ignore them, which Health reports instead of counting as loss.
    class Discovery
    {
        public volatile string PeerAddress;
        public volatile int PeerSenderPort, PeerControlPort;
        public event Action Changed;
        long lastSeenTicks;

        readonly SwitchCrypto crypto;
        readonly string instanceId;
        readonly int port, senderPort, controlPort;
        readonly Action<string> log;
        readonly Dictionary<string, long> seenNonces = new Dictionary<string, long>();
        UdpClient listener;
        volatile bool stop;
        string lastOtherInstance;

        readonly Health health;
        readonly Dictionary<long, long> probesOut = new Dictionary<long, long>();   // seq -> Stopwatch ticks
        readonly Stopwatch probeClock = Stopwatch.StartNew();
        long probeSeq;

        public Discovery(SwitchCrypto crypto, string instanceId, int port, int senderPort, int controlPort, Action<string> log, Health health)
        {
            this.health = health;
            this.crypto = crypto;
            this.instanceId = instanceId;
            this.port = port;
            this.senderPort = senderPort;
            this.controlPort = controlPort;
            this.log = log;
        }

        public bool Fresh { get { return DateTime.UtcNow.Ticks - Interlocked.Read(ref lastSeenTicks) < TimeSpan.FromSeconds(30).Ticks; } }

        public double SecondsSinceSeen { get { return TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Interlocked.Read(ref lastSeenTicks)).TotalSeconds; } }

        public void Start()
        {
            listener = new UdpClient();
            listener.ExclusiveAddressUse = false;
            listener.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            listener.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            foreach (ThreadStart body in new ThreadStart[] { Listen, Announce, Probe })
            {
                var t = new Thread(body);
                t.IsBackground = true;
                t.Start();
            }
        }

        public void Stop()
        {
            stop = true;
            try { listener.Close(); } catch { }
        }

        static long NowMs() { return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); }

        void Announce()
        {
            var rng = new RNGCryptoServiceProvider();
            while (!stop)
            {
                var r = new byte[8];
                rng.GetBytes(r);
                string body = "AS1|" + instanceId + "|" + senderPort + "|" + controlPort + "|" + NowMs() + "|" +
                              BitConverter.ToString(r).Replace("-", "").ToLowerInvariant();
                byte[] pkt = Encoding.ASCII.GetBytes(body + "|" + crypto.BeaconMac(body));
                foreach (var target in BroadcastTargets())
                {
                    try
                    {
                        using (var u = new UdpClient(new IPEndPoint(target.Item1, 0)))
                        {
                            u.EnableBroadcast = true;
                            u.Send(pkt, pkt.Length, new IPEndPoint(target.Item2, port));
                        }
                    }
                    catch { }
                }
                Thread.Sleep(3000);
            }
        }

        void Probe()
        {
            while (!stop)
            {
                Thread.Sleep(1000);
                long now = probeClock.ElapsedTicks;
                // Anything still unanswered after 2 s is lost.
                var lost = new List<long>();
                lock (probesOut)
                {
                    foreach (var kv in probesOut)
                        if (now - kv.Value > Stopwatch.Frequency * 2) lost.Add(kv.Key);
                    foreach (var k in lost) probesOut.Remove(k);
                }
                foreach (var k in lost) health.ProbeLost();

                string peer = PeerAddress;
                if (peer == null || !Fresh) continue;
                long seq = ++probeSeq;
                string body = "AP1|" + instanceId + "|" + seq;
                byte[] pkt = Encoding.ASCII.GetBytes(body + "|" + crypto.BeaconMac(body));
                lock (probesOut) probesOut[seq] = probeClock.ElapsedTicks;
                try
                {
                    listener.Send(pkt, pkt.Length, new IPEndPoint(IPAddress.Parse(peer), port));
                    health.ProbeSent();
                }
                catch { lock (probesOut) probesOut.Remove(seq); }
            }
        }

        // (local address, subnet broadcast address) for every IPv4 subnet that's up, skipping loopback,
        // link-local and the 100.64.0.0/10 range VPNs such as Tailscale use.
        static IEnumerable<Tuple<IPAddress, IPAddress>> BroadcastTargets()
        {
            var list = new List<Tuple<IPAddress, IPAddress>>();
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    byte[] ip = ua.Address.GetAddressBytes(), mask = ua.IPv4Mask.GetAddressBytes();
                    if (ip[0] == 169 && ip[1] == 254) continue;
                    if (ip[0] == 100 && (ip[1] & 0xC0) == 64) continue;
                    if (mask[0] == 255 && mask[1] == 255 && mask[2] == 255 && mask[3] == 255) continue;
                    var b = new byte[4];
                    for (int i = 0; i < 4; i++) b[i] = (byte)(ip[i] | ~mask[i]);
                    list.Add(Tuple.Create(ua.Address, new IPAddress(b)));
                }
            }
            return list;
        }

        void Listen()
        {
            var from = new IPEndPoint(IPAddress.Any, 0);
            while (!stop)
            {
                byte[] d;
                try { d = listener.Receive(ref from); }
                catch { if (stop) return; Thread.Sleep(200); continue; }
                try { Handle(Encoding.ASCII.GetString(d), from.Address, from); } catch { }
            }
        }

        void Handle(string s, IPAddress from, IPEndPoint fromEp)
        {
            var p = s.Split('|');
            if (p.Length == 4 && (p[0] == "AP1" || p[0] == "AR1"))
            {
                if (!crypto.CheckBeacon(string.Join("|", p, 0, 3), p[3])) return;
                if (p[0] == "AP1")
                {
                    if (p[1] == instanceId) return;
                    string body = "AR1|" + p[1] + "|" + p[2];
                    byte[] r = Encoding.ASCII.GetBytes(body + "|" + crypto.BeaconMac(body));
                    try { listener.Send(r, r.Length, fromEp); } catch { }
                    return;
                }
                long seq, sent;
                if (p[1] != instanceId || !long.TryParse(p[2], out seq)) return;
                lock (probesOut)
                {
                    if (!probesOut.TryGetValue(seq, out sent)) return;
                    probesOut.Remove(seq);
                }
                health.ProbeRunOk();
                health.ProbeReply((probeClock.ElapsedTicks - sent) * 1000.0 / Stopwatch.Frequency);
                return;
            }
            if (p.Length != 7 || p[0] != "AS1") return;
            if (!crypto.CheckBeacon(string.Join("|", p, 0, 6), p[6])) return;
            if (p[1] == instanceId) return;
            long ts;
            if (!long.TryParse(p[4], out ts) || Math.Abs(NowMs() - ts) > 30000) return;
            long now = NowMs();
            lock (seenNonces)
            {
                foreach (var old in seenNonces.Where(kv => now - kv.Value > 60000).Select(kv => kv.Key).ToList()) seenNonces.Remove(old);
                if (seenNonces.ContainsKey(p[5])) return;
                seenNonces[p[5]] = now;
            }
            int sp, cp;
            if (!int.TryParse(p[2], out sp) || !int.TryParse(p[3], out cp)) return;
            if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
            string addr = from.ToString();
            if (lastOtherInstance != null && lastOtherInstance != p[1])
                log("discovery: another AudioSwitch with this pairing code at " + addr + "; using the most recent one");
            lastOtherInstance = p[1];
            Interlocked.Exchange(ref lastSeenTicks, DateTime.UtcNow.Ticks);
            bool changed = addr != PeerAddress || sp != PeerSenderPort || cp != PeerControlPort;
            PeerAddress = addr;
            PeerSenderPort = sp;
            PeerControlPort = cp;
            if (changed)
            {
                log("discovery: peer at " + addr + " (sender " + sp + ", control " + cp + ")");
                var h = Changed;
                if (h != null) h();
            }
        }
    }

    // Line protocol between the two AudioSwitch instances on TCP controlPort, every line and reply signed
    // with the pairing code (see SwitchCrypto.Sign):
    //   SENDING 1|0  the peer started or stopped sending its audio to us. Replies "OK receiver=connected|offline".
    //   TOGGLE       the peer asks us to toggle sending our audio to it (pull). Replies "OK".
    //   QUIT         from this machine only: exit cleanly (used by the installer).
    static class PeerLink
    {
        public static string Ask(SwitchCrypto crypto, string host, int port, string cmd)
        {
            if (crypto == null) return null;
            try
            {
                using (var c = new TcpClient())
                {
                    var ar = c.BeginConnect(host, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(1500)) return null;
                    c.EndConnect(ar);
                    var s = c.GetStream();
                    s.ReadTimeout = 2000;
                    string nonce;
                    var b = Encoding.ASCII.GetBytes(crypto.Sign(cmd, out nonce) + "\n");
                    s.Write(b, 0, b.Length);
                    return crypto.VerifyReply(new StreamReader(s, Encoding.ASCII).ReadLine(), nonce);
                }
            }
            catch { return null; }
        }
    }

    class TrayContext : ApplicationContext
    {

        uint hkMod = 0, hkVk = 0x7C;
        string hkName = "F13";

        NotifyIcon ni = new NotifyIcon();
        Timer timer = new Timer();
        HotKeyWindow hk;
        Control invoker = new Control();
        Icon localIcon, sendIcon, recvIcon;
        string dir = AppDomain.CurrentDomain.BaseDirectory;

        Receiver receiver;
        Health health;
        string configError = "";
        // This machine's ports (from local\network.json, all optional).
        int senderPort = 8080, controlPort = 8091, discoveryPort = 8092;
        // Optional fixed peer (for scripted installs); discovery wins whenever it has heard the peer recently.
        string configuredHost;
        int configuredSenderPort = 8080, configuredControlPort = 8091;
        // Last address discovery found, so a restart can reach the peer before its first beacon.
        string cachedHost;
        int cachedSenderPort = 8080, cachedControlPort = 8091;
        Discovery discovery;

        string CurrentPeerHost
        {
            get
            {
                if (discovery != null && discovery.Fresh) return discovery.PeerAddress;
                return !string.IsNullOrEmpty(configuredHost) ? configuredHost : cachedHost;
            }
        }

        int CurrentPeerSenderPort
        {
            get
            {
                if (discovery != null && discovery.Fresh) return discovery.PeerSenderPort;
                return !string.IsNullOrEmpty(configuredHost) ? configuredSenderPort : cachedSenderPort;
            }
        }

        int CurrentPeerControlPort
        {
            get
            {
                if (discovery != null && discovery.Fresh) return discovery.PeerControlPort;
                return !string.IsNullOrEmpty(configuredHost) ? configuredControlPort : cachedControlPort;
            }
        }

        string PeerSource
        {
            get
            {
                if (discovery != null && discovery.Fresh) return "discovered " + (int)discovery.SecondsSinceSeen + " s ago";
                if (!string.IsNullOrEmpty(configuredHost)) return "configured";
                return cachedHost != null ? "last seen" : "not found yet";
            }
        }
        TcpListener listener;

        volatile bool sending;
        string mutedDeviceId;
        int heartbeatTick, peerMisses;
        volatile string peerState = "not contacted";
        long lastPeerMsgTicks;
        readonly object logLock = new object();

        string EventLog { get { return Path.Combine(dir, "events.log"); } }
        string PrefsPath { get { return Path.Combine(dir, "prefs.txt"); } }

        // Off by default; toggled under Preferences in the tray menu and saved per machine.
        bool notifications;
        // On by default. The sender reads the same prefs.txt, so this covers both directions on this machine.
        volatile bool encryptAudio = true;
        SwitchCrypto crypto;

        void LoadPrefs()
        {
            try
            {
                if (!File.Exists(PrefsPath)) return;
                foreach (var line in File.ReadAllLines(PrefsPath))
                {
                    if (line.Trim() == "notifications=1") notifications = true;
                    if (line.Trim() == "encrypt=0") encryptAudio = false;
                }
            }
            catch { }
        }

        void SavePrefs()
        {
            try
            {
                File.WriteAllText(PrefsPath, "notifications=" + (notifications ? "1" : "0") + Environment.NewLine +
                                             "encrypt=" + (encryptAudio ? "1" : "0") + Environment.NewLine);
            }
            catch { }
        }

        // ---- receive-side muting ----
        // While we play the peer's stream, every other session on our default output is muted so the speakers
        // carry exactly one source. Nothing captures on the receiving side, so per-session mute is safe here.
        // What we muted is recorded in rx-muted.txt (session identifier | process) so a crash or restart can
        // put it back. Sessions that were already muted are the user's and are never touched.
        readonly Dictionary<string, string> rxMuted = new Dictionary<string, string>();
        readonly uint myPid = (uint)Process.GetCurrentProcess().Id;
        string RxFile { get { return Path.Combine(dir, "rx-muted.txt"); } }

        // Sessions on every active output, not just the default: after the default changes, apps muted on
        // the old device must still be found to unmute them.
        static IEnumerable<AudioSessionControl> AllRenderSessions()
        {
            foreach (var dev in new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var list = new List<AudioSessionControl>();
                try
                {
                    var mgr = dev.AudioSessionManager;
                    mgr.RefreshSessions();
                    var all = mgr.Sessions;
                    for (int i = 0; i < all.Count; i++) list.Add(all[i]);
                }
                catch { }
                foreach (var x in list) yield return x;
            }
        }

        static IEnumerable<AudioSessionControl> RenderSessions()
        {
            var mgr = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Console).AudioSessionManager;
            mgr.RefreshSessions();
            var all = mgr.Sessions;
            for (int i = 0; i < all.Count; i++) yield return all[i];
        }

        static string ProcName(uint pid)
        {
            if (pid == 0) return "system";
            try { return Process.GetProcessById((int)pid).ProcessName; } catch { return "?"; }
        }

        void MuteOthers()
        {
            bool changed = false;
            try
            {
                foreach (var s in RenderSessions())
                {
                    uint pid = s.GetProcessID;
                    if (pid == myPid) continue;
                    string name = ProcName(pid);
                    if (name == "AudioOverIP-headless") continue;
                    string id = s.GetSessionIdentifier;
                    if (string.IsNullOrEmpty(id) || rxMuted.ContainsKey(id)) continue;
                    if (s.SimpleAudioVolume.Mute) continue;
                    s.SimpleAudioVolume.Mute = true;
                    rxMuted[id] = name;
                    changed = true;
                    Log("rx: muted " + name + " (pid " + pid + ")");
                }
            }
            catch (Exception e) { Log("rx: mute failed: " + e.Message); }
            if (changed) SaveRxMuted();
        }

        void RestoreOthers(string why)
        {
            if (rxMuted.Count == 0) return;
            try
            {
                foreach (var s in AllRenderSessions())
                {
                    string id = s.GetSessionIdentifier;
                    if (id != null && rxMuted.ContainsKey(id) && s.SimpleAudioVolume.Mute) s.SimpleAudioVolume.Mute = false;
                }
            }
            catch (Exception e) { Log("rx: restore failed: " + e.Message); }
            Log("rx: restored " + rxMuted.Count + " session(s): " + string.Join(", ", rxMuted.Values.Distinct().ToArray()) + " (" + why + ")");
            rxMuted.Clear();
            SaveRxMuted();
        }

        void SaveRxMuted()
        {
            try
            {
                if (rxMuted.Count == 0) { File.Delete(RxFile); return; }
                File.WriteAllLines(RxFile, rxMuted.Select(kv => kv.Key + "|" + kv.Value).ToArray());
            }
            catch { }
        }

        void RestoreRxAfterCrash()
        {
            try
            {
                if (!File.Exists(RxFile)) return;
                foreach (var line in File.ReadAllLines(RxFile))
                {
                    int bar = line.LastIndexOf('|');
                    if (bar > 0) rxMuted[line.Substring(0, bar)] = line.Substring(bar + 1);
                }
                RestoreOthers("left over from a previous run");
            }
            catch { }
        }

        void ApplyRx()
        {
            bool rx = receiver != null && receiver.Feed && !sending;
            if (rx) MuteOthers();
            else RestoreOthers(sending ? "we started sending" : "left receive mode");
        }

        // Windows tells us when the default output changes. Reopen the receiver's output on the new device,
        // move the send-mode endpoint mute to it, and let the next tick re-mute apps there in receive mode.
        class DeviceWatcher : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
        {
            readonly Action<string> defaultChanged;
            public DeviceWatcher(Action<string> defaultChanged) { this.defaultChanged = defaultChanged; }
            public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
            {
                if (flow == DataFlow.Render && role == Role.Console) defaultChanged(defaultDeviceId);
            }
            public void OnDeviceStateChanged(string deviceId, DeviceState newState) { }
            public void OnDeviceAdded(string pwstrDeviceId) { }
            public void OnDeviceRemoved(string deviceId) { }
            public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
        }

        MMDeviceEnumerator deviceEvents;
        DeviceWatcher deviceWatcher;

        void WatchDefaultOutput()
        {
            try
            {
                deviceEvents = new MMDeviceEnumerator();
                deviceWatcher = new DeviceWatcher(id => invoker.BeginInvoke((MethodInvoker)delegate { DefaultOutputChanged(id); }));
                deviceEvents.RegisterEndpointNotificationCallback(deviceWatcher);
            }
            catch (Exception e) { Log("can't watch for output device changes: " + e.Message); }
        }

        void DefaultOutputChanged(string id)
        {
            string name = id;
            try { name = new MMDeviceEnumerator().GetDevice(id).FriendlyName; } catch { }
            Log("default output changed to " + name);
            if (receiver != null) receiver.Kick();
            if (sending)
            {
                MuteEndpoint(false);
                MuteEndpoint(true);
            }
            if (rxMuted.Count > 0) { RestoreOthers("default output changed"); ApplyRx(); }
        }

        void StartDiscovery()
        {
            discovery = new Discovery(crypto, InstanceId(), discoveryPort, senderPort, controlPort, Log, health);
            discovery.Changed += delegate
            {
                SavePeerCache(discovery.PeerAddress, discovery.PeerSenderPort, discovery.PeerControlPort);
                receiver.Kick();
            };
            discovery.Start();
        }

        // Second launches signal this event; show the status window when they do.
        void WatchShowRequests()
        {
            var ev = new EventWaitHandle(false, EventResetMode.AutoReset, Program.ShowEventName);
            var t = new Thread(delegate()
            {
                while (true)
                {
                    ev.WaitOne();
                    invoker.BeginInvoke((MethodInvoker)delegate { ShowStatusWindow(); });
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        Form statusForm;

        void ShowStatusWindow()
        {
            if (statusForm != null && !statusForm.IsDisposed)
            {
                statusForm.WindowState = FormWindowState.Normal;
                statusForm.Activate();
                return;
            }
            var f = new Form
            {
                Text = "AudioSwitch " + AppInfo.Version,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                ShowInTaskbar = true,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(12),
                Font = new Font("Segoe UI", 9f),
                Icon = sending ? sendIcon : (receiver != null && receiver.Feed ? recvIcon : localIcon),
            };
            var layout = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill };
            Func<string, Label> row = delegate(string name)
            {
                layout.Controls.Add(new Label { Text = name, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold), Margin = new Padding(0, 4, 12, 4) });
                var v = new Label { AutoSize = true, MaximumSize = new Size(420, 0), Margin = new Padding(0, 4, 0, 4) };
                layout.Controls.Add(v);
                return v;
            };
            var mode = row("Mode");
            var peer = row("Other machine");
            var stream = row("Its audio");
            var control = row("Switching link");
            var streamHealth = row("Stream health");
            var netHealth = row("Network");
            var senders = row("Senders");
            var lastProblem = row("Last problem");
            var hotkey = row("Hotkey");
            var code = row("Pairing code");

            var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, Margin = new Padding(0, 12, 0, 0) };
            var send = new Button { AutoSize = true };
            var pull = new Button { Text = "Pull its audio here", AutoSize = true };
            var copy = new Button { Text = "Copy pairing code", AutoSize = true };
            var enter = new Button { Text = "Enter pairing code...", AutoSize = true };
            var setKey = new Button { Text = "Set hotkey...", AutoSize = true };
            var logs = new Button { Text = "Open logs", AutoSize = true };
            logs.Click += delegate { try { Process.Start("explorer.exe", "\"" + dir.TrimEnd('\\') + "\""); } catch { } };
            setKey.Click += delegate { SetHotkeyDialog(); };
            send.Click += delegate { ToggleSend(); };
            pull.Click += delegate { Pull(); };
            copy.Click += delegate { if (crypto != null) { try { Clipboard.SetText(SwitchCrypto.Grouped(crypto.Code)); copy.Text = "Copied"; } catch { } } };
            enter.Click += delegate { EnterPairingCode(); };
            buttons.Controls.AddRange(new Control[] { send, pull, copy, enter, setKey, logs });
            layout.Controls.Add(buttons);
            layout.SetColumnSpan(buttons, 2);
            f.Controls.Add(layout);

            MethodInvoker refresh = delegate
            {
                string m = Mode;
                mode.Text = m == "SENDING" ? "Sending this machine's audio to the other machine" :
                            m == "RECEIVING" ? "Playing the other machine's audio here" : "Playing this machine's audio here";
                peer.Text = (CurrentPeerHost ?? "not found yet") + " (" + PeerSource + ")";
                stream.Text = ReceiverStatus;
                control.Text = peerState;
                streamHealth.Text = health.StreamText(receiver != null && receiver.Feed);
                netHealth.Text = health.NetText();
                senders.Text = health.SenderText();
                lastProblem.Text = health.LastProblem ?? "none";
                hotkey.Text = hkName + " sends this machine's audio, " + NameOf(HotKeyWindow.PullMod(hkMod), hkVk) + " pulls the other's";
                code.Text = crypto != null ? SwitchCrypto.Grouped(crypto.Code) : "MISSING: enter the other machine's code";
                send.Text = sending ? "Play my audio here" : "Send my audio there";
                copy.Enabled = crypto != null;
                f.Icon = m == "SENDING" ? sendIcon : m == "RECEIVING" ? recvIcon : localIcon;
            };
            refresh();
            var t = new Timer { Interval = 1000 };
            t.Tick += delegate { refresh(); };
            t.Start();
            f.FormClosed += delegate { t.Stop(); t.Dispose(); statusForm = null; };
            statusForm = f;
            f.Show();
            f.Activate();
        }

        void EnterPairingCode()
        {
            using (var f = new Form
            {
                Text = "Enter pairing code",
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Padding = new Padding(12),
                Font = new Font("Segoe UI", 9f),
                TopMost = true,
            })
            {
                var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
                layout.Controls.Add(new Label
                {
                    Text = "Enter the pairing code shown on the other machine\n(its tray icon > Preferences > Show pairing code):",
                    AutoSize = true,
                });
                var box = new TextBox { Width = 380, Font = new Font("Consolas", 11f), CharacterCasing = CharacterCasing.Upper };
                layout.Controls.Add(box);
                var buttons = new FlowLayoutPanel { AutoSize = true };
                var ok = new Button { Text = "Use this code", AutoSize = true, DialogResult = DialogResult.OK };
                var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                buttons.Controls.AddRange(new Control[] { ok, cancel });
                layout.Controls.Add(buttons);
                f.Controls.Add(layout);
                f.AcceptButton = ok;
                f.CancelButton = cancel;
                if (f.ShowDialog() != DialogResult.OK) return;

                string code = SwitchCrypto.Normalize(box.Text);
                if (code.Length < 16)
                {
                    MessageBox.Show("That code is too short. Copy it exactly from the other machine.", "AudioSwitch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                try
                {
                    Directory.CreateDirectory(Path.Combine(dir, "local"));
                    File.WriteAllText(Path.Combine(dir, "local", "key.txt"), code);
                }
                catch (Exception e)
                {
                    MessageBox.Show("Couldn't save the code: " + e.Message, "AudioSwitch", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                // The sender re-reads key.txt within 5 s; here, switch keys and restart discovery now.
                if (sending) GoLocal(true, null);
                crypto = SwitchCrypto.Load(dir);
                if (discovery != null) discovery.Stop();
                discovery = null;
                if (crypto != null && receiver != null) StartDiscovery();
                if (receiver != null) receiver.Kick();
                Log("pairing code changed from the tray menu");
            }
        }

        void ShowPairingCode()
        {
            if (crypto == null)
            {
                MessageBox.Show("This machine has no pairing code. Reinstall AudioSwitch and enter the code from the other machine.",
                    "AudioSwitch", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            string code = SwitchCrypto.Grouped(crypto.Code);
            try { Clipboard.SetText(code); } catch { }
            MessageBox.Show("Pairing code (copied to the clipboard):\n\n" + code +
                "\n\nBoth machines need the same code. Enter it when installing AudioSwitch on the other machine.",
                "AudioSwitch", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void Notify(int ms, string title, string text, ToolTipIcon icon)
        {
            Log("notice: " + text);
            if (notifications) ni.ShowBalloonTip(ms, title, text, icon);
        }

        void Log(string what)
        {
            lock (logLock)
            {
                try
                {
                    var f = new FileInfo(EventLog);
                    if (f.Exists && f.Length > 1024 * 1024) File.Delete(EventLog);
                    File.AppendAllText(EventLog, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + what + Environment.NewLine);
                }
                catch { }
            }
        }

        void SetFeed(bool on, string why)
        {
            if (receiver == null || receiver.Feed == on) return;
            receiver.Feed = on;
            Log("feed " + (on ? "ON" : "OFF") + " (" + why + ")");
        }

        string MuteFlag { get { return Path.Combine(dir, "endpoint-muted.txt"); } }
        string CfgPath { get { return Path.Combine(dir, "hotkey.txt"); } }

        public TrayContext()
        {
            invoker.CreateControl();
            WatchShowRequests();
            localIcon = MakeIcon(Color.FromArgb(0, 120, 215), "LO");
            sendIcon = MakeIcon(Color.FromArgb(230, 120, 0), "TX");
            recvIcon = MakeIcon(Color.FromArgb(16, 137, 62), "RX");

            health = new Health(Log);
            RestoreEndpointAfterCrash();
            RestoreRxAfterCrash();
            crypto = SwitchCrypto.Load(dir);
            LoadHotkey();
            LoadPrefs();

            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripMenuItem("AudioSwitch " + AppInfo.Version) { Enabled = false });
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Status...", null, delegate { ShowStatusWindow(); });
            menu.Items.Add("Send my audio to peer / play locally", null, delegate { ToggleSend(); });
            menu.Items.Add("Pull peer's audio here", null, delegate { Pull(); });
            var prefs = new ToolStripMenuItem("Preferences");
            var notifyItem = new ToolStripMenuItem("Show notifications") { CheckOnClick = true, Checked = notifications };
            notifyItem.CheckedChanged += delegate { notifications = notifyItem.Checked; SavePrefs(); };
            prefs.DropDownItems.Add(notifyItem);
            var encryptItem = new ToolStripMenuItem("Encrypt audio (set the same on both machines)") { CheckOnClick = true, Checked = encryptAudio };
            encryptItem.CheckedChanged += delegate
            {
                encryptAudio = encryptItem.Checked;
                SavePrefs();
                Log("preference: encrypt audio " + (encryptAudio ? "on" : "off"));
            };
            prefs.DropDownItems.Add(encryptItem);
            prefs.DropDownItems.Add("Show pairing code...", null, delegate { ShowPairingCode(); });
            prefs.DropDownItems.Add("Enter pairing code...", null, delegate { EnterPairingCode(); });
            prefs.DropDownItems.Add("Set hotkey...", null, delegate { SetHotkeyDialog(); });
            menu.Items.Add(prefs);
            menu.Items.Add("Exit", null, delegate { Quit(); });
            ni.ContextMenuStrip = menu;
            ni.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowStatusWindow(); };
            ni.Icon = localIcon;
            ni.Visible = true;

            hk = new HotKeyWindow(hkMod, hkVk);
            hk.Pressed += delegate(int id)
            {
                Log("hotkey " + (id == HotKeyWindow.Pull ? "PULL" : "PUSH") + " pressed");
                if (id == HotKeyWindow.Pull) Pull(); else ToggleSend();
            };


            LoadNetwork();
            WatchDefaultOutput();
            UpdateUi();

            timer.Interval = 1000;
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        // ---- configuration ----

        static int Int(Dictionary<string, object> d, string key, int fallback)
        {
            return d != null && d.ContainsKey(key) ? Convert.ToInt32(d[key]) : fallback;
        }

        string PeerCachePath { get { return Path.Combine(dir, "local", "peer-cache.txt"); } }

        // local\network.json is optional: ports, plus an optional fixed peer host. Discovery finds the peer.
        void LoadNetwork()
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(dir, "local"));
                string path = Path.Combine(dir, "local", "network.json");
                if (File.Exists(path))
                {
                    var root = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path));
                    var peer = root.ContainsKey("peer") ? root["peer"] as Dictionary<string, object> : null;
                    controlPort = Int(root, "controlPort", controlPort);
                    discoveryPort = Int(root, "discoveryPort", discoveryPort);
                    senderPort = Int(root, "senderPort", Int(peer, "port", senderPort));
                    if (peer != null && peer.ContainsKey("host") && !string.IsNullOrWhiteSpace(peer["host"] as string))
                    {
                        configuredHost = ((string)peer["host"]).Trim();
                        configuredSenderPort = Int(peer, "port", senderPort);
                        configuredControlPort = Int(peer, "controlPort", controlPort);
                    }
                }
                LoadPeerCache();

                receiver = new Receiver(() => CurrentPeerHost, () => CurrentPeerSenderPort, () => crypto, () => encryptAudio, health);
                receiver.Feed = false;
                receiver.Start();
                StartControlServer();

                if (crypto == null)
                    Log("WARNING: no pairing code (local\\key.txt): discovery and control are off until there is one");
                else
                {
                    StartDiscovery();
                }
                Log("started " + AppInfo.Version + " (encrypt " + (encryptAudio ? "on" : "off") + "): sender " + senderPort +
                    ", control " + controlPort + ", discovery " + discoveryPort +
                    (configuredHost != null ? ", configured peer " + configuredHost : "") +
                    (cachedHost != null ? ", last seen peer " + cachedHost : "") + ", feed OFF, mode LOCAL");
            }
            catch (Exception e)
            {
                configError = "config error: " + e.Message;
                Log(configError);
                Notify(4000, "AudioSwitch", configError, ToolTipIcon.Warning);
            }
        }

        // A random id per install, so discovery ignores this machine's own beacons.
        string InstanceId()
        {
            string path = Path.Combine(dir, "local", "instance.txt");
            try { if (File.Exists(path)) return File.ReadAllText(path).Trim(); } catch { }
            string id = Guid.NewGuid().ToString("N");
            try { File.WriteAllText(path, id); } catch { }
            return id;
        }

        void LoadPeerCache()
        {
            try
            {
                if (!File.Exists(PeerCachePath)) return;
                var p = File.ReadAllText(PeerCachePath).Trim().Split('|');
                cachedHost = p[0];
                cachedSenderPort = int.Parse(p[1]);
                cachedControlPort = int.Parse(p[2]);
            }
            catch { }
        }

        void SavePeerCache(string host, int sender, int control)
        {
            cachedHost = host;
            cachedSenderPort = sender;
            cachedControlPort = control;
            try { File.WriteAllText(PeerCachePath, host + "|" + sender + "|" + control); } catch { }
        }

        // ---- control channel ----

        void StartControlServer()
        {
            listener = new TcpListener(IPAddress.Any, controlPort);
            listener.Start();
            var t = new Thread(delegate()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); } catch { return; }
                    try { Handle(c); } catch { }
                    finally { c.Close(); }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void Handle(TcpClient c)
        {
            // No address check: the peer's address can change, and every message must carry a valid signature.
            var remote = ((IPEndPoint)c.Client.RemoteEndPoint).Address;
            if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
            var s = c.GetStream();
            s.ReadTimeout = 2000;
            string raw = new StreamReader(s, Encoding.ASCII).ReadLine();
            string nonce = null;
            string line = crypto != null ? crypto.Verify(raw, out nonce) : null;
            if (line == null)
            {
                Log("control: rejected a message from " + remote + (crypto == null ? " (no pairing code here)" : " (bad signature, stale or replayed)"));
                var no = Encoding.ASCII.GetBytes("ERR auth\n");
                s.Write(no, 0, no.Length);
                return;
            }
            Interlocked.Exchange(ref lastPeerMsgTicks, DateTime.UtcNow.Ticks);
            string reply = "ERR";
            if (line == "SENDING 1")
            {
                // Only feed when our receiver can actually play the peer's stream.
                if (receiver.Connected)
                {
                    SetFeed(true, "peer says SENDING 1 from " + remote);
                    invoker.BeginInvoke((MethodInvoker)delegate { ApplyRx(); UpdateUi(); });
                    // Only one side sends at a time: two senders would loop each other's audio back and forth.
                    if (sending) invoker.BeginInvoke((MethodInvoker)delegate { GoLocal(false, "Peer is sending to you, so your audio plays here again"); });
                    reply = "OK receiver=connected";
                }
                else reply = "OK receiver=offline";
            }
            else if (line == "SENDING 0")
            {
                SetFeed(false, "peer says SENDING 0");
                if (rxMuted.Count > 0) invoker.BeginInvoke((MethodInvoker)delegate { ApplyRx(); UpdateUi(); });
                reply = "OK";
            }
            else if (line == "QUIT" && IPAddress.IsLoopback(remote))
            {
                Log("control: QUIT from this machine");
                invoker.BeginInvoke((MethodInvoker)delegate { Quit(); });
                reply = "OK";
            }
            else if (line == "TOGGLE")
            {
                Log("control: peer asked us to toggle sending (pull)");
                invoker.BeginInvoke((MethodInvoker)delegate { ToggleSend(); });
                reply = "OK";
            }
            if (line != "SENDING 0" || reply != "OK") Log("control in: '" + line + "' from " + remote + " -> " + reply);
            var b = Encoding.ASCII.GetBytes(crypto.SignReply(reply, nonce) + "\n");
            s.Write(b, 0, b.Length);
        }

        // ---- switching ----

        void ToggleSend()
        {
            if (sending) { GoLocal(true, null); return; }
            if (receiver == null) { Notify(3000, "AudioSwitch", configError, ToolTipIcon.Warning); return; }

            string reply = PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "SENDING 1");
            Log("control out: 'SENDING 1' -> " + (reply ?? "no answer"));
            if (reply == null || !reply.StartsWith("OK"))
            {
                peerState = "unreachable";
                // The peer may have acted on it even if the answer got lost, so take it back.
                ThreadPool.QueueUserWorkItem(delegate { PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "SENDING 0"); });
                Notify(3000, "AudioSwitch", "Peer AudioSwitch isn't answering. Your audio stays here.", ToolTipIcon.Warning);
                return;
            }
            if (!reply.Contains("receiver=connected"))
            {
                PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "SENDING 0");
                peerState = "reachable, not receiving";
                Notify(3000, "AudioSwitch", "Peer isn't connected to your sender. Your audio stays here.", ToolTipIcon.Warning);
                return;
            }
            peerState = "ok";
            peerMisses = 0;
            SetFeed(false, "we started sending");
            sending = true;
            Log("mode SENDING (endpoint muted)");
            MuteEndpoint(true);
            ApplyRx();
            Notify(1000, "Audio", "Sending your audio to the peer", ToolTipIcon.None);
            UpdateUi();
        }

        void GoLocal(bool notifyPeer, string why)
        {
            bool was = sending;
            sending = false;
            if (was) Log("mode LOCAL (" + (why ?? "toggled back") + ")");
            MuteEndpoint(false);
            if (notifyPeer && CurrentPeerHost != null)
                ThreadPool.QueueUserWorkItem(delegate { PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "SENDING 0"); });
            if (was) Notify(1500, "Audio", why ?? "Playing your audio here", ToolTipIcon.None);
            UpdateUi();
        }

        void Pull()
        {
            if (CurrentPeerHost == null) return;
            if (sending) GoLocal(true, null);
            string reply = PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "TOGGLE");
            Log("control out: 'TOGGLE' -> " + (reply ?? "no answer"));
            Notify(2000, "Audio", reply == null ? "Peer AudioSwitch isn't answering" : "Asked the peer to toggle sending", ToolTipIcon.None);
        }

        // Sending mutes this machine's output endpoint. Loopback capture is taken before endpoint
        // mute, so the peer still gets full-level audio. App-session mute would silence the capture too.
        void MuteEndpoint(bool mute)
        {
            try
            {
                var en = new MMDeviceEnumerator();
                if (mute)
                {
                    var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Console);
                    if (!dev.AudioEndpointVolume.Mute)
                    {
                        dev.AudioEndpointVolume.Mute = true;
                        mutedDeviceId = dev.ID;
                        File.WriteAllText(MuteFlag, dev.ID);
                    }
                }
                else if (mutedDeviceId != null)
                {
                    en.GetDevice(mutedDeviceId).AudioEndpointVolume.Mute = false;
                    mutedDeviceId = null;
                    File.Delete(MuteFlag);
                }
            }
            catch { }
        }

        void RestoreEndpointAfterCrash()
        {
            try
            {
                if (!File.Exists(MuteFlag)) return;
                new MMDeviceEnumerator().GetDevice(File.ReadAllText(MuteFlag).Trim()).AudioEndpointVolume.Mute = false;
                File.Delete(MuteFlag);
            }
            catch { }
        }

        void Tick()
        {
            // Every 5 s tell the peer our state, so a missed message or a restart can't leave it out of sync.
            if (receiver != null && ++heartbeatTick >= 5)
            {
                heartbeatTick = 0;
                bool s = sending;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    var sw = Stopwatch.StartNew();
                    string reply = PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, s ? "SENDING 1" : "SENDING 0");
                    if (crypto != null && CurrentPeerHost != null) health.Control(reply == null ? -1 : sw.Elapsed.TotalMilliseconds);
                    bool lost = reply == null || (s && !reply.Contains("receiver=connected"));
                    peerState = reply == null ? "unreachable" : (lost ? "not receiving" : "ok");
                    if (s && lost && ++peerMisses >= 3)
                        invoker.BeginInvoke((MethodInvoker)delegate { if (sending) GoLocal(false, "Lost the peer, so your audio plays here again"); });
                    if (!lost) peerMisses = 0;
                });
            }
            // The peer heartbeats every 5 s. If it goes quiet while we play its stream, stop playing it.
            if (receiver != null && receiver.Feed &&
                DateTime.UtcNow.Ticks - Interlocked.Read(ref lastPeerMsgTicks) > TimeSpan.FromSeconds(15).Ticks)
                SetFeed(false, "no word from peer for 15 s");
            if (++senderPollTick >= 10) { senderPollTick = 0; PollSenders(); }
            if (++healthTick >= 60) { healthTick = 0; RollHealth(); }
            ApplyRx();
            UpdateUi();
        }

        int healthTick, senderPollTick;
        long lastTcpResent = -1;

        // Reads both senders' loss counters (sender 1.3.1+) off the UI thread.
        void PollSenders()
        {
            string peerHost = CurrentPeerHost;
            int peerPort = CurrentPeerSenderPort, ownPort = senderPort;
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReadSender(false, "127.0.0.1", ownPort);
                if (peerHost != null) ReadSender(true, peerHost, peerPort);
            });
        }

        void ReadSender(bool isPeer, string host, int port)
        {
            long gaps = -1, drops = -1;
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://" + host + ":" + port + "/audioswitch/info");
                req.Timeout = 2000;
                req.ReadWriteTimeout = 2000;
                using (var resp = req.GetResponse())
                using (var rd = new StreamReader(resp.GetResponseStream()))
                {
                    var info = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(rd.ReadToEnd());
                    if (info.ContainsKey("captureGaps")) gaps = Convert.ToInt64(info["captureGaps"]);
                    if (info.ContainsKey("sendDrops")) drops = Convert.ToInt64(info["sendDrops"]);
                }
            }
            catch { return; }   // unreachable: keep the last known counters
            health.Sender(isPeer, gaps, gaps >= 0 ? drops : -1);
        }
        string HealthCsv { get { return Path.Combine(dir, "health.csv"); } }

        // Once a minute: close the health window and append it to health.csv (capped at 1 MB, then restarted).
        void RollHealth()
        {
            var w = health.Roll();
            long resent = -1;
            try
            {
                long now = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetTcpIPv4Statistics().SegmentsResent;
                if (lastTcpResent >= 0) resent = now - lastTcpResent;
                lastTcpResent = now;
            }
            catch { }
            try
            {
                var f = new FileInfo(HealthCsv);
                if (f.Exists && f.Length > 1024 * 1024) File.Delete(HealthCsv);
                // A file written by a version with other columns is set aside, so each file has one header.
                if (File.Exists(HealthCsv))
                {
                    string first;
                    using (var rd = new StreamReader(HealthCsv)) first = rd.ReadLine();
                    if (first != Health.CsvHeader)
                    {
                        string old = Path.Combine(dir, "health-old-columns.csv");
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(HealthCsv, old);
                        Log("health: health.csv had other columns (older version), moved it to health-old-columns.csv");
                    }
                }
                if (!File.Exists(HealthCsv)) File.WriteAllText(HealthCsv, Health.CsvHeader + Environment.NewLine);
                File.AppendAllText(HealthCsv, Health.CsvRow(w, Mode, resent) + Environment.NewLine);
            }
            catch { }
        }

        // ---- UI and state ----

        string ReceiverStatus { get { return receiver != null ? receiver.Status : configError; } }

        string Mode
        {
            get
            {
                if (sending) return "SENDING";
                return receiver != null && receiver.Feed ? "RECEIVING" : "LOCAL";
            }
        }

        void UpdateUi()
        {
            string mode = Mode;
            ni.Icon = mode == "SENDING" ? sendIcon : mode == "RECEIVING" ? recvIcon : localIcon;
            string t = mode + " | " + hkName + " | peer stream: " + ReceiverStatus;
            ni.Text = t.Length > 63 ? t.Substring(0, 63) : t;
            WriteState();
        }

        void WriteState()
        {
            try
            {
                File.WriteAllText(Path.Combine(dir, "state.txt"),
                    "version=" + AppInfo.Version + " mode=" + Mode + " feed=" + (receiver != null && receiver.Feed ? "1" : "0") +
                    " hotkey=" + hkName + (hk.Registered ? " ok" : hotkeyPaused ? " paused" : " FAILED") + " pull=" + NameOf(HotKeyWindow.PullMod(hkMod), hkVk) +
                    " receiver=[" + ReceiverStatus + "] bytes=" + (receiver != null ? Interlocked.Read(ref receiver.Bytes) : 0) +
                    " peer-control=[" + peerState + "] endpoint-muted=" + (mutedDeviceId != null ? "yes" : "no") +
                    " rx-muted=" + rxMuted.Count +
                    " peer=[" + (CurrentPeerHost ?? "none") + ", " + PeerSource + "]" +
                    " encrypt=" + (encryptAudio ? "on" : "off") + " pairing-code=" + (crypto != null ? "set" : "MISSING") +
                    " health=[" + health.StateText() + "]" +
                    " time=" + DateTime.Now.ToString("s"));
            }
            catch { }
        }

        static string NameOf(uint mod, uint vk)
        {
            string s = "";
            if ((mod & 2) != 0) s += "Ctrl+";
            if ((mod & 1) != 0) s += "Alt+";
            if ((mod & 4) != 0) s += "Shift+";
            if ((mod & 8) != 0) s += "Win+";
            return s + ((Keys)vk).ToString();
        }

        void LoadHotkey()
        {
            try
            {
                if (!File.Exists(CfgPath)) return;
                var parts = File.ReadAllText(CfgPath).Trim().Split(',');
                hkMod = uint.Parse(parts[0]);
                hkVk = uint.Parse(parts[1]);
                hkName = NameOf(hkMod, hkVk);
            }
            catch { }
        }

        // Set hotkey dialog: press the new combination in the box. The current hotkey is paused while the
        // dialog is open, so pressing it here doesn't switch audio.
        void SetHotkeyDialog()
        {
            uint newMod = hkMod, newVk = hkVk;
            hotkeyPaused = true;
            hk.Unregister();
            bool saved = false;
            try
            {
                using (var f = new Form
                {
                    Text = "Set hotkey",
                    FormBorderStyle = FormBorderStyle.FixedDialog,
                    MaximizeBox = false,
                    MinimizeBox = false,
                    StartPosition = FormStartPosition.CenterScreen,
                    AutoSize = true,
                    AutoSizeMode = AutoSizeMode.GrowAndShrink,
                    Padding = new Padding(12),
                    Font = new Font("Segoe UI", 9f),
                    TopMost = true,
                    ShowInTaskbar = true,
                })
                {
                    var layout = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
                    layout.Controls.Add(new Label
                    {
                        Text = "Click the box, then press the key or combination to use.\n" +
                               "It sends this machine's audio to the other machine. Shift plus it pulls the other's audio here.",
                        AutoSize = true,
                    });
                    var box = new TextBox
                    {
                        Width = 260,
                        Font = new Font("Segoe UI", 14f, FontStyle.Bold),
                        ReadOnly = true,
                        BackColor = SystemColors.Window,
                        TextAlign = HorizontalAlignment.Center,
                        Text = NameOf(newMod, newVk),
                        ShortcutsEnabled = false,
                    };
                    var pull = new Label { AutoSize = true, Text = "Pull: " + NameOf(HotKeyWindow.PullMod(newMod), newVk) };
                    var note = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Text = "Keys F13 to F24 (often a remapped key) never clash with other apps." };
                    layout.Controls.AddRange(new Control[] { box, pull, note });

                    box.PreviewKeyDown += delegate(object sender, PreviewKeyDownEventArgs e) { e.IsInputKey = true; };
                    box.KeyDown += delegate(object sender, KeyEventArgs e)
                    {
                        e.Handled = true;
                        e.SuppressKeyPress = true;
                        var k = e.KeyCode;
                        if (k == Keys.ControlKey || k == Keys.ShiftKey || k == Keys.Menu || k == Keys.LWin || k == Keys.RWin) return;
                        newVk = (uint)k;
                        newMod = (uint)((e.Alt ? 1 : 0) | (e.Control ? 2 : 0) | (e.Shift ? 4 : 0));
                        box.Text = NameOf(newMod, newVk);
                        pull.Text = "Pull: " + NameOf(HotKeyWindow.PullMod(newMod), newVk);
                    };

                    var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 8, 0, 0) };
                    var save = new Button { Text = "Save", AutoSize = true };
                    var reset = new Button { Text = "Reset to F13", AutoSize = true };
                    var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
                    reset.Click += delegate
                    {
                        newMod = 0; newVk = (uint)Keys.F13;
                        box.Text = NameOf(newMod, newVk);
                        pull.Text = "Pull: " + NameOf(HotKeyWindow.PullMod(newMod), newVk);
                    };
                    save.Click += delegate
                    {
                        if (!hk.Rebind(newMod, newVk))
                        {
                            hk.Unregister();
                            MessageBox.Show(f, NameOf(newMod, newVk) + " is already used by another program, or Windows reserves it. Pick another key.",
                                "Set hotkey", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }
                        hkMod = newMod; hkVk = newVk; hkName = NameOf(newMod, newVk);
                        try { File.WriteAllText(CfgPath, newMod + "," + newVk); } catch { }
                        Log("hotkey set to " + hkName);
                        saved = true;
                        f.DialogResult = DialogResult.OK;
                    };
                    buttons.Controls.AddRange(new Control[] { save, reset, cancel });
                    layout.Controls.Add(buttons);
                    f.Controls.Add(layout);
                    f.CancelButton = cancel;
                    f.Shown += delegate { box.Focus(); };
                    f.ShowDialog();
                }
            }
            finally
            {
                if (!saved) hk.Rebind(hkMod, hkVk);
                hotkeyPaused = false;
                UpdateUi();
            }
        }

        bool hotkeyPaused;
        static Icon MakeIcon(Color c, string text)
        {
            var bmp = new Bitmap(32, 32);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
                using (var b = new SolidBrush(c)) g.FillEllipse(b, 0, 0, 31, 31);
                using (var f = new Font("Segoe UI", 12, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    var sz = g.MeasureString(text, f);
                    g.DrawString(text, f, Brushes.White, (32 - sz.Width) / 2, (32 - sz.Height) / 2);
                }
            }
            return Icon.FromHandle(bmp.GetHicon());
        }

        void Quit()
        {
            timer.Stop();
            if (sending)
            {
                sending = false;
                MuteEndpoint(false);
                if (CurrentPeerHost != null) PeerLink.Ask(crypto, CurrentPeerHost, CurrentPeerControlPort, "SENDING 0");
            }
            if (receiver != null) { receiver.Feed = false; receiver.Stop(); }
            if (discovery != null) discovery.Stop();
            if (deviceEvents != null) { try { deviceEvents.UnregisterEndpointNotificationCallback(deviceWatcher); } catch { } }
            RestoreOthers("exit");
            if (listener != null) { try { listener.Stop(); } catch { } }
            hk.Dispose();
            ni.Visible = false;
            ExitThread();
        }
    }
}
