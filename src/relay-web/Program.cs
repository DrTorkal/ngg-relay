using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NggRelay;

class WebRelayProgram
{
    sealed class Limit
    {
        public int Active, Attempts;
        public DateTime Since = DateTime.UtcNow;
        // Only this opaque server-assigned tag crosses the internal loopback bridge.
        public readonly byte[] Tag = System.Text.Encoding.ASCII.GetBytes(Guid.NewGuid().ToString("N"));
    }

    static readonly object gate = new object ();
    static readonly Dictionary<string, Limit> limits = new Dictionary<string, Limit>();
    static int active;
    const string Protocol = "ngg-relay-v3"; // WebSocket framing is unchanged. Binary headers select v3 or v4.
    static readonly RelayOptions limitsConfig = new RelayOptions();
    static int Main(string[] args)
    {
        try
        {
            return Run(args).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Web relay stopped: " + e.GetType().Name);
            return 1;
        }
    }

    static int Setting(string name, int fallback)
    {
        string raw = Environment.GetEnvironmentVariable(name);
        if (String.IsNullOrEmpty(raw))
            return fallback;
        if (int.TryParse(raw, out int number))
            return number;
        Console.Error.WriteLine("Expected a whole number for " + name);
        throw new ArgumentException(name);
    }

    static void LoadLimits()
    {
        var config = limitsConfig;
        config.MaxRooms = Setting("NGG_MAX_ROOMS", config.MaxRooms);
        config.MaxClients = Setting("NGG_MAX_CLIENTS", config.MaxClients);
        config.PerIpClients = Setting("NGG_PER_IP_CLIENTS", Math.Min(config.MaxClients, config.PerIpClients));
        config.AttemptsPerMinute = Setting("NGG_ATTEMPTS_PER_MINUTE", config.AttemptsPerMinute);
        config.RateBytesPerSecond = Setting("NGG_RATE_BYTES_PER_SECOND", config.RateBytesPerSecond);
        config.HandshakeTimeoutMs = Setting("NGG_HANDSHAKE_TIMEOUT_MS", config.HandshakeTimeoutMs);
        config.PairTimeoutMs = Setting("NGG_PAIR_TIMEOUT_MS", config.PairTimeoutMs);
        config.IdleTimeoutMs = Setting("NGG_IDLE_TIMEOUT_MS", config.IdleTimeoutMs);
        config.Validate();
    }

    static int Admit(string ip, out byte[] tag)
    {
        tag = null;
        lock (gate)
        {
            Limit limit;
            if (!limits.TryGetValue(ip, out limit))
            {
                if (limits.Count >= 4096)
                {
                    var expired = limits.Where(p => p.Value.Active == 0 && DateTime.UtcNow - p.Value.Since > TimeSpan.FromMinutes(1)).Select(p => p.Key).ToArray();
                    foreach (string key in expired)
                        limits.Remove(key);
                }

                if (limits.Count >= 4096)
                    return 503;
                limit = new Limit();
                limits.Add(ip, limit);
            }

            if (DateTime.UtcNow - limit.Since > TimeSpan.FromMinutes(1))
            {
                limit.Since = DateTime.UtcNow;
                limit.Attempts = 0;
            }

            if (active >= limitsConfig.MaxClients)
                return 503;
            if (++limit.Attempts > limitsConfig.AttemptsPerMinute || limit.Active >= limitsConfig.PerIpClients)
                return 429;
            active++;
            limit.Active++;
            tag = limit.Tag;
            return 0;
        }
    }

    static void Release(string ip)
    {
        lock (gate)
        {
            active--;
            limits[ip].Active--;
        }
    }

    static async Task<int> Run(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.WriteLine("NGG WebSocket relay 0.4.1 / NGGR4 + NGGR3");
            return 0;
        }

        LoadLimits();
        var builder = WebApplication.CreateBuilder(new string[0]);
        // No request logging. URLs, query strings and remote addresses do not belong in application logs.
        builder.Logging.ClearProviders();
        string certFile = Environment.GetEnvironmentVariable("NGG_WEB_CERT_FILE");
        X509Certificate2 cert = null;
        if (!String.IsNullOrEmpty(certFile))
            cert = X509CertificateLoader.LoadPkcs12FromFile(certFile, Environment.GetEnvironmentVariable("NGG_WEB_CERT_PASSWORD"), RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        int port;
        if (!Int32.TryParse(Environment.GetEnvironmentVariable("PORT") ?? "8080", out port) || port < 0 || port > 65535)
            throw new ArgumentException("PORT must be 0–65535.");
        IPAddress bind = IPAddress.Parse(Environment.GetEnvironmentVariable("NGG_WEB_BIND") ?? "0.0.0.0");
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxConcurrentConnections = limitsConfig.MaxClients + 32;
            options.Limits.MaxConcurrentUpgradedConnections = limitsConfig.MaxClients + 8;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
            options.Limits.MaxRequestLineSize = 2048;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            options.Listen(bind, port, listen =>
            {
                if (cert != null)
                    listen.UseHttps(cert);
            });
        });
        var app = builder.Build();
        using (var relay = RelayServer.LocalBridge(s => Console.WriteLine(DateTime.UtcNow.ToString("o") + " " + s), limitsConfig))
        {
            app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20), KeepAliveTimeout = TimeSpan.FromSeconds(10) });
            RelayHome.Map(app);
            app.MapGet("/relay", async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest || context.Request.QueryString.HasValue || context.Request.Headers.ContainsKey("Origin") || !context.WebSockets.WebSocketRequestedProtocols.Contains(Protocol))
                {
                    context.Response.StatusCode = 400;
                    return;
                }

                // Do not trust arbitrary forwarded IP headers. A managed proxy may share this cap.
                string ip = context.Connection.RemoteIpAddress == null ? "unknown" : context.Connection.RemoteIpAddress.ToString();
                int denial = Admit(ip, out byte[] tag);
                if (denial != 0)
                {
                    context.Response.StatusCode = denial;
                    return;
                }

                try
                {
                    using (var socket = await context.WebSockets.AcceptWebSocketAsync(Protocol))
                    using (var pipe = new TcpClient())
                    using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping))
                    {
                        pipe.NoDelay = true;
                        await pipe.ConnectAsync(IPAddress.Loopback, relay.Port, cancel.Token);
                        await pipe.GetStream().WriteAsync(tag, cancel.Token);
                        Task upload = Upload(socket, pipe.GetStream(), cancel.Token), download = Download(pipe.GetStream(), socket, cancel.Token);
                        Task done = await Task.WhenAny(upload, download);
                        // Preserve queued authenticated goodbye bytes on EOF: half-close writes,
                        // then drain the local relay before disposing both sides of the pipe.
                        if (done == upload)
                        {
                            try
                            {
                                pipe.Client.Shutdown(SocketShutdown.Send);
                            }
                            catch (SocketException)
                            {
                            }

                            await Task.WhenAny(download, Task.Delay(2000));
                        }

                        if (download.IsCompleted && socket.State == WebSocketState.Open)
                        {
                            using (var closing = new CancellationTokenSource(1000))
                                try
                                {
                                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Relay stream ended", closing.Token);
                                    await Task.WhenAny(upload, Task.Delay(1000));
                                }
                                catch
                                {
                                }
                        }

                        cancel.Cancel();
                        pipe.Close();
                        try
                        {
                            await Task.WhenAll(upload, download);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                        catch (IOException)
                        {
                        }
                        catch (WebSocketException)
                        {
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (WebSocketException)
                {
                }
                catch (SocketException)
                {
                }
                finally
                {
                    Release(ip);
                }
            });
            app.Lifetime.ApplicationStopping.Register(relay.Dispose);
            try
            {
                await app.StartAsync();
                Console.WriteLine("NGG WebSocket relay ready: " + String.Join(",", app.Urls));
                await app.WaitForShutdownAsync();
            }
            finally
            {
                await app.DisposeAsync();
                if (cert != null)
                    cert.Dispose();
            }
        }

        return 0;
    }

    static async Task Upload(WebSocket socket, Stream target, CancellationToken cancel)
    {
        var buffer = new byte[4096];
        int message = 0, empty = 0;
        while (!cancel.IsCancellationRequested)
        {
            var frame = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancel);
            if (frame.MessageType == WebSocketMessageType.Close)
                return;
            if (frame.MessageType != WebSocketMessageType.Binary)
                throw new WebSocketException("Binary relay messages required.");
            message += frame.Count;
            if (message > 65536)
                throw new WebSocketException("Relay message too large.");
            if (frame.Count == 0 && ++empty > 32)
                throw new WebSocketException("Too many empty messages.");
            if (frame.Count > 0)
            {
                empty = 0;
                await target.WriteAsync(buffer, 0, frame.Count, cancel);
            }

            if (frame.EndOfMessage)
                message = 0;
        }
    }

    static async Task Download(Stream source, WebSocket socket, CancellationToken cancel)
    {
        var buffer = new byte[4096];
        while (!cancel.IsCancellationRequested)
        {
            int count = await source.ReadAsync(buffer, 0, buffer.Length, cancel);
            if (count == 0)
                return;
            await socket.SendAsync(new ArraySegment<byte>(buffer, 0, count), WebSocketMessageType.Binary, true, cancel);
        }
    }
}
