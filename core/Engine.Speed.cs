using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Ferry.Core;

/// <summary>Measures how fast data really moves to each device over each connection. Nothing is saved on either side.</summary>
public sealed partial class Engine
{
    static readonly TimeSpan TestLength = TimeSpan.FromSeconds(3), WarmUp = TimeSpan.FromMilliseconds(500), TestLimit = TimeSpan.FromSeconds(15);

    sealed record SpeedReply(double BitsPerSecond);

    sealed class SpeedRow
    {
        public required Peer Peer { get; init; }
        public required Route Route { get; init; }
        /// <summary>waiting, running, done or failed</summary>
        public string State = "waiting";
        public double Speed;
        public string? Error;
    }

    sealed class SpeedRun
    {
        public required List<SpeedRow> Rows { get; init; }
        public readonly CancellationTokenSource Cts = new();
        public bool Running = true;
    }

    readonly SemaphoreSlim _receivingTest = new(1);
    SpeedRun? _speedRun;

    /// <summary>The kind of connection to use first, or null for the fastest.</summary>
    public string? Preferred { get; set; }

    /// <summary>Tests the given devices, or every online one if none are given. Connections take turns so they don't slow each other down.</summary>
    public void StartSpeedTest(IReadOnlyCollection<string> peerIds)
    {
        if (_speedRun is { Running: true }) return;
        if (Busy) throw new InvalidOperationException("Wait for current transfers to finish, so the result is accurate.");
        var local = Network.Local();
        var rows = _peers.Values.Where(p => peerIds.Count == 0 || peerIds.Contains(p.Id)).OrderBy(p => p.Name)
            .SelectMany(p => p.Routes(local).DistinctBy(r => r.Kind).Select(r => new SpeedRow { Peer = p, Route = r })).ToList();
        if (rows.Count == 0) throw new InvalidOperationException("Open Ferry on another PC first, so there's something to test with.");
        var run = _speedRun = new SpeedRun { Rows = rows };
        _ = Task.Run(() => RunSpeedTest(run));
    }

    public void StopSpeedTest() => _speedRun?.Cts.Cancel();

    async Task RunSpeedTest(SpeedRun run)
    {
        try
        {
            foreach (var row in run.Rows)
            {
                if (run.Cts.IsCancellationRequested) break;
                row.State = "running";
                try
                {
                    row.Speed = await Measure(row, run.Cts.Token);
                    row.Peer.Measured(row.Route, (long)row.Speed);
                    row.State = "done";
                }
                catch (FatalException e) { (row.State, row.Error) = ("failed", e.Message); }
                catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
                {
                    (row.State, row.Error) = ("failed", run.Cts.IsCancellationRequested ? "Stopped" : "Didn't respond");
                    if (!run.Cts.IsCancellationRequested) row.Peer.Failed(row.Route);
                }
            }
        }
        finally
        {
            foreach (var row in run.Rows.Where(r => r.State == "waiting")) (row.State, row.Error) = ("failed", "Stopped");
            run.Running = false;
        }
    }

    async Task<double> Measure(SpeedRow row, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TestLimit);
        using var client = Client(row.Peer.Id, from: row.Route.Local);
        var block = RandomNumberGenerator.GetBytes(ChunkSize);
        var content = new StreamedContent(async output =>
        {
            var clock = Stopwatch.StartNew();
            var (sent, lastSent, lastTime) = (0L, 0L, 0.0);
            while (clock.Elapsed < TestLength)
            {
                await output.WriteAsync(block, limit.Token);
                sent += block.Length;
                var now = clock.Elapsed.TotalSeconds;
                if (now - lastTime < 0.15) continue;
                // Only for the moving needle; the final figure comes from the receiving end.
                var current = (sent - lastSent) * 8 / (now - lastTime);
                row.Speed = row.Speed == 0 ? current : row.Speed * 0.6 + current * 0.4;
                (lastSent, lastTime) = (sent, now);
            }
        });
        using var response = await client.PostAsync($"https://{row.Route.End}/speed", content, limit.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new FatalException("Needs the newest Ferry on that PC");
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable) throw new FatalException("Busy with another test");
        response.EnsureSuccessStatusCode();
        var reply = await response.Content.ReadFromJsonAsync<SpeedReply>(limit.Token);
        return reply is { BitsPerSecond: > 0 and < 1e13 } ? reply.BitsPerSecond : throw new IOException("bad result");
    }

    /// <summary>Counts and discards test data. One test at a time, and never for long, as any device on the network can ask.</summary>
    async Task HandleSpeed(HttpContext c)
    {
        if (!await _receivingTest.WaitAsync(0)) { c.Response.StatusCode = 503; return; }
        try
        {
            c.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted, _stop.Token);
            limit.CancelAfter(TestLimit);
            var buffer = new byte[ChunkSize];
            var clock = Stopwatch.StartNew();
            long total = 0, warmBytes = 0;
            TimeSpan warmTime = default, last = default;
            int n;
            while ((n = await c.Request.Body.ReadAsync(buffer, limit.Token)) > 0)
            {
                total += n;
                last = clock.Elapsed;
                // Connections take a moment to reach full speed; measure after that.
                if (warmTime == default && last > WarmUp) (warmTime, warmBytes) = (last, total);
            }
            var seconds = (last - warmTime).TotalSeconds;
            await c.Response.WriteAsJsonAsync(new SpeedReply(seconds > 0 ? (total - warmBytes) * 8 / seconds : 0));
        }
        finally { _receivingTest.Release(); }
    }

    object? DescribeSpeedTest() => _speedRun is not { } run ? null : new
    {
        run.Running,
        Rows = run.Rows.Select((r, i) => new { Id = i.ToString(), Device = r.Peer.Name, r.Route.Kind, r.State, Speed = (long)r.Speed, r.Error }),
    };

    sealed class StreamedContent(Func<Stream, Task> write) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => write(stream);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
