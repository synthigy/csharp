using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class WatchTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        public WatchTests()
        {
            SynthigyClient.InitialBackoff = TimeSpan.FromMilliseconds(20);
            SynthigyClient.RefreshCoalesce = TimeSpan.FromMilliseconds(10);
        }

        static async Task<T> Next<T>(IAsyncEnumerator<T> e)
        {
            var move = e.MoveNextAsync().AsTask();
            if (await Task.WhenAny(move, Task.Delay(Wait)) != move) throw new TimeoutException("no event");
            Assert.True(await move, "the stream ended");
            return e.Current;
        }

        [Fact]
        public async Task ListenOpensParsesAndResumesFromTheLastEventId()
        {
            var engine = new Engine();
            using var cts = new CancellationTokenSource(Wait);
            var events = engine.Client().ListenAsync(cts.Token).GetAsyncEnumerator();
            var first = Next(events);
            var pipe = engine.NextStream();
            Assert.Equal("sse/open", (await first).Type);
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"before\":{\"title\":\"A\"},\"after\":{\"title\":\"B\"}}", id: "41");
            var ev = await Next(events);
            Assert.Equal(("record/update", "r1", "B"), (ev.Type, ev.RecordXid, ev.After!["title"]!.GetValue<string>()));
            pipe.End();
            Assert.Equal("sse/close", (await Next(events)).Type);
            var reopened = Next(events);
            engine.NextStream();
            Assert.Equal("sse/open", (await reopened).Type);
            lock (engine.LastEventIds) Assert.Equal(new[] { "", "41" }, engine.LastEventIds);
            cts.Cancel();
        }

        [Fact]
        public async Task ARefusedStreamStopsWithTheEnginesError()
        {
            var engine = new Engine { OnEvents = () => Stub.Response(403, "{\"error\":{\"message\":\"no events for you\",\"code\":\"ENTITY_FORBIDDEN\",\"doc\":\"errors/entity_access\"}}") };
            using var cts = new CancellationTokenSource(Wait);
            var e = await Assert.ThrowsAsync<SynthigyException>(async () =>
            {
                await foreach (var _ in engine.Client().ListenAsync(cts.Token)) { }
            });
            Assert.Equal(("ENTITY_FORBIDDEN", "errors/entity_access", 403), (e.Code, e.Doc, e.Status));
            lock (engine.LastEventIds) Assert.Single(engine.LastEventIds);
        }

        [Fact]
        public async Task AWatchSubscribesTheUnionAndGetsOnlyItsEvents()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r1" }, Entities = new[] { "movie" } });
            var events = w.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            var set = engine.NextSet();
            Assert.Equal("[{\"type\":\"data\",\"records\":[\"r1\"]},{\"type\":\"entity\",\"entities\":[\"movie\"]},{\"type\":\"runtime-model\"}]",
                set["subscriptions"]!.ToJsonString());
            await w.Subscribed.WaitAsync(Wait);
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"other\",\"after\":{}}");
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"before\":{\"title\":\"A\",\"year\":1},\"after\":{\"title\":\"B\",\"year\":1},\"actor\":\"u1\"}");
            var ev = await Next(events);
            Assert.Equal(("record/update", "r1", "u1"), (ev.Type, ev.Record, ev.Actor));
            Assert.Equal(new[] { "title" }, ev.Changed);
            pipe.Event("{\"type\":\"entity/touched\",\"entity\":\"actor\"}");
            pipe.Event("{\"type\":\"entity/touched\",\"entity\":\"movie\"}");
            var touched = await Next(events);
            Assert.Equal(("entity/touched", "movie"), (touched.Type, touched.Entity));
        }

        [Fact]
        public async Task TwoWatchesShareOneStreamAndOneSet()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var a = c.Watch(new WatchInterest { Records = new[] { "a" } });
            engine.NextStream();
            engine.NextSet();
            await a.Subscribed.WaitAsync(Wait);
            using var b = c.Watch(new WatchInterest { Records = new[] { "b" } });
            var set = engine.NextSet();
            Assert.Equal("[\"a\",\"b\"]", set["subscriptions"]![0]!["records"]!.ToJsonString());
            Assert.Empty(engine.Opened);
        }

        [Fact]
        public async Task AWatchOnEveryOpKeepsTheFilterOff()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var a = c.Watch(new WatchInterest { Records = new[] { "a" }, Ops = new[] { "insert" } });
            engine.NextStream();
            var first = engine.NextSet();
            Assert.Equal("[\"insert\"]", first["subscriptions"]![0]!["operations"]!.ToJsonString());
            await a.Subscribed.WaitAsync(Wait);
            using var b = c.Watch(new WatchInterest { Records = new[] { "b" } });
            var set = engine.NextSet();
            Assert.Null(set["subscriptions"]![0]!["operations"]);
        }

        [Fact]
        public async Task ARefusedSubscriptionReachesTheWatchWithItsError()
        {
            var engine = new Engine { OnSubscriptionSet = _ => Stub.Response(403, "{\"error\":{\"message\":\"not yours\",\"code\":\"ROW_FORBIDDEN\",\"rule\":\"row_access\"}}") };
            using var w = engine.Client().Watch(new WatchInterest { Records = new[] { "r1" } });
            var events = w.Events().GetAsyncEnumerator();
            engine.NextStream();
            var ev = await Next(events);
            Assert.Equal("subscription/rejected", ev.Type);
            var e = Assert.IsType<SynthigyException>(ev.Error);
            Assert.Equal(("ROW_FORBIDDEN", "row_access"), (e.Code, e.Rule));
            await w.Subscribed.WaitAsync(Wait);
        }

        [Fact]
        public void PendingUpdatesOnOneRecordCoalesce()
        {
            var buf2 = new CoalesceBuffer("coalesce", 100);
            buf2.Push(new WatchEvent { Type = "record/update", Record = "r", Before = new JsonObject { ["v"] = 1 }, Changed = new List<string> { "v" } });
            buf2.Push(new WatchEvent { Type = "record/update", Record = "r", Before = new JsonObject { ["v"] = 2 }, Changed = new List<string> { "w" } });
            buf2.Push(new WatchEvent { Type = "record/delete", Record = "s" });
            buf2.Push(new WatchEvent { Type = "record/update", Record = "s" });
            var all = Drain(buf2, 2);
            Assert.Equal(1, all[0].Before!["v"]!.GetValue<int>());
            Assert.Equal(new[] { "v", "w" }, all[0].Changed);
            Assert.Equal("record/delete", all[1].Type);
        }

        static List<WatchEvent> Drain(CoalesceBuffer buf, int n)
        {
            var e = buf.ReadAllAsync().GetAsyncEnumerator();
            var out_ = new List<WatchEvent>();
            for (var i = 0; i < n; i++)
            {
                Assert.True(e.MoveNextAsync().AsTask().Wait(Wait));
                out_.Add(e.Current);
            }
            return out_;
        }

        [Fact]
        public async Task ALiveQueryReRunsAndDiffs()
        {
            var title = "Alien";
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"xid\":\"m1\",\"title\":\"" + Volatile.Read(ref title) + "\"}]") };
            var c = engine.Client();
            var open = c.WatchQueryAsync("movie", null, Selection.Fields("xid", "title"));
            var pipe = engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            Assert.Equal("Alien", q.Initial[0]["title"]!.GetValue<string>());
            var set = engine.SubscriptionSets.ToArray().Last();
            Assert.Contains("m1", set.ToJsonString());
            var events = q.Events().GetAsyncEnumerator();
            Volatile.Write(ref title, "Aliens");
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"m1\",\"after\":{\"title\":\"Aliens\"},\"txid\":\"tx9\"}");
            var ev = await Next(events);
            Assert.Equal(("query/changed", "m1", "tx9"), (ev.Type, ev.Record, ev.Txid));
            Assert.Equal(new[] { "title" }, ev.Changed);
            Assert.Equal("Aliens", q.List<Movie>().Single().Title);
        }

        [Fact]
        public async Task AnSqlTemplateWatchNeedsItsEntities()
        {
            var e = await Assert.ThrowsAsync<SynthigyException>(() => new Engine().Client().WatchSqlTemplateAsync("SELECT 1", null, Array.Empty<string>()));
            Assert.Equal("INVALID_INTEREST", e.Code);
            var x = await Assert.ThrowsAsync<SynthigyException>(() => new Engine().Client().WatchQueryXsqlAsync("movie\n  title"));
            Assert.Equal("INVALID_INTEREST", x.Code);
        }
    }
}
