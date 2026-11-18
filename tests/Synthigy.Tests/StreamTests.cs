using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class StreamTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        public StreamTests()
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

        static async Task Until(Func<bool> condition)
        {
            var end = DateTime.UtcNow + Wait;
            while (!condition())
            {
                if (DateTime.UtcNow > end) throw new TimeoutException("condition never held");
                await Task.Delay(5);
            }
        }

        static string StreamOfSet(JsonObject set) => set["stream"]?.GetValue<string>() ?? "";

        static HttpResponseMessage NotFound() => Stub.Response(400, "{\"error\":{\"message\":\"no such stream\",\"code\":\"STREAM_NOT_FOUND\"}}");

        [Fact]
        public async Task EveryConnectionGetsAFreshStreamId()
        {
            var engine = new Engine();
            using var cts = new CancellationTokenSource(Wait);
            var events = engine.Client().ListenAsync(cts.Token).GetAsyncEnumerator();
            var first = Next(events);
            var pipe = engine.NextStream();
            var open = await first;
            Assert.Matches(new Regex("^[0-9a-f]{32}$"), open.Stream);
            Assert.Equal(open.Stream, engine.StreamOf(0));
            pipe.End();
            var closed = await Next(events);
            Assert.Equal(("sse/close", open.Stream), (closed.Type, closed.Stream));
            var reopened = Next(events);
            engine.NextStream();
            var again = await reopened;
            Assert.Equal(again.Stream, engine.StreamOf(1));
            Assert.NotEqual(open.Stream, again.Stream);
            cts.Cancel();
        }

        [Fact]
        public async Task EverySubscriptionPostNamesTheCurrentStream()
        {
            var engine = new Engine();
            using var w = engine.Client().Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            Assert.Equal(engine.StreamOf(0), StreamOfSet(engine.NextSet()));
            await w.Subscribed.WaitAsync(Wait);
            pipe.End();
            engine.NextStream();
            Assert.Equal(engine.StreamOf(1), StreamOfSet(engine.NextSet()));
        }

        [Fact]
        public async Task AnEndedSessionSubscribesNothingUntilTheNextOpen()
        {
            var connecting = new ManualResetEventSlim(false);
            var hold = new ManualResetEventSlim(false);
            var engine = new Engine();
            var c = engine.Client();
            using var w1 = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            engine.NextSet();
            await w1.Subscribed.WaitAsync(Wait);
            engine.OnEvents = () =>
            {
                connecting.Set();
                hold.Wait(Wait);
                return Stub.Response(503, "");
            };
            pipe.End();
            Assert.True(connecting.Wait(Wait));
            await Until(() => c.Multiplexer().StreamId == null);
            using var w2 = c.Watch(new WatchInterest { Records = new[] { "r" } });
            await Task.Delay(150);
            Assert.False(w2.Subscribed.IsCompleted);
            Assert.Empty(engine.SubscriptionSets);
            engine.OnEvents = null;
            hold.Set();
            engine.NextStream();
            Assert.Equal(engine.StreamOf(2), StreamOfSet(engine.NextSet()));
            await w2.Subscribed.WaitAsync(Wait);
        }

        [Fact]
        public async Task APostThatOutlivesItsSessionSubscribesNothing()
        {
            var connecting = new ManualResetEventSlim(false);
            var hold = new ManualResetEventSlim(false);
            var posting = new ManualResetEventSlim(false);
            var engine = new Engine
            {
                OnSubscriptionSet = _ =>
                {
                    posting.Wait(Wait);
                    return Stub.Response(200, "{\"ok\":true}");
                },
            };
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            Assert.Equal(engine.StreamOf(0), StreamOfSet(engine.NextSet()));
            engine.OnEvents = () =>
            {
                connecting.Set();
                hold.Wait(Wait);
                return Stub.Response(503, "");
            };
            pipe.End();
            Assert.True(connecting.Wait(Wait));
            await Until(() => c.Multiplexer().StreamId == null);
            posting.Set();
            await Task.Delay(150);
            Assert.False(w.Subscribed.IsCompleted);
            engine.OnEvents = null;
            hold.Set();
            engine.NextStream();
            Assert.Equal(engine.StreamOf(2), StreamOfSet(engine.NextSet()));
            await w.Subscribed.WaitAsync(Wait);
        }

        [Fact]
        public async Task AStaleSessionEndLeavesTheCurrentStream()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            var current = engine.StreamOf(0);
            c.Multiplexer().SessionEnded(SynthigyClient.NewStreamId());
            Assert.Equal(current, c.Multiplexer().StreamId);
            c.Multiplexer().SessionEnded(current);
            Assert.Null(c.Multiplexer().StreamId);
        }

        [Fact]
        public async Task ALateTeardownLeavesARegisteredWatchRunning()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            Assert.False(c.Multiplexer().CloseIfIdle());
            Assert.Equal(engine.StreamOf(0), c.Multiplexer().StreamId);
            pipe.End();
            engine.NextStream();
            Assert.Equal(engine.StreamOf(1), StreamOfSet(engine.NextSet()));
        }

        [Fact]
        public async Task StatusAsksAboutTheWatchStream()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            await c.SubscriptionsAsync();
            lock (engine.StatusUrls) Assert.Equal("http://engine.test/data/subscription/status?stream=" + engine.StreamOf(0), engine.StatusUrls.Single());
        }

        [Fact]
        public async Task AnUnknownStreamIsNotARefusal()
        {
            var calls = 0;
            var engine = new Engine
            {
                OnSubscriptionSet = _ => Interlocked.Increment(ref calls) == 1 ? NotFound() : Stub.Response(200, "{\"ok\":true}"),
            };
            var c = engine.Client();
            using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var events = w.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            engine.NextSet();
            await Until(() => c.Multiplexer().StreamId == null);
            await Task.Delay(50);
            Assert.False(w.Subscribed.IsCompleted);
            w.Add("s");
            await Task.Delay(100);
            Assert.Empty(engine.SubscriptionSets);
            pipe.End();
            engine.NextStream();
            var set = engine.NextSet();
            Assert.Equal(engine.StreamOf(1), StreamOfSet(set));
            Assert.Contains("\"s\"", set.ToJsonString());
            await w.Subscribed.WaitAsync(Wait);
            Assert.Equal("connection/resumed", (await Next(events)).Type);
        }

        [Fact]
        public async Task AnOldStreamsAnswerLeavesTheNewStreamAlone()
        {
            foreach (var answer in new Func<HttpResponseMessage>[] { NotFound, () => Stub.Response(200, "{\"ok\":true}") })
            {
                var gate = new ManualResetEventSlim(false);
                var calls = 0;
                var engine = new Engine
                {
                    OnSubscriptionSet = _ =>
                    {
                        if (Interlocked.Increment(ref calls) > 1) return Stub.Response(200, "{\"ok\":true}");
                        gate.Wait(Wait);
                        return answer();
                    },
                };
                var c = engine.Client();
                using var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
                var pipe = engine.NextStream();
                engine.NextSet();
                var first = engine.StreamOf(0);
                pipe.End();
                engine.NextStream();
                await Until(() => c.Multiplexer().StreamId is string s && s != first);
                gate.Set();
                Assert.Equal(engine.StreamOf(1), StreamOfSet(engine.NextSet()));
                await w.Subscribed.WaitAsync(Wait);
                Assert.Equal(engine.StreamOf(1), c.Multiplexer().StreamId);
            }
        }

        [Fact]
        public async Task ClosingTheLastWatchPostsNothing()
        {
            var engine = new Engine();
            var w = engine.Client().Watch(new WatchInterest { Records = new[] { "r" } });
            engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            w.Dispose();
            await Task.Delay(300);
            Assert.Empty(engine.SubscriptionSets);
        }

        [Fact]
        public async Task AnUnchangedUnionWithNoStreamSubscribesNothing()
        {
            var calls = 0;
            var engine = new Engine
            {
                OnSubscriptionSet = _ => Interlocked.Increment(ref calls) == 2 ? NotFound() : Stub.Response(200, "{\"ok\":true}"),
            };
            var c = engine.Client();
            using var w1 = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            engine.NextSet();
            await w1.Subscribed.WaitAsync(Wait);
            var w2 = c.Watch(new WatchInterest { Records = new[] { "s" } });
            engine.NextSet();
            await Until(() => c.Multiplexer().StreamId == null);
            w2.Dispose();
            using var w3 = c.Watch(new WatchInterest { Records = new[] { "r" } });
            await Task.Delay(150);
            Assert.False(w3.Subscribed.IsCompleted);
            Assert.Empty(engine.SubscriptionSets);
            pipe.End();
            engine.NextStream();
            Assert.Equal(engine.StreamOf(1), StreamOfSet(engine.NextSet()));
            await w3.Subscribed.WaitAsync(Wait);
        }

        [Fact]
        public async Task AClosedStreamDoesNotSubscribeTheNextWatch()
        {
            var connecting = new ManualResetEventSlim(false);
            var hold = new ManualResetEventSlim(false);
            var posting = new ManualResetEventSlim(true);
            var engine = new Engine();
            engine.OnSubscriptionSet = _ =>
            {
                posting.Wait(Wait);
                return Stub.Response(200, "{\"ok\":true}");
            };
            var c = engine.Client();
            var w1 = c.Watch(new WatchInterest { Records = new[] { "r" } });
            var pipe = engine.NextStream();
            engine.NextSet();
            await w1.Subscribed.WaitAsync(Wait);
            engine.OnEvents = () =>
            {
                connecting.Set();
                hold.Wait(Wait);
                return Stub.Response(503, "");
            };
            pipe.End();
            Assert.True(connecting.Wait(Wait));
            w1.Dispose();
            engine.OnEvents = null;
            posting.Reset();
            using var w2 = c.Watch(new WatchInterest { Records = new[] { "s" } });
            engine.NextStream();
            engine.NextSet();
            hold.Set();
            await Task.Delay(150);
            Assert.False(w2.Subscribed.IsCompleted);
            posting.Set();
            await w2.Subscribed.WaitAsync(Wait);
        }

        [Fact]
        public async Task ConnectionResumedFiresOnEveryReconnect()
        {
            var engine = new Engine();
            using var w = engine.Client().Watch(new WatchInterest { Records = new[] { "r" } });
            var events = w.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            for (var i = 0; i < 2; i++)
            {
                pipe.End();
                pipe = engine.NextStream();
                Assert.Equal("connection/resumed", (await Next(events)).Type);
            }
        }

        [Fact]
        public async Task ALiveQueryReRunsAfterAReconnect()
        {
            var title = "Alien";
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"xid\":\"m1\",\"title\":\"" + Volatile.Read(ref title) + "\"}]") };
            var open = engine.Client().WatchQueryAsync("movie", null, Selection.Fields("xid", "title"));
            var pipe = engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var events = q.Events().GetAsyncEnumerator();
            Volatile.Write(ref title, "Aliens");
            pipe.End();
            engine.NextStream();
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            var ev = await Next(events);
            Assert.Equal(("query/changed", "Aliens"), (ev.Type, ev.After!["title"]!.GetValue<string>()));
        }

        [Fact]
        public async Task AnSqlTemplateWatchReRunsAfterAReconnect()
        {
            var n = 1;
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"n\":" + Volatile.Read(ref n) + "}]") };
            var open = engine.Client().WatchSqlTemplateAsync("SELECT n", null, new[] { "movie" });
            var pipe = engine.NextStream();
            using var t = await open.WaitAsync(Wait);
            var events = t.Events().GetAsyncEnumerator();
            Volatile.Write(ref n, 2);
            pipe.End();
            engine.NextStream();
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            Assert.Equal("result/changed", (await Next(events)).Type);
            Assert.Equal(2, t.First()!["n"]!.GetValue<int>());
        }

        static Engine BackfillEngine(Func<JsonObject, string> history) => new Engine
        {
            Schema = "{\"entities\":{\"movie\":{\"xid\":\"E1\",\"xids\":{\"attributes\":{\"title\":\"A1\"}}}}}",
            OnHistory = history,
        };

        async Task<(Engine, WatchHandle, IAsyncEnumerator<WatchEvent>, EventPipe)> Backfilling(Engine engine, WatchInterest interest)
        {
            var c = engine.Client();
            await c.Multiplexer().Resolver.RefreshAsync(CancellationToken.None);
            var w = c.Watch(interest, new WatchOptions { Backfill = true, BackfillLimit = 7 });
            var events = w.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            foreach (var x in interest.Records) pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"" + x + "\",\"after\":{},\"ts\":\"t1\"}");
            foreach (var _ in interest.Records) Assert.Equal("t1", (await Next(events)).Ts);
            return (engine, w, events, pipe);
        }

        [Fact]
        public async Task ABackfillingWatchReplaysEachRecordsGapBeforeResumed()
        {
            var asked = new ConcurrentBag<JsonObject>();
            var engine = BackfillEngine(q =>
            {
                asked.Add(q);
                var x = q["opts"]!["record-xid"]!.GetValue<string>();
                return "{\"result\":[" +
                    "{\"recordXid\":\"" + x + "\",\"op\":\"insert\",\"attributeXid\":\"A1\",\"value\":\"i\",\"ts\":\"t4\"}," +
                    "{\"recordXid\":\"" + x + "\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"" + x + "-late\",\"ts\":\"t" + (x == "r1" ? "3" : "2") + "\"}," +
                    "{\"recordXid\":\"" + x + "\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"old\",\"ts\":\"t1\"}]}";
            });
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1", "r2" }, Ops = new[] { "update" } });
            pipe.End();
            engine.NextStream();
            var a = await Next(events);
            var b = await Next(events);
            Assert.Equal(("r2", "t2", "r2-late", true), (a.Record, a.Ts, a.After!["title"]!.GetValue<string>(), a.FromBackfill));
            Assert.Equal(("r1", "t3", "record/update"), (b.Record, b.Ts, b.Type));
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            Assert.Equal(new[] { "r1", "r2" }, asked.Select(q => q["opts"]!["record-xid"]!.GetValue<string>()).OrderBy(x => x));
            foreach (var q in asked)
                Assert.Equal(("t1", "entity", 7), (q["opts"]!["between"]![0]!.GetValue<string>(), q["opts"]!["track"]!.GetValue<string>(), q["opts"]!["limit"]!.GetValue<int>()));
            w.Dispose();
        }

        [Fact]
        public async Task LiveEventsDuringAReplayWaitForIt()
        {
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                release.Wait(Wait);
                return "{\"result\":[{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"missed\",\"ts\":\"t2\"}]}";
            });
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1" } });
            pipe.End();
            var next = engine.NextStream();
            engine.NextSet();
            next.Event("{\"type\":\"record/delete\",\"record-xid\":\"r1\",\"before\":{},\"ts\":\"t5\"}");
            await Task.Delay(100);
            release.Set();
            var replayed = await Next(events);
            Assert.Equal(("record/update", "t2", true), (replayed.Type, replayed.Ts, replayed.FromBackfill));
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            var live = await Next(events);
            Assert.Equal(("record/delete", "t5", false), (live.Type, live.Ts, live.FromBackfill));
            w.Dispose();
        }

        [Fact]
        public async Task AFailedReplayStillDeliversResumedAndTheHeldEvents()
        {
            var engine = BackfillEngine(_ => throw new InvalidOperationException("history down"));
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1" } });
            pipe.End();
            var next = engine.NextStream();
            next.Event("{\"type\":\"record/delete\",\"record-xid\":\"r1\",\"before\":{},\"ts\":\"t5\"}");
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            Assert.Equal("t5", (await Next(events)).Ts);
            w.Dispose();
        }

        [Fact]
        public void FoldingKeepsOneEventPerRecordAndOpAfterTheLastSeen()
        {
            var rows = new[]
            {
                "{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"x\",\"ts\":\"t2\",\"actorXid\":\"u1\"}",
                "{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A2\",\"value\":2,\"ts\":\"t3\"}",
                "{\"record-xid\":\"r1\",\"op\":\"delete\",\"attribute-xid\":\"__delete__\",\"ts\":\"t4\"}",
                "{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"seen\",\"ts\":\"t1\"}",
                "{\"recordXid\":\"other\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"y\",\"ts\":\"t5\"}",
            }.Select(r => (JsonObject)JsonNode.Parse(r)!);
            var got = SynthigyClient.FoldHistory(rows, new HashSet<string> { "r1" }, "t1");
            Assert.Equal(new[] { "record/update", "record/delete" }, got.Select(e => e.Type));
            Assert.Equal(("x", 2, "t3", "u1", true), (got[0].After!["A1"]!.GetValue<string>(), got[0].After!["A2"]!.GetValue<int>(), got[0].Ts, got[0].Actor, got[0].FromBackfill));
            Assert.Null(got[1].After);
        }
    }
}
