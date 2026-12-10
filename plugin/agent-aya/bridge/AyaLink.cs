// Agent aYa bridge, link side: the 1C infobase dials in and long-polls this listener for calls.
// Compiled by aya-bridge.ps1 with Add-Type (C# 5, .NET Framework 4.x): no installation, the source is this file.
//
// Protocol (JSON over HTTP POST, listener on 127.0.0.1 by default):
//   /pair    {code, device, user, infobase, configuration}      -> {linkId, secret}   one-time code, 5 min, 5 tries
//   /poll    signed {waitMs}                                    -> {calls:[{id, tool, args}]}   long poll, <= 25 s
//   /result  signed {id, ok, result | error}                    -> {}
//   /unlink  signed {}                                          -> {}   1C revokes its own link
//   /pass    {passId, seq, tool, args} + X-Aya-Pass             -> the child bridge of a pass of an agent (AyaPass.cs);
//            not a link of 1C: its own signature by the token of the pass, answered by PassHandler (404 without a pass)
// Requests are cut at 4 MiB; the answer to a poll may be larger (a file of the inbox, base64).
// A signed request has the headers X-Aya-Link, X-Aya-Time (unix ms), X-Aya-Nonce (8..64 chars) and
// X-Aya-Sign = hex HMAC-SHA256(secret, time + "\n" + nonce + "\n" + path + "\n" + body). Unsigned, stale (> 60 s) or
// replayed requests get 401 and nothing else. The answer to a signed request is signed back:
// X-Aya-Sign = hex HMAC-SHA256(secret, nonce + "\n" + status + "\n" + body), so 1C runs calls only from this bridge.
// The listener runs only while a link exists or a pairing window is open. Links are kept in a file encrypted with
// Windows DPAPI for the current user.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AgentAYa
{
    public class LinkRecord
    {
        public string LinkId;
        public string Secret;
        public string Device;
        public string User;
        public string Infobase;
        public string Configuration;
        public string Created;
    }

    public class PendingCall
    {
        public string Id;
        public string LinkId;
        public string Tool;
        public Dictionary<string, object> Args;
        public ManualResetEvent Done = new ManualResetEvent(false);
        public bool Ok;
        public object Result;
        public string Error;
    }

    // The route of /pass (the child bridge of a pass of an agent, AyaPass.cs): set by the host of passes of this bridge.
    public delegate string PassRoute(Dictionary<string, string> headers, byte[] body, out int status);

    public class Link
    {
        const int MaxBody = 4 * 1024 * 1024;
        const int PairMaxTries = 5;
        const long SkewMs = 60000;
        const int MaxQueue = 32;
        const int MaxConnections = 32;
        const int AliveSeconds = 40;

        readonly object sync = new object();
        // The cap of the JSON text both ways: a request body is already cut at MaxBody, while the answer to a poll carries
        // a call of inbox_add with a file of up to 3 MiB as base64 (4 MiB) and the rest of the call.
        readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 4 * MaxBody };
        readonly string storePath;
        // Two bridges of one Windows user (two Claude sessions) share the store: a change is made under this mutex on the links
        // as the file has them, and a bridge reads the file again when another one changed it. Null when the mutex cannot be had
        // (another bridge of the user runs elevated and its mutex denies this one, or a handle of another kind holds the name):
        // the bridge works on without it and says so in its state (storeLock).
        readonly Mutex storeMutex;
        readonly string storeLockError;
        DateTime storeStamp = DateTime.MinValue;
        long storeLength = -1;
        readonly List<LinkRecord> links = new List<LinkRecord>();
        readonly Dictionary<string, List<PendingCall>> queues = new Dictionary<string, List<PendingCall>>();
        readonly Dictionary<string, PendingCall> inFlight = new Dictionary<string, PendingCall>();
        readonly Dictionary<string, DateTime> nonces = new Dictionary<string, DateTime>();
        readonly Dictionary<string, DateTime> seen = new Dictionary<string, DateTime>();
        TcpListener listener;
        Timer idleCheck;
        int connections;

        string pairCode;
        DateTime pairExpires;
        int pairTries;
        string lastLinkId;
        long lastLatencyMs = -1;

        string storeError, addressError, listenError;

        public string Address { get; private set; }
        public int Port { get; private set; }
        // The store and the address are lasting faults; a busy port is retried at the next pairing.
        public string Error { get { return storeError ?? addressError ?? listenError; } }
        public int PairTtlSeconds = 300;
        // The host of the passes of agents in this bridge (AyaPass.cs): null - /pass is not found.
        public PassRoute PassHandler;

        public Link(string storePath)
        {
            this.storePath = storePath;
            byte[] name;
            using (SHA256 sha = SHA256.Create()) name = sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(storePath).ToLowerInvariant()));
            try { storeMutex = new Mutex(false, "Local\\AgentAYa.Links." + BitConverter.ToString(name, 0, 8).Replace("-", "")); }
            catch (Exception e)
            {
                storeMutex = null;
                storeLockError = "the lock of the link store is not available, changes go without it: " + e.Message;
            }
            Load();
        }

        // ---- listener: only while a link exists or a pairing window is open ------------------------------------

        public void Start(string address, int port)
        {
            Address = address;
            Port = port;
            if (port <= 0)
            {
                addressError = "no port of " + FirstPort + "-" + (FirstPort + PortCount - 1) + " is free for this Windows user: other users hold them all, or the folder of the ports of users is not writable";
                return;
            }
            IPAddress parsed;
            // 1C links only to a bridge on its own computer (decision 121): a LAN interface or all interfaces would wait for a
            // link 1C refuses, and a listener on the network is a way in.
            if (!IPAddress.TryParse(address, out parsed) || !IPAddress.Loopback.Equals(parsed))
            {
                addressError = "listener address " + address + " refused: the bridge listens on 127.0.0.1 only, the address 1C links to";
                return;
            }
            // Another spelling of the same address (127.1) is 127.0.0.1 from here on: the Host of a request and the address in
            // the ticket of a pass are compared with this one.
            Address = parsed.ToString();
            lock (sync) if (links.Count > 0) Listen();
            idleCheck = new Timer(delegate { Tend(); }, null, 10000, 10000);
        }

        public bool IsListening { get { lock (sync) return listener != null; } }

        // Call under sync.
        void Listen()
        {
            if (listener != null || addressError != null) return;
            listenError = null;
            try
            {
                TcpListener started = new TcpListener(IPAddress.Parse(Address), Port);
                // No second listener of another Windows user on the same port (a terminal server).
                started.ExclusiveAddressUse = true;
                started.Start();
                listener = started;
                Thread accept = new Thread(delegate () { AcceptLoop(started); });
                accept.IsBackground = true;
                accept.Start();
            }
            catch (Exception e)
            {
                listenError = "listener " + Address + ":" + Port + " not started: " + e.Message;
            }
        }

        // Every 10 s: stop listening when there is no link and no pairing window; listen again when links exist but the
        // port was busy at start (a previous bridge had not exited yet).
        public void Tend()
        {
            lock (sync)
            {
                Refresh(false, false);
                bool pairing = pairCode != null && DateTime.UtcNow < pairExpires;
                if (listener == null && links.Count > 0) { Listen(); return; }
                if (listener == null || links.Count > 0 || pairing) return;
                listener.Stop();
                listener = null;
            }
        }

        void AcceptLoop(TcpListener own)
        {
            while (true)
            {
                TcpClient client;
                try { client = own.AcceptTcpClient(); }
                catch { return; }
                if (Interlocked.Increment(ref connections) > MaxConnections)
                {
                    Interlocked.Decrement(ref connections);
                    try { using (client) Write(client.GetStream(), 503, "{\"error\":\"busy\"}", null); } catch { }
                    continue;
                }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Serve(client); }
                    finally { Interlocked.Decrement(ref connections); }
                });
            }
        }

        void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 30000;
                    client.SendTimeout = 30000;
                    NetworkStream stream = client.GetStream();
                    string method, path;
                    Dictionary<string, string> headers;
                    byte[] body;
                    if (!ReadRequest(stream, out method, out path, out headers, out body))
                    {
                        Write(stream, 400, "{\"error\":\"bad request\"}", null);
                        return;
                    }
                    int status;
                    string signature;
                    string answer = Route(method, path, headers, body, out status, out signature);
                    Write(stream, status, answer, signature);
                }
                catch { }
            }
        }

        static bool ReadRequest(NetworkStream stream, out string method, out string path,
            out Dictionary<string, string> headers, out byte[] body)
        {
            method = path = null;
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            body = new byte[0];
            MemoryStream head = new MemoryStream();
            uint last4 = 0;
            while (last4 != 0x0D0A0D0A)
            {
                int b = stream.ReadByte();
                if (b < 0 || head.Length > 16384) return false;
                head.WriteByte((byte)b);
                last4 = (last4 << 8) | (uint)b;
            }
            string[] lines = Encoding.ASCII.GetString(head.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 2) return false;
            method = first[0];
            path = first[1];
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
            }
            int length = 0;
            string value;
            if (headers.TryGetValue("Content-Length", out value) && !int.TryParse(value, out length)) return false;
            if (length < 0 || length > MaxBody) return false;
            body = new byte[length];
            int read = 0;
            while (read < length)
            {
                int n = stream.Read(body, read, length - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        static void Write(NetworkStream stream, int status, string text, string signature)
        {
            byte[] payload = Encoding.UTF8.GetBytes(text);
            string reason = status == 200 ? "OK" : status == 401 ? "Unauthorized" : status == 404 ? "Not Found"
                : status == 503 ? "Busy" : status == 403 ? "Forbidden" : "Error";
            string head = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: application/json; charset=utf-8\r\n"
                + (signature == null ? "" : "X-Aya-Sign: " + signature + "\r\n")
                + "Content-Length: " + payload.Length + "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.ASCII.GetBytes(head);
            stream.Write(h, 0, h.Length);
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }

        string Route(string method, string path, Dictionary<string, string> headers, byte[] body, out int status,
            out string signature)
        {
            status = 200;
            signature = null;
            if (method != "POST") { status = 404; return "{\"error\":\"not found\"}"; }
            // Only 1C on this computer (decision 121): a request of a browser (Origin) or to another name of this host (DNS
            // rebinding) is refused before the pairing and the signature - it cannot spend the tries of a code.
            string host;
            if (headers.ContainsKey("Origin") || !headers.TryGetValue("Host", out host) || (host != Address && host != Address + ":" + Port))
            {
                status = 403;
                return "{\"error\":\"forbidden\"}";
            }
            if (path == "/pass")
            {
                PassRoute pass = PassHandler;
                if (pass == null) { status = 404; return "{\"error\":\"not found\"}"; }
                return pass(headers, body, out status);
            }
            string text = Encoding.UTF8.GetString(body);
            if (path == "/pair") return Pair(text, out status);
            string nonce;
            LinkRecord link = Verify(path, headers, text, out nonce);
            if (link == null) { status = 401; return "{\"error\":\"unauthorized\"}"; }
            lock (sync) { seen[link.LinkId] = DateTime.UtcNow; lastLinkId = link.LinkId; }
            string answer;
            if (path == "/poll") answer = Poll(link, text);
            else if (path == "/result") answer = Result(link, text, out status);
            else if (path == "/unlink") answer = Revoke(link, out status);
            else { status = 404; answer = "{\"error\":\"not found\"}"; }
            signature = Sign(link.Secret, nonce + "\n" + status + "\n" + answer);
            return answer;
        }

        // ---- pairing --------------------------------------------------------------------------------------------

        public string StartPairing()
        {
            byte[] random = new byte[4];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
            string code = (BitConverter.ToUInt32(random, 0) % 1000000).ToString("D6");
            lock (sync)
            {
                pairCode = code;
                pairExpires = DateTime.UtcNow.AddSeconds(PairTtlSeconds);
                pairTries = 0;
                Listen();
            }
            return code;
        }

        // ---- the port of a Windows user (a terminal server: one bridge a user, each on its own port) ------------------------------

        public const int FirstPort = 47390, PortCount = 100;

        // What aya_status says of the port OwnPort chose: null when nothing is wrong with it.
        public static string PortNote { get; private set; }

        // The port of the user, chosen once and never moved later (the two windows of one user share it, the links of 1C are
        // paired on it), in this order: the port kept in File; the port this user (Self, the SID) holds in Reserved; the first
        // port of the range when the user has links already (they were paired on 47390 before the ports of users); else the first
        // port of the range nobody listens on now. A port is held by a claim in Reserved - the file <port>.txt with the SID, made
        // only when no such file is there, so two users who start at once never hold one port, and the same user in two windows
        // gets the same one. 0 - no port of the range can be held: the bridge does not listen.
        public static int OwnPort(string file, string reserved, string self, int first, int count, bool hasLinks)
        {
            PortNote = null;
            int kept = ReadNumber(file);
            if (kept >= first && kept < first + count)
            {
                // The kept port is never moved (its links are paired on it), but a claim of another user on it is said in
                // aya_status: two bridges would wait on one port.
                if (!Claim(reserved, kept, self))
                    PortNote = "the port " + kept.ToString(CultureInfo.InvariantCulture) + " kept for this Windows user is claimed by another " +
                        "user of this computer (or its claim cannot be read): two bridges may wait on one port - close Claude, remove link-port.txt of this user and pair the " +
                        "bases again";
                return kept;
            }
            for (int port = first; port < first + count; port++)
                if (Holder(reserved, port) == self) return Keep(file, port);
            if (hasLinks && Claim(reserved, first, self)) return Keep(file, first);
            for (int port = first; port < first + count; port++)
            {
                if (Holder(reserved, port) != null || !Free(port)) continue;
                if (Claim(reserved, port, self)) return Keep(file, port);
            }
            return 0;
        }

        // Whether Self holds the port: a claim made now, or one made before by Self.
        static bool Claim(string reserved, int port, string self)
        {
            string path = Path.Combine(reserved, port.ToString(CultureInfo.InvariantCulture) + ".txt");
            try
            {
                Directory.CreateDirectory(reserved);
                using (FileStream claim = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    byte[] text = Encoding.UTF8.GetBytes(self);
                    claim.Write(text, 0, text.Length);
                }
                return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return Holder(reserved, port) == self;
        }

        // The SID that holds the port, null when nobody does. A claim is made and then written: an empty file is read again for a
        // moment (another window of the user writing it now), and stays a claim of somebody unknown, never a free port.
        static string Holder(string reserved, int port)
        {
            string path = Path.Combine(reserved, port.ToString(CultureInfo.InvariantCulture) + ".txt");
            for (int read = 0; read < 3; read++)
            {
                try
                {
                    if (!File.Exists(path)) return null;
                    string sid = File.ReadAllText(path).Trim();
                    if (sid.Length > 0) return sid;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { return "?"; }
                Thread.Sleep(50);
            }
            return "?";
        }

        static bool Free(int port)
        {
            TcpListener probe = new TcpListener(IPAddress.Loopback, port);
            probe.ExclusiveAddressUse = true;
            try { probe.Start(); probe.Stop(); return true; }
            catch (SocketException) { return false; }
        }

        static int ReadNumber(string file)
        {
            int port;
            try
            {
                if (File.Exists(file) && int.TryParse(File.ReadAllText(file).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port))
                    return port;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return 0;
        }

        static int Keep(string file, int port)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, port.ToString(CultureInfo.InvariantCulture));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return port;
        }

        public bool IsPairingOpen()
        {
            lock (sync) return pairCode != null && DateTime.UtcNow < pairExpires;
        }

        string Pair(string text, out int status)
        {
            status = 200;
            Dictionary<string, object> request = Parse(text);
            string code = Str(request, "code");
            lock (sync)
            {
                if (pairCode == null || DateTime.UtcNow >= pairExpires)
                {
                    pairCode = null;
                    status = 401;
                    return "{\"error\":\"no pairing window: ask Claude for a new code\"}";
                }
                if (!FixedEquals(code ?? "", pairCode))
                {
                    pairTries++;
                    if (pairTries >= PairMaxTries) pairCode = null;
                    status = 401;
                    return "{\"error\":\"wrong code\"}";
                }
                pairCode = null;
            }
            byte[] secret = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(secret);
            LinkRecord link = new LinkRecord
            {
                LinkId = Guid.NewGuid().ToString(),
                Secret = Convert.ToBase64String(secret),
                Device = Str(request, "device"),
                User = Str(request, "user"),
                Infobase = Str(request, "infobase"),
                Configuration = Str(request, "configuration"),
                Created = DateTime.UtcNow.ToString("o")
            };
            try
            {
                Change(delegate
                {
                    // One active link per user and base: a new pairing replaces the previous one.
                    List<LinkRecord> replaced = links.FindAll(delegate (LinkRecord one)
                    {
                        return one.User == link.User && one.Infobase == link.Infobase;
                    });
                    foreach (LinkRecord one in replaced) Forget(one.LinkId);
                    links.Add(link);
                });
            }
            catch (Exception e)
            {
                status = 503;
                return json.Serialize(new Dictionary<string, object> { { "error", "the link is not kept: " + e.Message } });
            }
            Dictionary<string, object> answer = new Dictionary<string, object>();
            answer["linkId"] = link.LinkId;
            answer["secret"] = link.Secret;
            return json.Serialize(answer);
        }

        // Claude's side: forget every link.
        public bool Unlink()
        {
            bool had = false;
            Change(delegate
            {
                had = links.Count > 0;
                foreach (LinkRecord one in links.ToArray()) Forget(one.LinkId);
            });
            // A store that could not be read at the start is written anew now (empty): the bridge pairs again.
            lock (sync) storeError = null;
            return had;
        }

        // The connection strings of the bases linked here (the installer finds its base by them).
        public string[] Infobases()
        {
            lock (sync)
            {
                List<string> found = new List<string>();
                foreach (LinkRecord one in links) if (one.Infobase != null && !found.Contains(one.Infobase)) found.Add(one.Infobase);
                return found.ToArray();
            }
        }

        // Claude's side after Agent aYa was removed from a base: forget every link of that base; returns how many.
        public int ForgetInfobase(string infobase)
        {
            int count = 0;
            Change(delegate
            {
                List<LinkRecord> gone = links.FindAll(delegate (LinkRecord one) { return one.Infobase == infobase; });
                foreach (LinkRecord one in gone) Forget(one.LinkId);
                count = gone.Count;
            });
            return count;
        }

        // 1C's side: the link revokes itself (signed /unlink).
        string Revoke(LinkRecord link, out int status)
        {
            status = 200;
            try { Change(delegate { Forget(link.LinkId); }); }
            catch (Exception e)
            {
                // Not revoked in the store (unreadable): not 200, so that 1C does not tell the person the link is gone in Claude
                // too. This bridge stops serving it all the same; it stays in the file until a change reads the file.
                lock (sync) Forget(link.LinkId);
                status = 503;
                return json.Serialize(new Dictionary<string, object> { { "error", "the link is not revoked in the store: " + e.Message } });
            }
            return "{}";
        }

        // Call under sync: the link, its queue, its calls in flight and its last poll go away together.
        void Forget(string linkId)
        {
            links.RemoveAll(delegate (LinkRecord one) { return one.LinkId == linkId; });
            List<PendingCall> waiting;
            if (queues.TryGetValue(linkId, out waiting))
            {
                foreach (PendingCall call in waiting) Fail(call, "the link was removed");
                queues.Remove(linkId);
            }
            foreach (PendingCall call in new List<PendingCall>(inFlight.Values))
                if (call.LinkId == linkId) { inFlight.Remove(call.Id); Fail(call, "the link was removed"); }
            seen.Remove(linkId);
            if (lastLinkId == linkId) lastLinkId = null;
        }

        static void Fail(PendingCall call, string error)
        {
            call.Ok = false;
            call.Error = error;
            call.Done.Set();
        }

        // ---- signed requests ------------------------------------------------------------------------------------

        LinkRecord Verify(string path, Dictionary<string, string> headers, string body, out string nonce)
        {
            string linkId, time, sign;
            nonce = null;
            if (!headers.TryGetValue("X-Aya-Link", out linkId) || !headers.TryGetValue("X-Aya-Time", out time)
                || !headers.TryGetValue("X-Aya-Nonce", out nonce) || !headers.TryGetValue("X-Aya-Sign", out sign))
                return null;
            long ms;
            if (!long.TryParse(time, out ms)) return null;
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            if (Math.Abs(now - ms) > SkewMs || nonce.Length < 8 || nonce.Length > 64) return null;
            LinkRecord link;
            lock (sync)
            {
                // The file as another bridge left it (one look at its time and length): a link paired there is known, one removed
                // there is refused at once, not only at the next Tend.
                Refresh(false, false);
                link = links.Find(delegate (LinkRecord one) { return one.LinkId == linkId; });
            }
            if (link == null) return null;
            string expected = Sign(link.Secret, time + "\n" + nonce + "\n" + path + "\n" + body);
            if (!FixedEquals(expected, sign.ToLowerInvariant())) return null;
            lock (sync)
            {
                DateTime cut = DateTime.UtcNow.AddMilliseconds(-2 * SkewMs);
                List<string> old = new List<string>();
                foreach (KeyValuePair<string, DateTime> one in nonces) if (one.Value < cut) old.Add(one.Key);
                foreach (string key in old) nonces.Remove(key);
                string key2 = linkId + "/" + nonce;
                if (nonces.ContainsKey(key2)) return null;
                nonces[key2] = DateTime.UtcNow;
            }
            return link;
        }

        public static string Sign(string secretBase64, string message)
        {
            using (HMACSHA256 hmac = new HMACSHA256(Convert.FromBase64String(secretBase64)))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) hex.Append(b.ToString("x2"));
                return hex.ToString();
            }
        }

        static bool FixedEquals(string a, string b)
        {
            if (a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        // ---- calls: each link has its own queue ----------------------------------------------------------------

        string Poll(LinkRecord link, string text)
        {
            Dictionary<string, object> request = Parse(text);
            int waitMs = 25000;
            object value;
            long asked;
            if (request.TryGetValue("waitMs", out value) && value != null
                && long.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out asked))
                waitMs = (int)Math.Max(0, Math.Min(25000, asked));
            DateTime until = DateTime.UtcNow.AddMilliseconds(waitMs);
            List<object> calls = new List<object>();
            lock (sync)
            {
                while (true)
                {
                    List<PendingCall> waiting;
                    if (queues.TryGetValue(link.LinkId, out waiting) && waiting.Count > 0)
                    {
                        foreach (PendingCall call in waiting)
                        {
                            inFlight[call.Id] = call;
                            Dictionary<string, object> item = new Dictionary<string, object>();
                            item["id"] = call.Id;
                            item["tool"] = call.Tool;
                            item["args"] = call.Args ?? new Dictionary<string, object>();
                            calls.Add(item);
                        }
                        waiting.Clear();
                        break;
                    }
                    TimeSpan left = until - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !links.Exists(delegate (LinkRecord one) { return one.LinkId == link.LinkId; }))
                        break;
                    Monitor.Wait(sync, left);
                }
            }
            Dictionary<string, object> answer = new Dictionary<string, object>();
            answer["calls"] = calls;
            return json.Serialize(answer);
        }

        string Result(LinkRecord link, string text, out int status)
        {
            status = 200;
            Dictionary<string, object> request = Parse(text);
            string id = Str(request, "id");
            PendingCall call;
            lock (sync)
            {
                // A result counts only from the link that took the call.
                if (id == null || !inFlight.TryGetValue(id, out call) || call.LinkId != link.LinkId)
                {
                    status = 404;
                    return "{\"error\":\"unknown call\"}";
                }
                inFlight.Remove(id);
            }
            object ok;
            call.Ok = request.TryGetValue("ok", out ok) && Convert.ToBoolean(ok);
            object result;
            if (request.TryGetValue("result", out result)) call.Result = result;
            call.Error = Str(request, "error");
            call.Done.Set();
            return "{}";
        }

        // Called from the MCP side: queue a call for the link seen last and wait for its result.
        public PendingCall Call(string tool, Dictionary<string, object> args, int timeoutMs)
        {
            return CallLink(tool, args, timeoutMs, null);
        }

        // The same for one link only (linkId from State()), refused when that link does not poll: the calls of one run
        // that belongs to a base never reach another base. A null linkId means the link seen last.
        public PendingCall CallLink(string tool, Dictionary<string, object> args, int timeoutMs, string linkId)
        {
            PendingCall call = new PendingCall { Id = Guid.NewGuid().ToString(), Tool = tool, Args = args };
            DateTime started = DateTime.UtcNow;
            lock (sync)
            {
                // A link removed in another window since the last look is not chosen (one stat when the file did not change).
                Refresh(false, false);
                string target = linkId == null ? AliveLink() : IsAlive(linkId) ? linkId : null;
                if (target == null) { Fail(call, linkId == null ? "1C is not connected" : "1C is not connected on this link"); return call; }
                List<PendingCall> waiting;
                if (!queues.TryGetValue(target, out waiting)) queues[target] = waiting = new List<PendingCall>();
                if (waiting.Count >= MaxQueue) { Fail(call, "too many calls are waiting for 1C"); return call; }
                call.LinkId = target;
                waiting.Add(call);
                Monitor.PulseAll(sync);
            }
            if (!call.Done.WaitOne(timeoutMs))
            {
                bool queued = false;
                lock (sync)
                {
                    // A late call is dropped wherever it is: 1C must not run it when it comes back.
                    List<PendingCall> waiting;
                    if (queues.TryGetValue(call.LinkId, out waiting)) queued = waiting.Remove(call);
                    inFlight.Remove(call.Id);
                }
                call.Ok = false;
                // A call 1C has taken runs on there: what it writes stays, though its answer is no longer awaited.
                call.Error = "1C did not answer within " + (timeoutMs / 1000) + " s" + (queued
                    ? ": the call was not handed to 1C, nothing is done"
                    : ": 1C took the call and may still finish it - what it writes stays; look at the state in 1C before calling again");
            }
            else if (call.Ok || call.Error == null)
            {
                lock (sync) lastLatencyMs = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            }
            return call;
        }

        // Call under sync: the link that polled last, if it polled within AliveSeconds.
        string AliveLink()
        {
            DateTime last;
            if (lastLinkId == null || !seen.TryGetValue(lastLinkId, out last)) return null;
            if (last <= DateTime.UtcNow.AddSeconds(-AliveSeconds)) return null;
            return links.Exists(delegate (LinkRecord one) { return one.LinkId == lastLinkId; }) ? lastLinkId : null;
        }

        // Call under sync: whether this link exists and polled within AliveSeconds.
        bool IsAlive(string linkId)
        {
            DateTime last;
            if (!seen.TryGetValue(linkId, out last) || last <= DateTime.UtcNow.AddSeconds(-AliveSeconds)) return false;
            return links.Exists(delegate (LinkRecord one) { return one.LinkId == linkId; });
        }

        // The base and the user of a link (null when there is no such link): the first line of a confirmation window and the
        // refusal of a session bound to a base that does not poll (decision 125).
        public string[] DescribeLink(string linkId)
        {
            lock (sync)
            {
                LinkRecord link = links.Find(delegate (LinkRecord one) { return one.LinkId == linkId; });
                return link == null ? null : new string[] { link.Infobase, link.User };
            }
        }

        // The ids of the links there are now: a pairing of a session binds it to the link it made (decision 125).
        public string[] LinkIds()
        {
            lock (sync) return links.ConvertAll(delegate (LinkRecord one) { return one.LinkId; }).ToArray();
        }

        // The ids of the links paired up to this moment (UTC): a session that was silent past its pairing window binds only a link
        // paired within it, never one another Claude window paired later (the bridges share links.dat, decision 131).
        public string[] LinkIdsBefore(DateTime until)
        {
            lock (sync)
            {
                List<string> ids = new List<string>();
                foreach (LinkRecord one in links)
                {
                    DateTime created;
                    if (DateTime.TryParse(one.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out created)
                        && created.ToUniversalTime() <= until)
                        ids.Add(one.LinkId);
                }
                return ids.ToArray();
            }
        }

        // Whether this link exists and polled within AliveSeconds: the inbox of a bound session (decision 125).
        public bool LinkAlive(string linkId)
        {
            lock (sync) return IsAlive(linkId);
        }

        // ---- state for aya_status -------------------------------------------------------------------------------

        public Dictionary<string, object> State()
        {
            Dictionary<string, object> state = new Dictionary<string, object>();
            lock (sync)
            {
                string alive = AliveLink();
                LinkRecord link = links.Find(delegate (LinkRecord one) { return one.LinkId == (alive ?? lastLinkId); });
                if (link == null && links.Count > 0) link = links[links.Count - 1];
                string status = Error != null ? "error" : alive != null ? "connected"
                    : (pairCode != null && DateTime.UtcNow < pairExpires) ? "waiting"
                    : links.Count > 0 ? "paired_offline" : "not_paired";
                DateTime last;
                bool known = link != null && seen.TryGetValue(link.LinkId, out last);
                state["state"] = status;
                // The id of the link described here (not its secret): a run bound to this base calls it by CallLink.
                state["linkId"] = link == null ? null : link.LinkId;
                state["infobase"] = link == null ? null : link.Infobase;
                state["configuration"] = link == null ? null : link.Configuration;
                state["user"] = link == null ? null : link.User;
                state["device"] = link == null ? null : link.Device;
                state["lastSeen"] = known ? seen[link.LinkId].ToString("o") : null;
                state["latencyMs"] = lastLatencyMs < 0 ? (object)null : lastLatencyMs;
                state["address"] = Address + ":" + Port;
                state["links"] = links.Count;
                state["listening"] = listener != null;
                if (Error != null) state["error"] = Error;
                if (storeLockError != null) state["storeLock"] = storeLockError;
            }
            return state;
        }

        // ---- storage (DPAPI, current user) ----------------------------------------------------------------------

        // At start another bridge may be replacing the file: a missing or busy file is tried again; only a file that cannot be
        // decrypted or parsed is a lasting fault.
        void Load()
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    FileInfo info = new FileInfo(storePath);
                    if (!info.Exists && attempt > 3) return;
                    if (!info.Exists) { Thread.Sleep(50); continue; }
                    links.AddRange(ReadStore());
                    storeStamp = info.LastWriteTimeUtc;
                    storeLength = info.Length;
                    return;
                }
                catch (IOException e)
                {
                    if (attempt < 5) { Thread.Sleep(50); continue; }
                    storeError = "link store not readable: " + e.Message;
                    return;
                }
                catch (Exception e)
                {
                    storeError = "link store not readable: " + e.Message;
                    return;
                }
            }
        }

        LinkRecord[] ReadStore()
        {
            byte[] raw;
            // Shared for delete: the other bridge replaces the file while this one reads it.
            using (FileStream file = new FileStream(storePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                raw = new byte[file.Length];
                int read = 0;
                while (read < raw.Length)
                {
                    int got = file.Read(raw, read, raw.Length - read);
                    if (got <= 0) throw new IOException("the link store ended early");
                    read += got;
                }
            }
            byte[] plain = ProtectedData.Unprotect(raw, null, DataProtectionScope.CurrentUser);
            return json.Deserialize<LinkRecord[]>(Encoding.UTF8.GetString(plain)) ?? new LinkRecord[0];
        }

        // A change of the links: under the mutex of the store, on the links as the file has them now, written back at once.
        // Without the mutex (not had in 5 s - another bridge hangs - or not available at all) the change goes on the file as
        // read then. A file that cannot be read refuses the change: a list written back from memory could bring back links
        // removed elsewhere.
        void Change(Action apply)
        {
            bool owned = false;
            if (storeMutex != null)
            {
                try { owned = storeMutex.WaitOne(5000); }
                catch (AbandonedMutexException) { owned = true; }
            }
            try
            {
                lock (sync)
                {
                    Refresh(true, owned);
                    apply();
                    Save();
                }
            }
            finally
            {
                if (owned) storeMutex.ReleaseMutex();
            }
        }

        // Call under sync: takes the links of the file when it changed since this bridge read or wrote it (always, by force,
        // before a change): links gone from the file are forgotten with their calls, new ones are added. A look (not forced)
        // leaves the links as they are when the file is missing, being replaced or unreadable: the file of another bridge is
        // missing for milliseconds while it replaces it. Only a change under the mutex (locked) takes a missing file for no
        // links (someone removed links.dat); a forced read that fails is tried again and then refuses the change.
        void Refresh(bool force, bool locked)
        {
            if (storeError != null) return;
            FileInfo info = new FileInfo(storePath);
            if (!info.Exists && force && !locked && storeLength >= 0)
            {
                // Without the mutex a missing file is most likely another bridge replacing it (milliseconds): looked at again
                // before a change goes on the links in memory.
                for (int look = 0; look < 3 && !info.Exists; look++) { Thread.Sleep(50); info.Refresh(); }
            }
            if (!info.Exists)
            {
                if (!locked || storeLength < 0) return;
                foreach (LinkRecord one in links.ToArray()) Forget(one.LinkId);
                storeStamp = DateTime.MinValue;
                storeLength = -1;
                return;
            }
            if (!force && info.LastWriteTimeUtc == storeStamp && info.Length == storeLength) return;
            LinkRecord[] stored = null;
            for (int attempt = 1; stored == null; attempt++)
            {
                try { stored = ReadStore(); }
                catch (Exception e)
                {
                    if (!force) return;
                    if (attempt >= 3) throw new IOException("the link store is not readable, the change is not made: " + e.Message, e);
                    Thread.Sleep(50);
                    info.Refresh();
                }
            }
            Dictionary<string, bool> kept = new Dictionary<string, bool>();
            foreach (LinkRecord one in stored) kept[one.LinkId] = true;
            foreach (LinkRecord one in links.ToArray()) if (!kept.ContainsKey(one.LinkId)) Forget(one.LinkId);
            foreach (LinkRecord one in stored)
                if (!links.Exists(delegate (LinkRecord have) { return have.LinkId == one.LinkId; })) links.Add(one);
            storeStamp = info.LastWriteTimeUtc;
            storeLength = info.Length;
        }

        // The file is replaced whole, so that another bridge never reads half of it.
        void Save()
        {
            string dir = Path.GetDirectoryName(storePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] plain = Encoding.UTF8.GetBytes(json.Serialize(links.ToArray()));
            byte[] sealed_ = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            // One name beside the store: a leftover of a crash is written over by the next change.
            string next = storePath + ".new";
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    File.WriteAllBytes(next, sealed_);
                    if (File.Exists(storePath)) File.Replace(next, storePath, null);
                    else File.Move(next, storePath);
                    break;
                }
                catch (IOException)
                {
                    // A reader or a writer without the mutex at this very moment: a short pause, five tries.
                    if (attempt >= 5) throw;
                    Thread.Sleep(50);
                }
            }
            FileInfo info = new FileInfo(storePath);
            storeStamp = info.LastWriteTimeUtc;
            storeLength = info.Length;
        }

        // ---- helpers --------------------------------------------------------------------------------------------

        Dictionary<string, object> Parse(string text)
        {
            try
            {
                Dictionary<string, object> parsed = json.Deserialize<Dictionary<string, object>>(text);
                return parsed ?? new Dictionary<string, object>();
            }
            catch { return new Dictionary<string, object>(); }
        }

        static string Str(Dictionary<string, object> map, string key)
        {
            object value;
            return map.TryGetValue(key, out value) && value != null ? Convert.ToString(value) : null;
        }

        public string Serialize(object value) { return json.Serialize(value); }
        public Dictionary<string, object> ParseObject(string text) { return Parse(text); }

        // One answer of a tool never floods the context of the model (decision 132). A JSON object longer than cap characters is
        // sent compact first; still longer, it stays a JSON object and loses, in this order until it fits: the work items of
        // every agent of aya_agents (the same number for each); its main list (rows, items, findings, files, organizations,
        // results, else the heaviest list; when not even one element fits, the first stays with its nested lists cut, then its
        // texts shortened); the nested lists, heaviest first; the texts below the top level, all to one length; the texts of the
        // top level; last the lists that explain the rest (columns, notes, warnings, checks, questions, kinds): their nested
        // lists, their texts, then their own ends. Never cut: numbers and flags, what the bridge adds for the model (next,
        // howToAnswer, tellPerson, confirm, the injections of decision 137), references (a «Тип.Имя:uuid» text under any key) and
        // the ids of a write (ref, draftId, written, receiptId), an element of the results of aya_confirm or of the agents of
        // aya_agents. «truncated» stands first and says what was cut. Only a text that is no JSON object, or an object that
        // cannot fit even so, is cut as text with the note at its start. What the engine of 1C found itself (injection1C, and the
        // bridge's own names in an answer of 1C, kept as injectionSuspected1C and injectionNote1C, injectionUnchecked1C) is kept
        // as the bridge's findings are.
        static readonly string[] KeptKeys = { "next", "howToAnswer", "tellPerson", "confirm", "ref", "draftId", "draftIds", "written", "receiptId", "truncated", "injectionSuspected", "injectionNote", "injectionUnchecked", "injection1C", "injectionSuspected1C", "injectionNote1C", "injectionUnchecked1C" };
        static readonly string[] MainLists = { "rows", "items", "findings", "files", "organizations", "results" };
        static readonly string[] WholeLists = { "columns", "notes", "warnings", "checks", "questions", "kinds" };
        const int ShortString = 40;
        // The rounds of nested lists are bounded in count and time, each stage on its own: the reading of the bridge waits.
        const int MostRounds = 500;
        const int MostMilliseconds = 2000;

        public string Capped(string text, int cap) { return Capped(text, cap, null); }

        public string Capped(string text, int cap, string tool)
        {
            if (text == null || text.Length <= cap) return text;
            Dictionary<string, object> parsed = null;
            try { parsed = json.Deserialize<Dictionary<string, object>>(text); } catch { }
            if (parsed != null)
            {
                string compact = json.Serialize(parsed);
                if (compact.Length <= cap) return compact;
                string fitting = null;
                try { fitting = new Cut(this, parsed, cap, tool).Run(); } catch { }
                if (fitting != null) return fitting;
            }
            string note = "[обрезано: " + cap + " из " + text.Length + " знаков, "
                + (tool == "aya_confirm" ? "посмотрите квитанции в 1С" : "уточните запрос") + "]\n";
            return note + text.Substring(0, Math.Max(0, cap - note.Length));
        }

        sealed class Cut
        {
            readonly Link owner;
            readonly Dictionary<string, object> answer;
            readonly int cap;
            readonly bool confirm;
            readonly bool agents;
            // What was cut: the path of a list -> kept, of all, times (a path met again in other elements adds up).
            readonly List<string> order = new List<string>();
            readonly Dictionary<string, int[]> lists = new Dictionary<string, int[]>();
            readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            int shortened;

            public Cut(Link owner, Dictionary<string, object> answer, int cap, string tool)
            {
                this.owner = owner;
                this.answer = answer;
                this.cap = cap;
                confirm = tool == "aya_confirm";
                agents = tool == "aya_agents";
            }

            public string Run()
            {
                string fitting = agents ? CutAgentsWork() : CutMainList();
                if (fitting != null) return fitting;
                // The stages: what is not protected (nested lists, then its texts), the texts of the top level, then the
                // protected lists (their nested lists, their texts, their ends).
                fitting = CutLists(false);
                if (fitting != null) return fitting;
                fitting = Clip(Texts(Scope.Below));
                if (fitting != null) return fitting;
                fitting = Clip(Texts(Scope.Top));
                if (fitting != null) return fitting;
                fitting = CutLists(true);
                if (fitting != null) return fitting;
                fitting = Clip(Texts(Scope.Protected));
                if (fitting != null) return fitting;
                foreach (string key in WholeLists)
                {
                    System.Collections.IList list = answer.ContainsKey(key) ? answer[key] as System.Collections.IList : null;
                    if (list == null || list.Count == 0) continue;
                    fitting = CutList(new Part { Holder = answer, Key = key, Index = -1, Path = key, List = list });
                    if (fitting != null) return fitting;
                }
                return null;
            }

            void Said(string path, int kept, int of)
            {
                int[] known;
                if (!lists.TryGetValue(path, out known)) { lists[path] = new[] { kept, of, 1 }; order.Add(path); return; }
                known[0] += kept;
                known[1] += of;
                known[2]++;
            }

            string Render(string path, int kept, int of)
            {
                List<string> said = new List<string>();
                bool extraMet = false;
                foreach (string one in order)
                {
                    int[] known = lists[one];
                    int k = known[0], n = known[1], times = known[2];
                    if (one == path) { k += kept; n += of; times++; extraMet = true; }
                    said.Add(k + " из " + n + " (" + one + (times > 1 ? ", в " + times + " местах" : "") + ")");
                }
                if (path != null && !extraMet) said.Add(kept + " из " + of + " (" + path + ")");
                if (shortened > 0) said.Add("текстов укорочено: " + shortened);
                if (said.Count > 5) { int more = said.Count - 4; said = said.GetRange(0, 4); said.Add("и ещё " + more); }
                Dictionary<string, object> shown = new Dictionary<string, object>();
                shown["truncated"] = "обрезано: " + string.Join("; ", said.ToArray()) + " - ответ длиннее " + cap + " знаков, "
                    + (confirm ? "посмотрите квитанции в 1С" : "уточните запрос");
                foreach (KeyValuePair<string, object> pair in answer) if (pair.Key != "truncated") shown[pair.Key] = pair.Value;
                if (Weigh(shown) > cap) return null;
                string candidate = owner.json.Serialize(shown);
                return candidate.Length <= cap ? candidate : null;
            }

            string Render() { return Render(null, 0, 0); }

            // aya_agents: the work items of every agent, the same number for each; the board reads «open» whole and says
            // how many it read (the agents themselves are never dropped).
            string CutAgentsWork()
            {
                System.Collections.IList all = answer.ContainsKey("agents") ? answer["agents"] as System.Collections.IList : null;
                if (all == null) return null;
                List<KeyValuePair<Dictionary<string, object>, object[]>> works = new List<KeyValuePair<Dictionary<string, object>, object[]>>();
                int most = 0;
                foreach (object one in all)
                {
                    Dictionary<string, object> agent = one as Dictionary<string, object>;
                    System.Collections.IList work = agent != null && agent.ContainsKey("work") ? agent["work"] as System.Collections.IList : null;
                    if (work == null) continue;
                    object[] items = new object[work.Count];
                    work.CopyTo(items, 0);
                    works.Add(new KeyValuePair<Dictionary<string, object>, object[]>(agent, items));
                    most = Math.Max(most, items.Length);
                }
                if (most == 0) return null;
                int low = 0, high = most - 1;
                string fitting = null;
                while (low <= high)
                {
                    int middle = (low + high + 1) / 2;
                    foreach (KeyValuePair<Dictionary<string, object>, object[]> pair in works) pair.Key["work"] = Head(pair.Value, middle);
                    string candidate = Render("agents.work, на агента", middle, most);
                    if (candidate != null) { fitting = candidate; low = middle + 1; }
                    else high = middle - 1;
                }
                if (fitting != null) return fitting;
                foreach (KeyValuePair<Dictionary<string, object>, object[]> pair in works) pair.Key["work"] = Head(pair.Value, 0);
                Said("agents.work, на агента", 0, most);
                return null;
            }

            // The main list: the first of MainLists the answer has, else its heaviest list. When not even one element fits,
            // the first one stays and its texts are shortened to one length; when even that does not fit, the list is
            // kept whole for the stages below.
            string CutMainList()
            {
                string chosen = null;
                foreach (string key in MainLists)
                    if (answer.ContainsKey(key) && answer[key] is System.Collections.IList && Cuttable(key, true) && !IsWhole(key)) { chosen = key; break; }
                if (chosen == null)
                {
                    int heaviest = -1;
                    foreach (KeyValuePair<string, object> pair in answer)
                    {
                        if (!(pair.Value is System.Collections.IList) || !Cuttable(pair.Key, true) || IsWhole(pair.Key)) continue;
                        int weight = Weigh(pair.Value);
                        if (weight > heaviest) { heaviest = weight; chosen = pair.Key; }
                    }
                }
                if (chosen == null) return null;
                System.Collections.IList list = (System.Collections.IList)answer[chosen];
                if (list.Count == 0) return null;
                object[] items = new object[list.Count];
                list.CopyTo(items, 0);
                int low = 1, high = items.Length - 1;
                string fitting = null;
                while (low <= high)
                {
                    int middle = (low + high + 1) / 2;
                    answer[chosen] = Head(items, middle);
                    string candidate = Render(chosen, middle, items.Length);
                    if (candidate != null) { fitting = candidate; low = middle + 1; }
                    else high = middle - 1;
                }
                if (fitting != null) return fitting;
                // The first element alone, a copy of it: its nested lists lose their ends first (heaviest first), then
                // its texts are shortened.
                System.Collections.ArrayList first = Head(items, 1);
                Dictionary<string, object> element = items[0] as Dictionary<string, object>;
                if (element != null) first[0] = owner.json.Deserialize<Dictionary<string, object>>(owner.json.Serialize(element));
                answer[chosen] = first;
                if (items.Length > 1) Said(chosen, 1, items.Length);
                int before = shortened;
                if (element != null)
                {
                    fitting = CutInside(first, chosen);
                    if (fitting != null) return fitting;
                }
                List<Part> texts = new List<Part>();
                Collect(first, chosen, texts);
                fitting = Clip(texts);
                if (fitting != null) return fitting;
                // An element without a copy (an array, a row of aya_query) was shortened in the list itself: its texts go back.
                if (element == null) Restore(texts);
                // Even one element without its nested lists and with short texts is too long: the list stays whole
                // for the stages below (this is the first stage: nothing else was said).
                lists.Clear();
                order.Clear();
                answer[chosen] = list;
                shortened = before;
                return null;
            }

            // The nested lists of the one element kept, heaviest first, each cut to what fits or to none.
            string CutInside(System.Collections.IList first, string path)
            {
                long start = clock.ElapsedMilliseconds;
                for (int round = 0; round < MostRounds && clock.ElapsedMilliseconds - start < MostMilliseconds; round++)
                {
                    Part best = Heaviest(first, null, 0, path, first[0], false, null);
                    if (best == null) return null;
                    string fitting = CutList(best);
                    if (fitting != null) return fitting;
                }
                return null;
            }

            bool Cuttable(string key, bool top)
            {
                if (Array.IndexOf(KeptKeys, key) >= 0) return false;
                return !(top && Array.IndexOf(WholeLists, key) >= 0);
            }

            bool IsWhole(string key) { return (confirm && key == "results") || (agents && key == "agents"); }

            sealed class Part
            {
                public object Holder;
                public string Key;
                public int Index;
                public string Path;
                public System.Collections.IList List;
                public string Text;
                public int Weight;
            }

            enum Scope { Below, Top, Protected }

            // The nested lists, heaviest first, each cut to what fits or to none; protected: those inside the protected lists.
            string CutLists(bool inProtected)
            {
                long start = clock.ElapsedMilliseconds;
                for (int round = 0; round < MostRounds && clock.ElapsedMilliseconds - start < MostMilliseconds; round++)
                {
                    Part best = null;
                    foreach (KeyValuePair<string, object> pair in answer)
                    {
                        if (Array.IndexOf(KeptKeys, pair.Key) >= 0) continue;
                        bool isProtected = Array.IndexOf(WholeLists, pair.Key) >= 0;
                        if (isProtected != inProtected) continue;
                        if (pair.Value is System.Collections.IList || pair.Value is Dictionary<string, object>)
                            best = Heaviest(answer, pair.Key, -1, pair.Key, pair.Value, isProtected || IsWhole(pair.Key), best);
                    }
                    if (best == null) return null;
                    string fitting = CutList(best);
                    if (fitting != null) return fitting;
                }
                return null;
            }

            // whole: the elements of this list are never dropped here (looked into all the same).
            Part Heaviest(object holder, string key, int index, string path, object value, bool whole, Part best)
            {
                Dictionary<string, object> map = value as Dictionary<string, object>;
                if (map != null)
                {
                    foreach (KeyValuePair<string, object> pair in map)
                        if (Cuttable(pair.Key, false)) best = Heaviest(map, pair.Key, -1, path + "." + pair.Key, pair.Value, false, best);
                    return best;
                }
                System.Collections.IList list = value as System.Collections.IList;
                if (list == null) return best;
                if (!whole && list.Count > 0)
                {
                    int weight = Weigh(list);
                    if (best == null || weight > best.Weight)
                        best = new Part { Holder = holder, Key = key, Index = index, Path = path, List = list, Weight = weight };
                }
                for (int i = 0; i < list.Count; i++) best = Heaviest(list, null, i, path, list[i], false, best);
                return best;
            }

            string CutList(Part part)
            {
                object[] items = new object[part.List.Count];
                part.List.CopyTo(items, 0);
                Put(part, Head(items, 0));
                if (Render(part.Path, 0, items.Length) == null) { Said(part.Path, 0, items.Length); return null; }
                int low = 0, high = items.Length - 1;
                string fitting = null;
                while (low <= high)
                {
                    int middle = (low + high + 1) / 2;
                    Put(part, Head(items, middle));
                    string candidate = Render(part.Path, middle, items.Length);
                    if (candidate != null) { fitting = candidate; low = middle + 1; }
                    else high = middle - 1;
                }
                return fitting;
            }

            // The texts of a stage: below the top level outside the protected lists, of the top level, or inside them.
            List<Part> Texts(Scope scope)
            {
                List<Part> found = new List<Part>();
                foreach (KeyValuePair<string, object> pair in answer)
                {
                    if (Array.IndexOf(KeptKeys, pair.Key) >= 0) continue;
                    bool isProtected = Array.IndexOf(WholeLists, pair.Key) >= 0;
                    if (scope == Scope.Top)
                    {
                        string text = pair.Value as string;
                        if (text != null && Shortenable(text))
                            found.Add(new Part { Holder = answer, Key = pair.Key, Index = -1, Path = pair.Key, Text = text });
                    }
                    else if (isProtected == (scope == Scope.Protected) && !(pair.Value is string))
                        Collect(pair.Value, pair.Key, found);
                }
                return found;
            }

            void Collect(object value, string path, List<Part> found)
            {
                Dictionary<string, object> map = value as Dictionary<string, object>;
                if (map != null)
                {
                    foreach (KeyValuePair<string, object> pair in map)
                    {
                        if (!Cuttable(pair.Key, false)) continue;
                        string text = pair.Value as string;
                        if (text != null) { if (Shortenable(text)) found.Add(new Part { Holder = map, Key = pair.Key, Index = -1, Path = path, Text = text }); }
                        else Collect(pair.Value, path + "." + pair.Key, found);
                    }
                    return;
                }
                System.Collections.IList list = value as System.Collections.IList;
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    string text = list[i] as string;
                    if (text != null) { if (Shortenable(text)) found.Add(new Part { Holder = list, Index = i, Path = path, Text = text }); }
                    else Collect(list[i], path, found);
                }
            }

            // A reference «Тип.Имя:uuid» goes back to 1C whole (object, contract, organization...), whatever its key; so do a
            // value of an enumeration «Перечисление.Имя.Значение» (a name and a value of at most 128 characters each: a longer text
            // is no value of 1C) and a print of 40-128 hexadecimal digits.
            static readonly System.Text.RegularExpressions.Regex Reference = new System.Text.RegularExpressions.Regex(
                @"^(?:[^\s.:]+\.[^\s.:]+:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}"
                + @"|(?:Перечисление|Enum)\.[^\s.:]{1,128}\.[^\s.:]{1,128}|[0-9a-fA-F]{40,128})$");

            static bool Shortenable(string text) { return text.Length > ShortString + 1 && !Reference.IsMatch(text); }

            // All the texts given cut to one length, the longest that fits (one pass a try, not one text a round).
            string Clip(List<Part> texts)
            {
                if (texts.Count == 0) return null;
                int longest = 0;
                foreach (Part one in texts) longest = Math.Max(longest, one.Text.Length);
                int before = shortened;
                if (Shorten(texts, ShortString, before) == null) return null;
                int low = ShortString, high = longest - 1;
                string fitting = null;
                while (low <= high)
                {
                    int middle = (low + high + 1) / 2;
                    string candidate = Shorten(texts, middle, before);
                    if (candidate != null) { fitting = candidate; low = middle + 1; }
                    else high = middle - 1;
                }
                if (fitting != null) return fitting;
                Shorten(texts, ShortString, before);
                return null;
            }

            string Shorten(List<Part> texts, int length, int before)
            {
                shortened = before;
                foreach (Part one in texts)
                {
                    if (one.Text.Length > length) { Put(one, one.Text.Substring(0, length) + "…"); shortened++; }
                    else Put(one, one.Text);
                }
                return Render();
            }

            void Restore(List<Part> texts)
            {
                foreach (Part one in texts) Put(one, one.Text);
            }

            void Put(Part part, object value)
            {
                Dictionary<string, object> map = part.Holder as Dictionary<string, object>;
                if (map != null) map[part.Key] = value;
                else ((System.Collections.IList)part.Holder)[part.Index] = value;
            }

            static System.Collections.ArrayList Head(object[] items, int count)
            {
                System.Collections.ArrayList kept = new System.Collections.ArrayList(count);
                for (int i = 0; i < count && i < items.Length; i++) kept.Add(items[i]);
                return kept;
            }

            // The length of a value in JSON at least (the serializer only adds escapes, «R» digits of a double and the form
            // of a date): what to cut is chosen by it, and an answer it already finds too long is not serialized.
            static int Weigh(object value)
            {
                if (value == null) return 4;
                string text = value as string;
                if (text != null) return text.Length + 2;
                if (value is bool) return (bool)value ? 4 : 5;
                Dictionary<string, object> map = value as Dictionary<string, object>;
                if (map != null)
                {
                    int sum = 1;
                    foreach (KeyValuePair<string, object> pair in map) sum += pair.Key.Length + 4 + Weigh(pair.Value);
                    return Math.Max(2, sum);
                }
                System.Collections.IList list = value as System.Collections.IList;
                if (list != null)
                {
                    int sum = 1;
                    foreach (object one in list) sum += Weigh(one) + 1;
                    return Math.Max(2, sum);
                }
                if (value is int || value is long || value is decimal || value is double)
                    return Convert.ToString(value, CultureInfo.InvariantCulture).Length;
                return 1;
            }
        }
    }
}
