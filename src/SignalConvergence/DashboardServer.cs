using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SignalConvergence.Web
{
    /// <summary>
    /// One frame of dashboard state — everything the browser needs to render
    /// a single aggregation cycle. Produced by Program from the real
    /// SignalAggregator output; the browser performs no indicator math.
    /// </summary>
    public record DashboardFrame(
        DateTime TimestampUtc,
        string Mode,
        string Symbol,
        double Price,
        string Regime,
        double ConsensusFreshnessWeighted,
        double ConsensusEqualWeighted,
        IReadOnlyList<DashboardIndicator> Indicators);

    public record DashboardIndicator(
        string Name,
        double Raw,
        double Normalized,
        double Freshness,
        double Weight,
        bool IsInverse,
        double CadenceMs);

    /// <summary>
    /// Minimal web host for the live dashboard (--web flag). Serves the static
    /// page from wwwroot and pushes each aggregation cycle as JSON to every
    /// connected browser over a raw WebSocket at /ws.
    ///
    /// Deliberately framework-light: no SignalR, no client build step — the
    /// dashboard is evidence for the thesis demo, not a product. The browser
    /// only *renders* what the C# engine computed; none of the indicator or
    /// aggregation math is reimplemented in JavaScript.
    /// </summary>
    public sealed class DashboardServer : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
        private readonly CancellationTokenSource _lifetime = new();
        private volatile string? _lastFrameJson;   // replayed to newly connected clients

        public int Port { get; }

        public DashboardServer(int port)
        {
            Port = port;

            var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();   // keep the console clean for the tick display
            builder.WebHost.UseUrls($"http://localhost:{port}");

            _app = builder.Build();
            _app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15)
            });

            var fileProvider = new PhysicalFileProvider(webRoot);
            _app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
            _app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });

            _app.Map("/ws", HandleWebSocketAsync);
        }

        public Task StartAsync() => _app.StartAsync(_lifetime.Token);

        /// <summary>
        /// Serialize one aggregation cycle and push it to all connected
        /// clients. Fire-and-forget per client; dead sockets are dropped.
        /// Called from the aggregation path, so it must never block or throw.
        /// </summary>
        public void Broadcast(DashboardFrame frame)
        {
            string json;
            try
            {
                json = JsonSerializer.Serialize(frame, JsonOptions);
            }
            catch (Exception)
            {
                return;   // a malformed frame must never take down the tick loop
            }

            _lastFrameJson = json;
            if (_clients.IsEmpty) return;

            var bytes = Encoding.UTF8.GetBytes(json);
            foreach (var (id, socket) in _clients)
            {
                if (socket.State != WebSocketState.Open)
                {
                    _clients.TryRemove(id, out _);
                    continue;
                }
                _ = SendSafeAsync(id, socket, bytes);
            }
        }

        private async Task SendSafeAsync(Guid id, WebSocket socket, byte[] payload)
        {
            try
            {
                await socket.SendAsync(payload, WebSocketMessageType.Text,
                    endOfMessage: true, _lifetime.Token);
            }
            catch
            {
                _clients.TryRemove(id, out _);
            }
        }

        private async Task HandleWebSocketAsync(HttpContext context)
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var id = Guid.NewGuid();
            _clients[id] = socket;

            // Replay the most recent frame so a fresh page shows data
            // immediately instead of waiting for the next cycle.
            var last = _lastFrameJson;
            if (last is not null)
            {
                try
                {
                    await socket.SendAsync(Encoding.UTF8.GetBytes(last),
                        WebSocketMessageType.Text, true, _lifetime.Token);
                }
                catch { /* client vanished between accept and first send */ }
            }

            // Drain incoming messages purely to observe the close handshake;
            // the dashboard protocol is one-directional (server -> browser).
            var buffer = new byte[1024];
            try
            {
                while (socket.State == WebSocketState.Open
                       && !_lifetime.IsCancellationRequested)
                {
                    var result = await socket.ReceiveAsync(buffer, _lifetime.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                _clients.TryRemove(id, out _);
            }
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Cancel();
            foreach (var (_, socket) in _clients)
            {
                try { socket.Abort(); } catch { }
            }
            _clients.Clear();
            await _app.DisposeAsync();
        }
    }
}
