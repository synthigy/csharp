using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    /// <summary>Seconds-bounded endurance: concurrency, churn and reconnect storms stay healthy; the slow soak lives in CI policy, not here.</summary>
    [Collection("env")]
    public class StressTests : IDisposable
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        public StressTests()
        {
            SynthigyClient.InitialBackoff = TimeSpan.FromMilliseconds(20);
            SynthigyClient.RefreshCoalesce = TimeSpan.FromMilliseconds(10);
        }

        public void Dispose()
        {
            SynthigyClient.InitialBackoff = TimeSpan.FromSeconds(1);
            SynthigyClient.RefreshCoalesce = TimeSpan.FromMilliseconds(50);
        }

        static async Task<WatchEvent> Next(IAsyncEnumerator<WatchEvent> e)
        {
            var move = e.MoveNextAsync().AsTask();
            if (await Task.WhenAny(move, Task.Delay(Wait)) != move) throw new TimeoutException("no event");
            Assert.True(await move, "the stream ended");
            return e.Current;
        }

        [Fact]
        public async Task ConcurrentCallsAllLand()
        {
            var stub = new Stub();
            stub.Fallback = s =>
            {
                var op = s.Json!["operations"]![0]!["op"]!.GetValue<string>();
                return Stub.Response(200, Stub.Ok("search".Equals(op) ? "[]" : "true"));
            };
            var c = stub.Client();
            var failures = new ConcurrentQueue<string>();
            var tasks = new List<Task>();
            for (var n = 0; n < 64; n++)
                tasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        for (var k = 0; k < 25; k++)
                        {
                            await c.SearchAsync("movie");
                            await c.SyncAsync("movie", new { xid = Xid.New(), title = "t" + n });
                        }
                    }
                    catch (Exception e) { failures.Enqueue(e.ToString()); }
                }));
            var all = Task.WhenAll(tasks);
            var done = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30)));
            Assert.True(done == all, "calls did not finish in time");
            Assert.Empty(failures);
            lock (stub.Requests) Assert.Equal(64 * 25 * 2, stub.Requests.Count);
            c.Dispose();
        }

        [Fact]
        public async Task WatchChurnKeepsTheClientHealthy()
        {
            var engine = new Engine();
            var c = engine.Client();
            for (var i = 0; i < 30; i++)
            {
                using var h = c.Watch(new WatchInterest { Records = new[] { "c" + i } });
                if (i % 5 == 0)
                {
                    engine.NextSet();
                    await h.Subscribed.WaitAsync(Wait);
                }
            }
            while (engine.Opened.TryTake(out _)) { }
            while (engine.SubscriptionSets.TryTake(out _)) { }
            using var last = c.Watch(new WatchInterest { Records = new[] { "final" } });
            await using var events = last.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            engine.NextSet();
            await last.Subscribed.WaitAsync(Wait);
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"final\",\"before\":{},\"after\":{},\"ts\":\"t1\"}");
            Assert.Equal("final", (await Next(events)).Record);
            c.Dispose();
        }

        [Fact]
        public async Task AReconnectStormLosesNothing()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r1" } });
            await using var events = w.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            var delivered = 0;
            for (var i = 1; i <= 25; i++)
            {
                pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"before\":{},\"after\":{},\"ts\":\"t" + i + "\"}");
                while (true)
                {
                    var ev = await Next(events);
                    if (ev.Type == "record/update")
                    {
                        Assert.Equal("t" + i, ev.Ts);
                        delivered++;
                        break;
                    }
                }
                pipe.End();
                pipe = engine.NextStream();
            }
            Assert.Equal(25, delivered);
            c.Dispose();
        }
    }
}
