using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SignalConvergence.Data;
using Xunit;

namespace SignalConvergence.Tests
{
    // U3 — QuestDB persistence tier. The recorder and replay source are
    // exercised against a real in-process HTTP server standing in for
    // QuestDB's ILP (/write) and export (/exp) endpoints — same philosophy
    // as the dashboard backfill tests: the bugs these guard against live in
    // the real HTTP path, not in a mock.

    public sealed class QuestDbStub : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly object _lock = new();
        private readonly List<string> _writeBodies = new();
        private readonly List<string> _expQueries = new();

        public string BaseUrl { get; }
        public string ExpCsv { get; set; } = "";

        public IReadOnlyList<string> WriteBodies
        {
            get { lock (_lock) return _writeBodies.ToList(); }
        }

        public IReadOnlyList<string> ExpQueries
        {
            get { lock (_lock) return _expQueries.ToList(); }
        }

        private QuestDbStub(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<QuestDbStub> StartAsync()
        {
            var port = FreePort();
            var baseUrl = $"http://127.0.0.1:{port}";

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(baseUrl);
            var app = builder.Build();
            var stub = new QuestDbStub(app, baseUrl);

            app.MapPost("/write", async context =>
            {
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync();
                lock (stub._lock) stub._writeBodies.Add(body);
                context.Response.StatusCode = 204;
            });
            app.MapGet("/exp", async context =>
            {
                lock (stub._lock)
                    stub._expQueries.Add(context.Request.Query["query"].ToString());
                context.Response.ContentType = "text/csv";
                await context.Response.WriteAsync(stub.ExpCsv);
            });

            await app.StartAsync();
            return stub;
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();
    }

    public class QuestDbTickRecorderTests
    {
        private static readonly DateTime T0 =
            new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static Tick MakeTick(int i)
            => new("DEMO", 100.0 + i, T0 + TimeSpan.FromMilliseconds(100 * i));

        private static string ExpectedIlpLine(string table, int i)
        {
            var ns = (T0 + TimeSpan.FromMilliseconds(100 * i) - DateTime.UnixEpoch)
                     .Ticks * 100;
            var price = (100.0 + i).ToString("R", CultureInfo.InvariantCulture);
            return $"{table},symbol=DEMO price={price} {ns}";
        }

        [Fact]
        public async Task Flushes_Ilp_Batches_In_Order_With_Correct_Format()
        {
            await using var stub = await QuestDbStub.StartAsync();
            var recorder = new QuestDbTickRecorder(
                stub.BaseUrl, table: "tt", batchSize: 10,
                linger: TimeSpan.FromMilliseconds(50));

            for (int i = 0; i < 25; i++) recorder.Record(MakeTick(i));
            await recorder.DisposeAsync();

            Assert.Equal(25, recorder.WrittenTickCount);
            Assert.Equal(0, recorder.ShedTickCount);
            Assert.Equal(0, recorder.FailedBatchCount);

            var bodies = stub.WriteBodies;
            Assert.True(bodies.Count >= 2,
                $"expected size-triggered batching, got {bodies.Count} request(s)");

            var lines = bodies
                .SelectMany(b => b.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                .ToList();
            Assert.Equal(25, lines.Count);
            for (int i = 0; i < 25; i++)
                Assert.Equal(ExpectedIlpLine("tt", i), lines[i]);
        }

        [Fact]
        public async Task Unreachable_Database_Is_Counted_Never_Thrown()
        {
            // Nothing listens on this port: every flush fails fast. The
            // recorder must swallow, count, and keep accepting ticks.
            var recorder = new QuestDbTickRecorder(
                "http://127.0.0.1:1", batchSize: 5,
                linger: TimeSpan.FromMilliseconds(10));

            for (int i = 0; i < 20; i++) recorder.Record(MakeTick(i));
            await recorder.DisposeAsync();

            Assert.Equal(0, recorder.WrittenTickCount);
            Assert.True(recorder.FailedBatchCount >= 1);
        }

        [Fact]
        public async Task Handoff_Is_NonBlocking_And_Sheds_Oldest_Under_Backpressure()
        {
            // Tiny buffer + unreachable database: the producer must never
            // block regardless of how far the flusher falls behind.
            var recorder = new QuestDbTickRecorder(
                "http://127.0.0.1:1", batchSize: 1000,
                linger: TimeSpan.FromMilliseconds(10), capacity: 100);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 50_000; i++) recorder.Record(MakeTick(i));
            sw.Stop();
            await recorder.DisposeAsync();

            // Generous bound on purpose: proves non-blocking, not fast.
            Assert.True(sw.ElapsedMilliseconds < 5000,
                $"50k handoffs took {sw.ElapsedMilliseconds} ms");
            Assert.True(recorder.ShedTickCount > 0);
        }
    }

    public class QuestDbReplayDataSourceTests
    {
        private const string QuotedExport =
            "\"timestamp\",\"symbol\",\"price\"\n"
            + "\"2026-01-01T00:00:00.000000Z\",\"BTCUSDT\",100.5\n"
            + "\"2026-01-01T00:00:01.000000Z\",\"BTCUSDT\",101.5\n"
            + "\"2026-01-01T00:00:06.000000Z\",\"BTCUSDT\",102.5\n"
            + "\"2026-01-01T00:00:07.000000Z\",\"BTCUSDT\",103.5\n"
            + "\"2026-01-01T00:00:08.000000Z\",\"BTCUSDT\",104.5\n";

        [Fact]
        public async Task Exports_Once_Splits_Warmup_And_Streams_Remainder()
        {
            await using var stub = await QuestDbStub.StartAsync();
            stub.ExpCsv = QuotedExport;

            using var source = new QuestDbReplayDataSource(
                stub.BaseUrl, "ticks", "BTCUSDT", ReplayPacing.Fast);

            // Warmup prefix: ticks within [t0, t0+5s) — the first two rows.
            var bars = await source.GetHistoricalAsync(
                "BTCUSDT", TimeSpan.FromSeconds(5));
            Assert.Equal(2, bars.Count);
            Assert.Equal(100.5, bars[0].Close);
            Assert.Equal(101.5, bars[1].Close);

            // Remainder streams in order, nothing delivered twice.
            var ticks = new List<Tick>();
            await source.SubscribeAsync("BTCUSDT", ticks.Add,
                System.Threading.CancellationToken.None);
            Assert.Equal(new[] { 102.5, 103.5, 104.5 },
                ticks.Select(t => t.Price).ToArray());
            Assert.All(ticks, t => Assert.Equal("BTCUSDT", t.Symbol));
            Assert.Equal(3, source.EmittedTickCount);

            // One export request, filtered to the requested symbol.
            Assert.Single(stub.ExpQueries);
            Assert.Contains("WHERE symbol = 'BTCUSDT'", stub.ExpQueries[0]);
        }
    }
}
