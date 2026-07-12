using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SignalConvergence.Data;
using SignalConvergence.Web;
using Xunit;

namespace SignalConvergence.Tests
{
    // Infrastructure-boundary tests (Steps 1–2 of the infra plan). The
    // properties asserted here are the standard ones for producer/consumer
    // handoffs and replay delivery: conservation (delivered + shed =
    // produced), FIFO ordering, drop-oldest semantics, snapshot consistency
    // under concurrent writes, pacing bounds, and backfill integrity across
    // reconnects. Timing assertions use generous bounds — they prove
    // "non-blocking", not "fast".

    public class IngestionBoundaryTests
    {
        /// <summary>IDataSource test double: warmup bars plus a scripted
        /// subscribe body that drives OnTick however the test needs.</summary>
        private sealed class ScriptedSource : IDataSource
        {
            private readonly Func<Action<Tick>, CancellationToken, Task> _subscribe;

            public ScriptedSource(Func<Action<Tick>, CancellationToken, Task> subscribe)
                => _subscribe = subscribe;

            public string ProviderName => "Scripted";

            public Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
                string symbol, TimeSpan lookback, CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<HistoricalBar>>(Array.Empty<HistoricalBar>());

            public Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct)
                => _subscribe(onTick, ct);
        }

        private const int ChannelCapacity = 4096;   // mirrors DataService.TickBufferCapacity

        [Fact]
        public async Task Burst_Beyond_Capacity_Sheds_Oldest_And_Conserves_Ticks()
        {
            const int emitted = 6000;   // > channel capacity
            var source = new ScriptedSource((onTick, _) =>
            {
                for (int i = 0; i < emitted; i++)
                    onTick(new Tick("T", i, DateTime.UtcNow));
                return Task.CompletedTask;
            });
            var service = new DataService(source, new SignalAggregator(),
                aggregationInterval: TimeSpan.FromMilliseconds(50));
            var received = new List<double>();
            service.TickReceived += t => received.Add(t.Price);

            await service.StartAsync("T", TimeSpan.Zero, CancellationToken.None);

            // Conservation: every emitted tick was either delivered or shed.
            Assert.Equal(emitted, received.Count + service.DroppedTickCount);
            Assert.True(service.DroppedTickCount > 0,
                "a synchronous burst beyond capacity must shed");
            // DropOldest: the newest tick always survives.
            Assert.Equal(emitted - 1, received[^1]);
            // FIFO: survivors arrive in emission order.
            for (int i = 1; i < received.Count; i++)
                Assert.True(received[i] > received[i - 1], "FIFO order violated");
        }

        [Fact]
        public async Task Burst_Within_Capacity_Delivers_Everything_In_Order()
        {
            const int emitted = 1000;   // < channel capacity: nothing may shed
            var source = new ScriptedSource((onTick, _) =>
            {
                for (int i = 0; i < emitted; i++)
                    onTick(new Tick("T", i, DateTime.UtcNow));
                return Task.CompletedTask;
            });
            var service = new DataService(source, new SignalAggregator(),
                aggregationInterval: TimeSpan.FromMilliseconds(25));
            var received = new List<double>();
            service.TickReceived += t => received.Add(t.Price);

            await service.StartAsync("T", TimeSpan.Zero, CancellationToken.None);

            Assert.Equal(0, service.DroppedTickCount);
            Assert.Equal(Enumerable.Range(0, emitted).Select(i => (double)i), received);
        }

        [Fact]
        public async Task Producer_Handoff_Is_Non_Blocking_Under_Slow_Consumer()
        {
            // The Step 1 property: the source thread's only obligation is a
            // TryWrite. 50k handoffs must complete in bounded time even
            // though the consumer drains at most capacity per 100 ms cycle —
            // if the producer were coupled to the consumer, this burst would
            // take multiple drain cycles' worth of wall time.
            const int emitted = 50_000;
            var burstDuration = TimeSpan.Zero;
            var source = new ScriptedSource((onTick, _) =>
            {
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < emitted; i++)
                    onTick(new Tick("T", i, DateTime.UtcNow));
                sw.Stop();
                burstDuration = sw.Elapsed;
                return Task.CompletedTask;
            });
            var service = new DataService(source, new SignalAggregator(),
                aggregationInterval: TimeSpan.FromMilliseconds(100));
            long receivedCount = 0;
            service.TickReceived += _ => receivedCount++;

            await service.StartAsync("T", TimeSpan.Zero, CancellationToken.None);

            Assert.True(burstDuration < TimeSpan.FromSeconds(1),
                $"50k handoffs took {burstDuration.TotalMilliseconds:F0} ms — producer is being blocked");
            Assert.Equal(emitted, receivedCount + service.DroppedTickCount);
        }

        [Fact]
        public async Task Concurrent_Producers_Preserve_Per_Producer_Order()
        {
            // The channel is created without SingleWriter: multiple source
            // threads may hand off concurrently (e.g. WebSocket + poller).
            const int producers = 4, perProducer = 2000;
            var source = new ScriptedSource(async (onTick, _) =>
            {
                var tasks = Enumerable.Range(0, producers).Select(p => Task.Run(() =>
                {
                    for (int i = 0; i < perProducer; i++)
                        onTick(new Tick($"P{p}", p * 100_000 + i, DateTime.UtcNow));
                }));
                await Task.WhenAll(tasks);
            });
            var service = new DataService(source, new SignalAggregator(),
                aggregationInterval: TimeSpan.FromMilliseconds(25));
            var received = new List<Tick>();
            service.TickReceived += t => received.Add(t);

            await service.StartAsync("T", TimeSpan.Zero, CancellationToken.None);

            Assert.Equal(producers * perProducer,
                received.Count + service.DroppedTickCount);
            // Shedding may thin each producer's stream, but never reorder it.
            for (int p = 0; p < producers; p++)
            {
                var mine = received.Where(t => t.Symbol == $"P{p}")
                                   .Select(t => t.Price).ToList();
                for (int i = 1; i < mine.Count; i++)
                    Assert.True(mine[i] > mine[i - 1],
                        $"producer P{p}'s ticks were reordered");
            }
        }
    }

    public class FileReplayDataSourceTests
    {
        private static string TempFile(string contents)
        {
            var dir = Path.Combine(Path.GetTempPath(), "signalconvergence_tests");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, $"replay_{Guid.NewGuid():N}.csv");
            File.WriteAllText(path, contents);
            return path;
        }

        private static async Task<List<Tick>> Collect(
            FileReplayDataSource source, string fallbackSymbol = "FALLBACK")
        {
            var ticks = new List<Tick>();
            await source.SubscribeAsync(fallbackSymbol, ticks.Add, CancellationToken.None);
            return ticks;
        }

        [Fact]
        public async Task Csv_Parses_Comments_Header_Column_Variants_And_Counts_Malformed()
        {
            var path = TempFile(
                "# recorded sample\n" +
                "timestamp,symbol,price,volume\n" +                     // header: silent
                "2026-01-01T00:00:00.000Z,BTCUSDT,100.5,0.25\n" +       // 4-column
                "2026-01-01T00:00:01.000Z,BTCUSDT,101.5\n" +            // 3-column
                "garbage,line\n" +                                      // malformed: counted
                "1767225602000,,102.5\n" +                              // epoch-ms, empty symbol
                "2026-01-01T00:00:03.000Z,103.5\n");                    // 2-column ts,price
            var source = new FileReplayDataSource(path, ReplayPacing.Fast);

            var ticks = await Collect(source);

            Assert.Equal(4, ticks.Count);
            Assert.Equal(4, source.EmittedTickCount);
            Assert.Equal(1, source.MalformedLineCount);
            Assert.Equal(new[] { 100.5, 101.5, 102.5, 103.5 },
                ticks.Select(t => t.Price));
            Assert.Equal(new[] { "BTCUSDT", "BTCUSDT", "FALLBACK", "FALLBACK" },
                ticks.Select(t => t.Symbol));
            // Epoch-milliseconds row landed on the same second grid.
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 2, DateTimeKind.Utc),
                ticks[2].Timestamp);
        }

        [Fact]
        public async Task Line_Protocol_Parses_Tags_Fields_And_Nanosecond_Timestamps()
        {
            var path = TempFile(
                "# same recording as ILP\n" +
                "trades,symbol=BTCUSDT price=100.5,qty=2i 1767225600000000000\n" +
                "trades price=101.5 1767225601000000000\n" +            // no symbol tag
                "trades,symbol=X price=nope 1767225602000000000\n" +    // no numeric field
                "trades,symbol=Y qty=3.5 1767225603000000000\n" +       // price falls back to first numeric
                "trades,symbol=Z price=1\n");                           // no timestamp: malformed
            var source = new FileReplayDataSource(path, ReplayPacing.Fast);

            var ticks = await Collect(source);

            Assert.Equal(3, ticks.Count);
            Assert.Equal(2, source.MalformedLineCount);
            Assert.Equal(new[] { "BTCUSDT", "FALLBACK", "Y" }, ticks.Select(t => t.Symbol));
            Assert.Equal(new[] { 100.5, 101.5, 3.5 }, ticks.Select(t => t.Price));
            Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                ticks[0].Timestamp);
        }

        [Fact]
        public async Task Epoch_Timestamps_Disambiguate_By_Magnitude()
        {
            // The same 1-second grid expressed in s / ms / µs / ns.
            var path = TempFile(
                "1767225600,A,1\n" +
                "1767225601000,A,2\n" +
                "1767225602000000,A,3\n" +
                "1767225603000000000,A,4\n");
            var source = new FileReplayDataSource(path, ReplayPacing.Fast);

            var ticks = await Collect(source);

            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            Assert.Equal(new[] { t0, t0.AddSeconds(1), t0.AddSeconds(2), t0.AddSeconds(3) },
                ticks.Select(t => t.Timestamp));
        }

        [Fact]
        public async Task Warmup_Prefix_And_Replay_Remainder_Never_Overlap()
        {
            var lines = string.Concat(Enumerable.Range(0, 10).Select(i =>
                $"2026-01-01T00:00:{i:D2}.000Z,SYM,{100 + i}\n"));
            var path = TempFile(lines);

            var source = new FileReplayDataSource(path, ReplayPacing.Fast);
            var bars = await source.GetHistoricalAsync("SYM", TimeSpan.FromSeconds(5));
            var ticks = await Collect(source);

            // Strict split: [t0, t0+5s) warms up, the rest replays.
            Assert.Equal(new double[] { 100, 101, 102, 103, 104 },
                bars.Select(b => b.Close));
            Assert.Equal(new double[] { 105, 106, 107, 108, 109 },
                ticks.Select(t => t.Price));
            Assert.All(bars, b =>
            {
                Assert.Equal(b.Close, b.Open);
                Assert.Equal(b.Close, b.High);
                Assert.Equal(b.Close, b.Low);
            });

            // Zero lookback: nothing consumed, everything replays.
            var fresh = new FileReplayDataSource(path, ReplayPacing.Fast);
            Assert.Empty(await fresh.GetHistoricalAsync("SYM", TimeSpan.Zero));
            Assert.Equal(10, (await Collect(fresh)).Count);
        }

        [Fact]
        public async Task Original_Pacing_Honors_Recorded_Gaps_And_Fast_Does_Not()
        {
            // Six ticks spaced 200 ms: a 1-second recording.
            var lines = string.Concat(Enumerable.Range(0, 6).Select(i =>
                $"2026-01-01T00:00:00.{i * 200:D3}Z,SYM,{100 + i}\n"));
            var path = TempFile(lines);

            var sw = Stopwatch.StartNew();
            var paced = await Collect(new FileReplayDataSource(
                path, ReplayPacing.Original, speedMultiplier: 2.0));
            var pacedDuration = sw.Elapsed;

            sw.Restart();
            var fast = await Collect(new FileReplayDataSource(path, ReplayPacing.Fast));
            var fastDuration = sw.Elapsed;

            Assert.Equal(6, paced.Count);
            Assert.Equal(6, fast.Count);
            // Ideal paced duration is 1 s / 2 = 500 ms; generous lower bound.
            Assert.True(pacedDuration >= TimeSpan.FromMilliseconds(300),
                $"original pacing finished in {pacedDuration.TotalMilliseconds:F0} ms — not pacing");
            Assert.True(fastDuration < TimeSpan.FromMilliseconds(200),
                $"fast pacing took {fastDuration.TotalMilliseconds:F0} ms");
        }
    }

    public class HistoryRingTests
    {
        [Fact]
        public void Snapshot_Returns_Oldest_First_And_Wraps_At_Capacity()
        {
            var ring = new HistoryRing(8);

            for (int i = 0; i < 3; i++)
                ring.Append(new HistoryPoint(default, i, 0, 0, 0));
            Assert.Equal(new double[] { 0, 1, 2 },
                ring.Snapshot().Select(p => p.Fw));

            for (int i = 3; i < 12; i++)
                ring.Append(new HistoryPoint(default, i, 0, 0, 0));
            // 12 appends into capacity 8: the last 8, oldest first.
            Assert.Equal(new double[] { 4, 5, 6, 7, 8, 9, 10, 11 },
                ring.Snapshot().Select(p => p.Fw));
        }

        [Fact]
        public async Task Snapshots_Are_Consistent_While_A_Writer_Appends()
        {
            // Seqlock property: a snapshot taken concurrently with appends is
            // some true prefix-to-suffix window of the sequence — never torn.
            // Points carry the same counter in three fields; a torn struct or
            // a mid-wrap copy would break equality or contiguity.
            var ring = new HistoryRing(64);
            long stop = 0;
            var violations = 0L;

            var writer = Task.Run(() =>
            {
                for (int i = 0; i < 200_000; i++)
                    ring.Append(new HistoryPoint(default, i, i, i, 0));
                Volatile.Write(ref stop, 1);
            });

            var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    var snap = ring.Snapshot();
                    foreach (var p in snap)
                        if (p.Ew != p.Fw || p.Delta != p.Fw)
                            Interlocked.Increment(ref violations);   // torn point
                    for (int i = 1; i < snap.Length; i++)
                        if (snap[i].Fw != snap[i - 1].Fw + 1)
                            Interlocked.Increment(ref violations);   // torn window
                }
            })).ToArray();

            await writer;
            await Task.WhenAll(readers);

            Assert.Equal(0, violations);
        }
    }

    public class DashboardBackfillTests
    {
        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static DashboardFrame Frame(double fw, int indicators = 0)
        {
            var pad = Enumerable.Repeat(new DashboardIndicator(
                new string('x', 100), 1, 1, 1, 1, false, 0, "u", false,
                1, 0, 1, 50, true, 1, 1, 0, 0, 0, 0, false), indicators).ToList();
            return new DashboardFrame(
                DateTime.UtcNow, "test", "T", 1.0, "test",
                fw, fw, 0.0, 0, pad);
        }

        private static async Task<JsonDocument> ReceiveJson(ClientWebSocket ws)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var buffer = new byte[1 << 20];
            using var ms = new MemoryStream();
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, cts.Token);
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return JsonDocument.Parse(ms.ToArray());
        }

        private static async Task<ClientWebSocket> Connect(int port)
        {
            var ws = new ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri($"ws://localhost:{port}/ws"), cts.Token);
            return ws;
        }

        [Fact]
        public async Task Backfill_Replays_Full_Buffer_On_Connect_And_Reconnect()
        {
            var port = FreePort();
            await using var server = new DashboardServer(port);
            await server.StartAsync();

            for (int i = 0; i < 3; i++) server.Broadcast(Frame(i));

            // Fresh connection: history bundle first (oldest-first), then the
            // most recent full frame (the bundle-tail duplicate the client
            // pops by timestamp), then live frames.
            using (var ws = await Connect(port))
            {
                var m1 = await ReceiveJson(ws);
                Assert.Equal("history", m1.RootElement.GetProperty("type").GetString());
                var points = m1.RootElement.GetProperty("points");
                Assert.Equal(3, points.GetArrayLength());
                Assert.Equal(0, points[0].GetProperty("fw").GetDouble());
                Assert.Equal(2, points[2].GetProperty("fw").GetDouble());

                var m2 = await ReceiveJson(ws);
                Assert.False(m2.RootElement.TryGetProperty("type", out _));
                Assert.Equal(2, m2.RootElement
                    .GetProperty("consensusFreshnessWeighted").GetDouble());

                server.Broadcast(Frame(3));
                var m3 = await ReceiveJson(ws);
                Assert.Equal(3, m3.RootElement
                    .GetProperty("consensusFreshnessWeighted").GetDouble());
            }

            // Hard drop, more data, reconnect: the grown buffer is replayed —
            // the gap is patched from the server's retained history.
            server.Broadcast(Frame(4));
            using (var ws = await Connect(port))
            {
                var m1 = await ReceiveJson(ws);
                var points = m1.RootElement.GetProperty("points");
                Assert.Equal(5, points.GetArrayLength());
                Assert.Equal(4, points[4].GetProperty("fw").GetDouble());
            }
        }

        [Fact]
        public async Task Bootstrap_Seam_Has_No_Gap_Under_Concurrent_Broadcasts()
        {
            var port = FreePort();
            await using var server = new DashboardServer(port);
            await server.StartAsync();

            long counter = 0;
            using var stopBroadcasting = new CancellationTokenSource();
            var broadcaster = Task.Run(async () =>
            {
                while (!stopBroadcasting.IsCancellationRequested)
                {
                    server.Broadcast(Frame(Interlocked.Increment(ref counter)));
                    await Task.Delay(5);
                }
            });

            try
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    using var ws = await Connect(port);
                    var m1 = await ReceiveJson(ws);
                    Assert.Equal("history",
                        m1.RootElement.GetProperty("type").GetString());
                    var points = m1.RootElement.GetProperty("points");
                    var bundleTail = points[points.GetArrayLength() - 1]
                        .GetProperty("fw").GetDouble();

                    // Frames after the bundle: duplicates of the tail are fine
                    // (the client pops them); otherwise values must advance
                    // without skipping — a skip would be a chart gap the
                    // client cannot patch.
                    var expectedNext = bundleTail;
                    for (int i = 0; i < 10; i++)
                    {
                        var frame = await ReceiveJson(ws);
                        var fw = frame.RootElement
                            .GetProperty("consensusFreshnessWeighted").GetDouble();
                        Assert.True(fw == expectedNext || fw == expectedNext + 1,
                            $"seam gap: after {expectedNext} came {fw}");
                        expectedNext = fw;
                    }
                }
            }
            finally
            {
                stopBroadcasting.Cancel();
                await broadcaster;
            }
        }

        [Fact]
        public async Task Stalled_Client_Sheds_Frames_Without_Affecting_Others()
        {
            var port = FreePort();
            await using var server = new DashboardServer(port);
            await server.StartAsync();

            server.Broadcast(Frame(0));

            // A client that never reads: kernel buffers fill, its writer task
            // blocks mid-send, its bounded outbox fills, and further frames
            // for it are shed — observably, and without touching Broadcast.
            using var stalled = await Connect(port);
            var deadline = Stopwatch.StartNew();
            double fw = 0;
            while (server.ShedFrameCount == 0
                   && deadline.Elapsed < TimeSpan.FromSeconds(10))
                server.Broadcast(Frame(++fw, indicators: 300));   // ~130 KB frames

            Assert.True(server.ShedFrameCount > 0,
                "a never-reading client must eventually shed frames");

            // A healthy client on the same server is unaffected: bootstrap
            // works and a fresh broadcast reaches it promptly.
            using var healthy = await Connect(port);
            var m1 = await ReceiveJson(healthy);
            Assert.Equal("history", m1.RootElement.GetProperty("type").GetString());
            await ReceiveJson(healthy);   // last-frame replay

            server.Broadcast(Frame(99_999));
            JsonDocument live;
            do { live = await ReceiveJson(healthy); }
            while (live.RootElement.TryGetProperty("type", out _)
                   || live.RootElement.GetProperty("consensusFreshnessWeighted").GetDouble() < 99_999);
            Assert.Equal(99_999, live.RootElement
                .GetProperty("consensusFreshnessWeighted").GetDouble());
        }
    }
}
