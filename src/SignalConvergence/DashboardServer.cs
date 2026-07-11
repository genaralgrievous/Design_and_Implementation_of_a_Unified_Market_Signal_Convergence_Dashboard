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
        double Divergence,
        int StaleCount,
        IReadOnlyList<DashboardIndicator> Indicators);

    public record DashboardIndicator(
        string Name,
        double Raw,
        double Normalized,
        double Freshness,
        double Weight,
        bool IsInverse,
        double CadenceMs,
        string Unit,
        bool IsExtension,
        double NormalizedPreInversion,
        // Rolling normalization window bounds, reconstructed server-side from
        // the engine's own raw stream (see Program.BuildFrame). WindowValid is
        // the per-frame proof that rescaling Raw through [WindowMin, WindowMax]
        // reproduces the engine's Normalized — the browser hides the pipeline
        // math whenever it is false.
        double WindowMin,
        double WindowMax,
        int WindowCount,
        bool WindowValid,
        double ShareEqualWeighted,
        double ShareFreshnessWeighted,
        double Contribution,
        double MsSinceUpdate,
        double DecayPhase,
        double ForcedOutageMsRemaining,
        bool CanStall);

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

        /// <summary>Compact chart point retained for history replay: matches the
        /// browser's ring-buffer shape {t, fw, ew, delta, stale} exactly.</summary>
        private readonly record struct HistoryPoint(
            DateTime T, double Fw, double Ew, double Delta, int Stale);

        private const int HistoryCapacity = 480;   // mirrors the client's MAX_POINTS

        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
        private readonly CancellationTokenSource _lifetime = new();
        private volatile string? _lastFrameJson;   // replayed to newly connected clients
        private readonly Queue<HistoryPoint> _history = new();
        private readonly object _historyLock = new();

        /// <summary>
        /// The one inbound command the dashboard accepts: a request to stall a
        /// named feed for N seconds (defense-demo fault injection). Control
        /// plane only — the browser still performs no indicator math, and the
        /// handler decides which feeds are actually stallable.
        /// </summary>
        public event Action<string, int>? StallRequested;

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

            lock (_historyLock)
            {
                _history.Enqueue(new HistoryPoint(
                    frame.TimestampUtc,
                    frame.ConsensusFreshnessWeighted,
                    frame.ConsensusEqualWeighted,
                    frame.Divergence,
                    frame.StaleCount));
                while (_history.Count > HistoryCapacity) _history.Dequeue();
            }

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

            // Bootstrap a fresh page: first the retained chart history (so the
            // consensus chart is full the moment the page opens, instead of
            // filling over two minutes), then the most recent full frame so
            // the cards and table render immediately.
            HistoryPoint[] snapshot;
            lock (_historyLock) snapshot = _history.ToArray();
            if (snapshot.Length > 0)
            {
                try
                {
                    var bundle = JsonSerializer.Serialize(
                        new { type = "history", points = snapshot }, JsonOptions);
                    await socket.SendAsync(Encoding.UTF8.GetBytes(bundle),
                        WebSocketMessageType.Text, true, _lifetime.Token);
                }
                catch { /* client vanished between accept and first send */ }
            }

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

            // Drain incoming messages to observe the close handshake. The data
            // protocol stays one-directional (server -> browser); the only
            // inbound message honored is the fault-injection command
            // {"cmd":"stall","indicator":"...","seconds":N}. Anything else is
            // ignored.
            var buffer = new byte[1024];
            try
            {
                while (socket.State == WebSocketState.Open
                       && !_lifetime.IsCancellationRequested)
                {
                    var result = await socket.ReceiveAsync(buffer, _lifetime.Token);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                    if (result.MessageType == WebSocketMessageType.Text
                        && result.EndOfMessage && result.Count > 0)
                        HandleCommand(buffer.AsSpan(0, result.Count));
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            finally
            {
                _clients.TryRemove(id, out _);
            }
        }

        /// <summary>
        /// Parse and dispatch the single supported inbound command. Malformed
        /// input is silently ignored — a browser must never be able to fault
        /// the server. Seconds are clamped to a demo-safe range.
        /// </summary>
        private void HandleCommand(ReadOnlySpan<byte> payload)
        {
            try
            {
                using var doc = JsonDocument.Parse(payload.ToArray());
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                if (!root.TryGetProperty("cmd", out var cmd)
                    || cmd.GetString() != "stall") return;
                if (!root.TryGetProperty("indicator", out var indEl)) return;
                var indicator = indEl.GetString();
                if (string.IsNullOrWhiteSpace(indicator) || indicator.Length > 64) return;

                var seconds = 30;
                if (root.TryGetProperty("seconds", out var secEl)
                    && secEl.ValueKind == JsonValueKind.Number)
                    seconds = Math.Clamp(secEl.GetInt32(), 1, 120);

                StallRequested?.Invoke(indicator, seconds);
            }
            catch (Exception)
            {
                // Ignore malformed commands entirely.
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
