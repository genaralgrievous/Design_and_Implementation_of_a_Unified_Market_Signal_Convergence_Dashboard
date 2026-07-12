using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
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

    /// <summary>Compact chart point retained for history replay: matches the
    /// browser's ring-buffer shape {t, fw, ew, delta, stale} exactly.</summary>
    internal readonly record struct HistoryPoint(
        DateTime T, double Fw, double Ew, double Delta, int Stale);

    /// <summary>
    /// Fixed-capacity ring of recent chart points — the dashboard's in-memory
    /// hot tier. One writer (the broadcast path, every aggregation cycle)
    /// appends without ever taking a lock or blocking on readers; occasional
    /// concurrent readers (connection bootstraps) take a consistent snapshot
    /// via sequence validation and retry if a write overlapped the copy.
    /// The version counter is odd while a write is in flight (seqlock):
    /// writers pay two interlocked increments per append and can never be
    /// stalled by a reader; readers pay retries, which at one write per
    /// 250 ms effectively never happen.
    /// </summary>
    internal sealed class HistoryRing
    {
        private readonly HistoryPoint[] _slots;
        private int _next;      // next write index
        private int _count;
        private long _version;  // odd = write in progress (seqlock)

        public HistoryRing(int capacity) => _slots = new HistoryPoint[capacity];

        /// <summary>Single-writer append. Never blocks, never allocates.</summary>
        public void Append(in HistoryPoint point)
        {
            Interlocked.Increment(ref _version);   // odd: full fence, slot
            _slots[_next] = point;                 // store cannot float above
            _next = (_next + 1) % _slots.Length;
            if (_count < _slots.Length) _count++;
            Interlocked.Increment(ref _version);   // even: write settled
        }

        /// <summary>Consistent oldest-first snapshot for reconnect backfill.</summary>
        public HistoryPoint[] Snapshot()
        {
            while (true)
            {
                var v1 = Interlocked.Read(ref _version);
                if ((v1 & 1) != 0) { Thread.Yield(); continue; }   // mid-write

                var count = _count;
                var next = _next;
                var result = new HistoryPoint[count];
                var start = (next - count + _slots.Length) % _slots.Length;
                for (int i = 0; i < count; i++)
                    result[i] = _slots[(start + i) % _slots.Length];

                Thread.MemoryBarrier();   // copy must complete before revalidation
                if (Interlocked.Read(ref _version) == v1) return result;
                // A write raced the copy — retry; the next attempt wins.
            }
        }
    }

    /// <summary>
    /// Minimal web host for the live dashboard (--web flag). Serves the static
    /// page from wwwroot and pushes each aggregation cycle as JSON to every
    /// connected browser over a raw WebSocket at /ws.
    ///
    /// Deliberately framework-light: no SignalR, no client build step — the
    /// dashboard is evidence for the thesis demo, not a product. The browser
    /// only *renders* what the C# engine computed; none of the indicator or
    /// aggregation math is reimplemented in JavaScript.
    ///
    /// Delivery model (mirrors the ingestion boundary in DataAcquisition.cs):
    /// Broadcast never sends — it appends one point to the lock-free history
    /// ring and TryWrites the serialized frame into each client's bounded
    /// FIFO outbox. One writer task per client drains its outbox serially, so
    /// each socket has exactly one outstanding SendAsync by construction, and
    /// a slow or stalled browser sheds its own oldest frames (observable via
    /// ShedFrameCount) instead of stalling the engine loop, other clients, or
    /// being disconnected mid-hiccup.
    /// </summary>
    public sealed class DashboardServer : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private const int HistoryCapacity = 480;   // mirrors the client's MAX_POINTS

        // ~64 s of frames at 4 Hz. A client that falls further behind than
        // this sheds its own oldest frames (DropOldest) rather than growing
        // server memory or stalling the broadcast path.
        private const int OutboxCapacity = 256;

        /// <summary>Per-client delivery state: the socket plus its bounded
        /// FIFO outbox and the single writer task that drains it.</summary>
        private sealed class ClientConnection
        {
            public readonly WebSocket Socket;
            public readonly Channel<byte[]> Outbox;
            public Task Writer = Task.CompletedTask;

            public ClientConnection(WebSocket socket, Action<byte[]> onShed)
            {
                Socket = socket;
                Outbox = Channel.CreateBounded<byte[]>(
                    new BoundedChannelOptions(OutboxCapacity)
                    {
                        SingleReader = true,
                        FullMode = BoundedChannelFullMode.DropOldest,
                    },
                    onShed);
            }
        }

        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<Guid, ClientConnection> _clients = new();
        private readonly CancellationTokenSource _lifetime = new();
        private volatile string? _lastFrameJson;   // replayed to newly connected clients
        private readonly HistoryRing _history = new(HistoryCapacity);
        private long _shedFrameCount;

        /// <summary>Frames shed from slow clients' outboxes (oldest-first),
        /// totaled across all clients. Zero unless a browser stalls.</summary>
        public long ShedFrameCount => Interlocked.Read(ref _shedFrameCount);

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
        /// Record one aggregation cycle and hand it to every client's outbox.
        /// Called from the aggregation path, so it must never block or throw:
        /// the history append is lock-free, and TryWrite on a full outbox
        /// sheds that client's oldest frame instead of waiting. Actual socket
        /// sends happen on the per-client writer tasks.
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

            // Append to history BEFORE fanning out: a client registered at any
            // moment either receives this frame or finds its point already in
            // the snapshot it bootstraps from — never neither (no gap).
            _history.Append(new HistoryPoint(
                frame.TimestampUtc,
                frame.ConsensusFreshnessWeighted,
                frame.ConsensusEqualWeighted,
                frame.Divergence,
                frame.StaleCount));

            if (_clients.IsEmpty) return;

            var bytes = Encoding.UTF8.GetBytes(json);
            foreach (var (_, conn) in _clients)
                conn.Outbox.Writer.TryWrite(bytes);
        }

        /// <summary>
        /// The one place a client's socket is written: drains that client's
        /// outbox serially, so ordering is FIFO and there is never more than
        /// one outstanding SendAsync per socket. A send failure ends the loop;
        /// cleanup is idempotent with the receive side's.
        /// </summary>
        private async Task WriteLoopAsync(Guid id, ClientConnection conn)
        {
            try
            {
                await foreach (var payload in
                    conn.Outbox.Reader.ReadAllAsync(_lifetime.Token))
                {
                    await conn.Socket.SendAsync(payload, WebSocketMessageType.Text,
                        endOfMessage: true, _lifetime.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
            finally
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
            var conn = new ClientConnection(socket,
                _ => Interlocked.Increment(ref _shedFrameCount));
            conn.Writer = WriteLoopAsync(id, conn);

            // Register BEFORE bootstrapping, then snapshot. Everything —
            // backfill and live frames alike — flows through the same FIFO
            // outbox drained by one writer task, so the old concurrent-send
            // race (broadcast racing the history send on the same socket) is
            // impossible by construction. Ordering note: a frame broadcast in
            // the instant between registration and the snapshot lands BEFORE
            // the history bundle, and its point is also IN the bundle (history
            // is appended before fan-out) — the client's replace-on-history
            // protocol renders that seam gapless and duplicate-free. The
            // reverse order (snapshot, then register) would lose any frame
            // broadcast in between: a real gap the client could never patch.
            _clients[id] = conn;

            // Bootstrap: the retained chart history (so the consensus chart is
            // full the moment the page opens — and a reconnecting page has its
            // gap patched), then the most recent full frame so the cards and
            // table render immediately.
            var snapshot = _history.Snapshot();
            if (snapshot.Length > 0)
            {
                try
                {
                    var bundle = JsonSerializer.Serialize(
                        new { type = "history", points = snapshot }, JsonOptions);
                    conn.Outbox.Writer.TryWrite(Encoding.UTF8.GetBytes(bundle));
                }
                catch { /* serialization failure must not fault the handler */ }
            }

            var last = _lastFrameJson;
            if (last is not null)
                conn.Outbox.Writer.TryWrite(Encoding.UTF8.GetBytes(last));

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
                // Let the writer drain what's queued and exit before the
                // socket leaves scope; sends to a closed peer fault harmlessly
                // inside the loop.
                conn.Outbox.Writer.TryComplete();
                try { await conn.Writer; } catch { }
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
            _lifetime.Cancel();   // writer loops observe this and exit
            foreach (var (_, conn) in _clients)
            {
                conn.Outbox.Writer.TryComplete();
                try { conn.Socket.Abort(); } catch { }
            }
            _clients.Clear();
            await _app.DisposeAsync();
        }
    }
}
