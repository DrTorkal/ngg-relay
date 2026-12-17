using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;

namespace NggRelay
{
    // Called under the same lock as registration. Use monotonic time. No timers
    // or sleeping workers per refusal, and no extension for clicks during a wait.
    internal sealed class AttemptCooldowns
    {
        internal readonly record struct Scope(string Source, string Room, bool Host)
        {
            // Empty cannot be a wire identifier. Separate abandoned reservations
            // from name conflicts so a reroll after a collision can still work.
            internal Scope AbandonedHosts => new(Source, "", true);
        }
        sealed record Strike(Scope Key, long At, int Count);
        readonly Dictionary<Scope, Strike> recent = new();
        readonly Queue<Strike> expiry = new();
        const int QuietMs = 30000, Capacity = 8192;
        static readonly int[] Seconds = { 0, 1, 2, 4, 5 };

        void Trim(long now)
        {
            while (expiry.TryPeek(out var first) &&
                   (now - first.At >= QuietMs || expiry.Count > Capacity))
            {
                expiry.Dequeue();
                if (recent.TryGetValue(first.Key, out var current) && ReferenceEquals(first, current))
                    recent.Remove(first.Key);
            }
        }

        internal int Remaining(Scope key, long now)
        {
            Trim(now);
            if (!recent.TryGetValue(key, out var last))
                return 0;
            long left = Seconds[last.Count - 1] * 1000L - (now - last.At);
            return left <= 0 ? 0 : (int)((left + 999) / 1000);
        }

        internal void Miss(Scope key, long now)
        {
            if (Remaining(key, now) != 0)
                return;
            int count = recent.TryGetValue(key, out var last) ? Math.Min(last.Count + 1, Seconds.Length) : 1;
            var next = new Strike(key, now, count);
            recent[key] = next;
            expiry.Enqueue(next);
            Trim(now);
        }

        internal void Reset(Scope key) => recent.Remove(key);
    }

    public sealed class RelayOptions
    {
        public int MaxRooms = 64, MaxClients = 128, PerIpClients = 32, AttemptsPerMinute = 120, RateBytesPerSecond = 65536;
        public int PairTimeoutMs = 600000, HandshakeTimeoutMs = 10000, IdleTimeoutMs = 15000, WriteTimeoutMs = 5000;
        internal RelayOptions Copy()
        {
            return (RelayOptions)MemberwiseClone();
        }

        public void Validate()
        {
            if (MaxRooms < 1 || MaxRooms > 512 || MaxClients < 2 || MaxClients > 1024 || PerIpClients < 1 || PerIpClients > MaxClients || AttemptsPerMinute < 1 || AttemptsPerMinute > 10000 || RateBytesPerSecond < 512 || RateBytesPerSecond > 1048576)
                throw new ArgumentException("Relay capacity limits are out of range.");
            foreach (int value in new[]
            {
                PairTimeoutMs,
                HandshakeTimeoutMs,
                IdleTimeoutMs,
                WriteTimeoutMs
            }

            )
                if (value < 50 || value > 3600000)
                    throw new ArgumentException("Relay timeout is out of range.");
        }
    }

    public sealed class RelayServer : IDisposable
    {
        // Only the request header and admission replies belong to the relay.
        // Neither the room phrase nor the end-client authentication key is
        // needed for named rooms. Never log the label digest or its proof.
        private enum Reply : byte
        {
            Reserved = 0,
            Paired = 1,
            LegacyReject = 2,
            Healthy = 3,
            Duplicate = 4,
            Capacity = 5,
            Unavailable = 6,
            Full = 7,
            Expired = 8,
            Invalid = 9,
            Existing = 10
        }

        static void Respond(Stream stream, Reply reply)
        {
            stream.WriteByte((byte)reply);
            stream.Flush();
        }

        static bool Hex(string value)
        {
            foreach (char c in value)
                if (!(c >= '0' && c <= '9' || c >= 'A' && c <= 'F' || c >= 'a' && c <= 'f'))
                    return false;
            return value.Length == 32;
        }

        sealed class Room
        {
            public AttemptCooldowns.Scope HostScope;
            public long RegisteredAt;
            public byte[] Proof;
            public bool Closing;
            public TcpClient Host, Guest;
            public Stream HostStream, GuestStream;
            public readonly ManualResetEvent Paired = new ManualResetEvent(false), Ready = new ManualResetEvent(false);
            public readonly string Trace = Guid.NewGuid().ToString("N").Substring(0, 12);
            public int Handlers = 1;
            public Timer CloseTimer;
        }

        sealed class Limit
        {
            public int Active, Attempts;
            public DateTime Window = DateTime.UtcNow;
        }

        readonly object gate = new object ();
        readonly AttemptCooldowns cooldowns = new();
        readonly Dictionary<string, Room> rooms = new Dictionary<string, Room>();
        readonly Dictionary<string, Limit> limits = new Dictionary<string, Limit>();
        readonly HashSet<TcpClient> clients = new HashSet<TcpClient>();
        readonly X509Certificate2 certificate;
        readonly TcpListener listener;
        readonly Action<string> log;
        readonly RelayOptions options;
        bool stopped;
        int active;
        long rejected, forwardedBytes, admitted, probes;
        public int Port
        {
            get
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
        }

        public string Summary
        {
            get
            {
                lock (gate)
                    return "active=" + active + " rooms=" + rooms.Count + " admitted=" + admitted + " rejected=" + rejected + " probes=" + probes + " forwardedBytes=" + forwardedBytes;
            }
        }

        public RelayServer(IPAddress address, int port, X509Certificate2 cert, Action<string> logger) : this(address, port, cert, logger, new RelayOptions())
        {
        }

        public RelayServer(IPAddress address, int port, X509Certificate2 cert, Action<string> logger, RelayOptions settings) : this(address, port, cert, logger, settings, false)
        {
        }

        internal static RelayServer LocalBridge(Action<string> logger, RelayOptions settings)
        {
            var bridge = settings.Copy();
            bridge.PerIpClients = bridge.MaxClients;
            bridge.AttemptsPerMinute = 10000;
            return new RelayServer(IPAddress.Loopback, 0, null, logger, bridge, true);
        }

        RelayServer(IPAddress address, int port, X509Certificate2 cert, Action<string> logger, RelayOptions settings, bool localBridge)
        {
            if (cert == null && (!localBridge || !IPAddress.IsLoopback(address)))
                throw new ArgumentException("Public/raw relay requires TLS; an unencrypted bridge is restricted to loopback.");
            settings.Validate();
            options = settings.Copy();
            certificate = cert;
            log = logger ?? delegate
            {
            };
            listener = new TcpListener(address, port);
            listener.Start(32);
            Start(Accept, "NGG relay accept");
        }

        // Blocking TLS/room waits have bounded dedicated workers, avoiding ThreadPool starvation.
        static void Start(ThreadStart action, string name)
        {
            var thread = new Thread(action);
            thread.IsBackground = true;
            thread.Name = name;
            thread.Start();
        }

        void Accept()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch
                {
                    lock (gate)
                    {
                        if (stopped)
                            return;
                    }

                    continue;
                }

                string ip;
                try
                {
                    ip = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString();
                }
                catch (SocketException)
                {
                    client.Close();
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    continue;
                }

                if (ip == null)
                {
                    client.Close();
                    continue;
                }

                bool allowed = false;
                lock (gate)
                {
                    Limit limit;
                    if (!limits.TryGetValue(ip, out limit))
                    {
                        if (limits.Count >= 4096)
                        {
                            var old = new List<string>();
                            foreach (var item in limits)
                                if (item.Value.Active == 0 && DateTime.UtcNow - item.Value.Window > TimeSpan.FromMinutes(1))
                                    old.Add(item.Key);
                            foreach (string key in old)
                                limits.Remove(key);
                        }

                        if (limits.Count < 4096)
                        {
                            limit = new Limit();
                            limits.Add(ip, limit);
                        }
                    }

                    if (limit != null)
                    {
                        if (DateTime.UtcNow - limit.Window > TimeSpan.FromMinutes(1))
                        {
                            limit.Window = DateTime.UtcNow;
                            limit.Attempts = 0;
                        }

                        limit.Attempts++;
                        if (!stopped && active < options.MaxClients && limit.Active < options.PerIpClients && limit.Attempts <= options.AttemptsPerMinute)
                        {
                            active++;
                            limit.Active++;
                            clients.Add(client);
                            allowed = true;
                            admitted++;
                        }
                    }

                    if (!allowed)
                        rejected++;
                }

                if (!allowed)
                {
                    client.Close();
                    continue;
                }

                TcpClient accepted = client;
                try
                {
                    Start(delegate
                    {
                        Handle(accepted, ip);
                    }, "NGG relay client");
                }
                catch (Exception e)
                {
                    lock (gate)
                    {
                        active--;
                        limits[ip].Active--;
                        clients.Remove(client);
                        rejected++;
                        Monitor.PulseAll(gate);
                    }

                    client.Close();
                    log("worker unavailable type=" + e.GetType().Name);
                }
            }
        }

        static string Read(Stream stream, int length, Stopwatch timer, int timeout)
        {
            var data = new byte[length];
            for (int at = 0; at < length;)
            {
                int left = timeout - (int)timer.ElapsedMilliseconds;
                if (left <= 0)
                    throw new TimeoutException();
                stream.ReadTimeout = left;
                int size = stream.Read(data, at, length - at);
                if (size == 0)
                    throw new EndOfStreamException();
                at += size;
            }

            return Encoding.ASCII.GetString(data);
        }

        void Handle(TcpClient client, string ip)
        {
            Room room = null;
            string code = null;
            bool host = false;
            string id = Guid.NewGuid().ToString("N").Substring(0, 12), phase = "TLS";
            try
            {
                client.NoDelay = true;
                client.ReceiveTimeout = options.HandshakeTimeoutMs;
                client.SendTimeout = options.WriteTimeoutMs;
                using (Stream tls = certificate == null ? (Stream)client.GetStream() : new SslStream(client.GetStream(), false))
                {
                    tls.ReadTimeout = options.HandshakeTimeoutMs;
                    tls.WriteTimeout = options.WriteTimeoutMs;
                    if (certificate != null)
                        ((SslStream)tls).AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    phase = "request";
                    var timer = Stopwatch.StartNew();
                    // The private loopback adapter prepends an opaque per-address tag.
                    // Direct TLS uses the socket peer, never a client-supplied address.
                    string source = certificate == null ? Read(tls, 32, timer, options.HandshakeTimeoutMs) : ip;
                    string request = Read(tls, 38, timer, options.HandshakeTimeoutMs);
                    if (request == "NGGR3P" + new string ('0', 32))
                    {
                        Respond(tls, Reply.Healthy);
                        lock (gate)
                            probes++;
                        return;
                    }

                    bool named = request.StartsWith("NGGR4", StringComparison.Ordinal);
                    host = request[5] == 'H';
                    if ((!named && !request.StartsWith("NGGR3", StringComparison.Ordinal)) || (!host && request[5] != 'J') || !Hex(request.Substring(6)))
                    {
                        Respond(tls, Reply.Invalid);
                        return;
                    }

                    // Separate namespaces prevent a legacy invitation from squatting on a named room.
                    code = request[4] + request.Substring(6).ToUpperInvariant();
                    byte[] proof = null;
                    if (named)
                    {
                        string raw = Read(tls, 32, timer, options.HandshakeTimeoutMs);
                        if (!Hex(raw))
                        {
                            Respond(tls, Reply.Invalid);
                            return;
                        }

                        proof = Convert.FromHexString(raw);
                    }

                    Reply refusal = Reply.Unavailable;
                    var scope = new AttemptCooldowns.Scope(source, code, host);
                    lock (gate)
                    {
                        if (stopped)
                            throw new IOException("Relay stopping.");
                        long now = Environment.TickCount64;
                        int wait = cooldowns.Remaining(scope, now);
                        if (host)
                            wait = Math.Max(wait, cooldowns.Remaining(scope.AbandonedHosts, now));
                        rooms.TryGetValue(code, out Room found);
                        bool matches = wait == 0 && found != null && (!named || CryptographicOperations.FixedTimeEquals(proof, found.Proof));
                        if (wait > 0)
                            refusal = (Reply)(10 + wait); // NGGR4 replies 11..15 carry seconds remaining.
                        else if (host)
                        {
                            if (found != null)
                                refusal = matches ? Reply.Existing : Reply.Duplicate;
                            else if (rooms.Count >= options.MaxRooms)
                                refusal = Reply.Capacity;
                            else
                            {
                                room = new Room
                                {
                                    HostScope = scope,
                                    RegisteredAt = now,
                                    Host = client,
                                    HostStream = tls,
                                    Proof = proof
                                };
                                rooms.Add(code, room);
                            }
                        }
                        else if (matches && !found.Closing)
                        {
                            if (found.Guest != null)
                                refusal = Reply.Full;
                            else
                            {
                                room = found;
                                room.Guest = client;
                                room.GuestStream = tls;
                                room.Handlers++;
                                cooldowns.Reset(room.HostScope);
                                cooldowns.Reset(room.HostScope.AbandonedHosts);
                                cooldowns.Reset(scope);
                            }
                        }

                        if (room == null)
                        {
                            // Capacity and normal expiry are not mistakes by the player.
                            if (wait == 0 && refusal != Reply.Capacity)
                                cooldowns.Miss(scope, now);
                            rejected++;
                        }
                    }

                    if (room == null)
                    {
                        Respond(tls, named ? refusal : Reply.LegacyReject);
                        log("connection=" + id + " room rejected");
                        return;
                    }

                    log("connection=" + id + " room=" + room.Trace + " role=" + (host ? "host" : "guest") + " admitted");
                    phase = "pairing";
                    if (host)
                    {
                        Respond(tls, Reply.Reserved);
                        var wait = Stopwatch.StartNew();
                        while (!room.Paired.WaitOne(Math.Min(250, options.PairTimeoutMs)))
                        {
                            bool expired = false;
                            lock (gate)
                            {
                                if (stopped || room.Closing)
                                    throw new IOException("Relay stopping.");
                                if (room.Guest == null && wait.ElapsedMilliseconds >= options.PairTimeoutMs)
                                {
                                    room.Closing = true;
                                    rooms.Remove(code);
                                    expired = true;
                                }
                            }

                            if (expired)
                            {
                                if (named)
                                    Respond(tls, Reply.Expired);
                                return;
                            }

                            if (client.Client.Poll(0, SelectMode.SelectRead))
                            {
                                lock (gate)
                                    if (room.Guest == null)
                                        throw new IOException("Host disconnected or sent data before pairing.");
                            }
                        }
                    }
                    else
                    {
                        Respond(tls, Reply.Paired);
                        room.Paired.Set();
                    }

                    lock (gate)
                        if (room.Closing || stopped)
                            throw new IOException("Pair closed.");
                    if (host)
                    {
                        Respond(tls, Reply.Paired);
                        room.Ready.Set();
                    }
                    else if (!room.Ready.WaitOne(options.HandshakeTimeoutMs))
                        throw new IOException("Host pairing timed out.");
                    phase = "forwarding";
                    tls.ReadTimeout = options.IdleTimeoutMs;
                    Stream target = host ? room.GuestStream : room.HostStream;
                    byte[] buffer = new byte[4096];
                    var window = Stopwatch.StartNew();
                    int bytes = 0;
                    while (true)
                    {
                        int n = tls.Read(buffer, 0, buffer.Length);
                        if (n == 0)
                            break;
                        if (window.ElapsedMilliseconds >= 1000)
                        {
                            window.Restart();
                            bytes = 0;
                        }

                        bytes += n;
                        if (bytes > options.RateBytesPerSecond)
                            throw new IOException("Room traffic rate exceeded.");
                        target.Write(buffer, 0, n);
                        target.Flush();
                        lock (gate)
                            forwardedBytes += n;
                    }
                }
            }
            catch (Exception e)
            {
                log("connection=" + id + " phase=" + phase + " closed type=" + e.GetType().Name);
            }
            finally
            {
                lock (gate)
                {
                    if (room != null)
                    {
                        if (host && room.Guest == null && !room.Closing && !stopped)
                        {
                            long now = Environment.TickCount64;
                            if (now - room.RegisteredAt < 10000)
                                cooldowns.Miss(room.HostScope.AbandonedHosts, now);
                        }
                        room.Closing = true;
                        Room current;
                        if (rooms.TryGetValue(code, out current) && Object.ReferenceEquals(current, room))
                            rooms.Remove(code);
                        // Send FIN after pending writes instead of resetting a peer with
                        // its authenticated goodbye still queued. The other worker drains
                        // until that peer closes; force cleanup if it does not respond.
                        HalfClose(room.Host);
                        HalfClose(room.Guest);
                        if (room.Handlers == 2 && room.CloseTimer == null)
                        {
                            Room closing = room;
                            room.CloseTimer = new Timer(delegate
                            {
                                lock (gate)
                                {
                                    closing.Host.Close();
                                    if (closing.Guest != null)
                                        closing.Guest.Close();
                                }
                            }, null, 2000, Timeout.Infinite);
                        }

                        room.Paired.Set();
                        room.Ready.Set();
                        room.Handlers--;
                        if (room.Handlers == 0)
                        {
                            if (room.CloseTimer != null)
                                room.CloseTimer.Dispose();
                            room.Host.Close();
                            if (room.Guest != null)
                                room.Guest.Close();
                            room.Paired.Dispose();
                            room.Ready.Dispose();
                        }
                    }

                    active--;
                    limits[ip].Active--;
                    clients.Remove(client);
                    Monitor.PulseAll(gate);
                }

                client.Close();
                // Keep connection lifetimes paired with admission records. Empty
                // health probes, invalid headers and rejected requests have no room.
                if (room != null)
                    log("connection=" + id + " ended");
            }
        }

        static void HalfClose(TcpClient peer)
        {
            try
            {
                if (peer != null)
                {
                    Socket socket = peer.Client;
                    if (socket != null)
                        socket.Shutdown(SocketShutdown.Send);
                }
            }
            catch (SocketException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            TcpClient[] closing;
            lock (gate)
            {
                if (stopped)
                    return;
                stopped = true;
                closing = new TcpClient[clients.Count];
                clients.CopyTo(closing);
                foreach (var room in rooms.Values)
                {
                    room.Paired.Set();
                    room.Ready.Set();
                }

                rooms.Clear();
            }

            listener.Stop();
            foreach (var client in closing)
                try
                {
                    client.Close();
                }
                catch
                {
                }

            var timer = Stopwatch.StartNew();
            lock (gate)
            {
                while (active > 0 && timer.ElapsedMilliseconds < 3000)
                    Monitor.Wait(gate, 50);
            }
        }
    }
}
