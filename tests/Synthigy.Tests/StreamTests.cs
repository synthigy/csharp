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
        public async Task AHeldLiveEventTheReplayAlreadyDeliveredIsSkipped()
        {
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                release.Wait(Wait);
                return "{\"result\":[{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"x\",\"ts\":\"t5\",\"txid\":\"x9\"}]}";
            });
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1" } });
            pipe.End();
            var next = engine.NextStream();
            engine.NextSet();
            next.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"after\":{},\"ts\":\"t5\",\"txid\":\"x9\"}");
            next.Event("{\"type\":\"record/insert\",\"record-xid\":\"r1\",\"after\":{},\"ts\":\"t6\",\"txid\":\"x10\"}");
            await Task.Delay(100);
            release.Set();
            Assert.True((await Next(events)).FromBackfill);
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            var live = await Next(events);
            Assert.Equal(("record/insert", "t6"), (live.Type, live.Ts));
            w.Dispose();
        }

        [Fact]
        public async Task ABackfillReadsPastTheClientClock()
        {
            string? to = null;
            var engine = BackfillEngine(q =>
            {
                to = q["opts"]!["between"]![1]!.GetValue<string>();
                return "{\"result\":[]}";
            });
            var c = engine.Client();
            await c.BackfillRowsAsync(new[] { "r1" }, "t1", 7, CancellationToken.None);
            Assert.True(DateTime.Parse(to!, null, System.Globalization.DateTimeStyles.RoundtripKind) > DateTime.UtcNow.AddMinutes(30));
            c.Dispose();
        }

        [Fact]
        public async Task AStuckHistoryReadAddsNothingAndReturnsWithinThePageBudget()
        {
            var engine = BackfillEngine(_ =>
            {
                Thread.Sleep(60000);
                return "{}";
            });
            var prev = SynthigyClient.BackfillPageMillis;
            SynthigyClient.BackfillPageMillis = TimeSpan.FromMilliseconds(300);
            try
            {
                var c = engine.Client();
                var started = DateTime.UtcNow;
                var rows = await c.BackfillRowsAsync(new[] { "r1", "r2" }, "t1", 7, CancellationToken.None);
                Assert.Empty(rows);
                Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000);
                c.Dispose();
            }
            finally
            {
                SynthigyClient.BackfillPageMillis = prev;
            }
        }

        [Fact]
        public async Task AStuckSecondBatchEndsTheWholeReplayWithinOneBudget()
        {
            var engine = BackfillEngine(q =>
            {
                if (q["opts"]!["record-xid"]!.GetValue<string>() == "r9")
                {
                    Thread.Sleep(60000);
                    return "{}";
                }
                return "{\"result\":[{\"recordXid\":\"" + q["opts"]!["record-xid"]!.GetValue<string>() + "\",\"op\":\"change\",\"attributeXid\":\"A1\",\"value\":\"x\",\"ts\":\"t2\"}]}";
            });
            var prev = SynthigyClient.BackfillPageMillis;
            SynthigyClient.BackfillPageMillis = TimeSpan.FromMilliseconds(300);
            try
            {
                var c = engine.Client();
                var started = DateTime.UtcNow;
                var rows = await c.BackfillRowsAsync(new[] { "r1", "r2", "r3", "r4", "r5", "r6", "r7", "r8", "r9" }, "t1", 7, CancellationToken.None);
                // batch 1 (r1..r8) answers instantly; r9 sleeps 60s and the whole-replay budget ends it
                Assert.Equal(8, rows.Count);
                Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 5000, "one budget for the whole replay, not one per batch");
                c.Dispose();
            }
            finally
            {
                SynthigyClient.BackfillPageMillis = prev;
            }
        }

        [Fact]
        public async Task ADropDuringAReplayHoldsWhatFollowsItAndReplaysItsOwnGap()
        {
            var release = new SemaphoreSlim(0);
            var froms = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var engine = BackfillEngine(q =>
            {
                var body = q.ToJsonString();
                froms.Enqueue(body.Contains("t15") ? "t15" : body.Contains("t10") ? "t10" : body);
                release.Wait(Wait);
                return "{\"result\":[]}";
            });
            var c = engine.Client();
            var w = c.Watch(new WatchInterest { Records = new[] { "u1" } }, new WatchOptions { Backfill = true });
            var events = w.Events().GetAsyncEnumerator();
            engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            WatchEvent Update(string x, string ts) => new WatchEvent { Type = "record/update", Record = x, Ts = ts };
            w.PushEvent(Update("a", "t10"));
            Assert.Equal("a", (await Next(events)).Record);
            w.BeginResume();
            w.PushSentinel(new WatchEvent { Type = "connection/resumed" });
            w.PushEvent(Update("b", "t15"));
            w.BeginResume();
            w.PushEvent(Update("c", "t20"));
            w.PushSentinel(new WatchEvent { Type = "connection/resumed" });
            release.Release();
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            Assert.Equal("b", (await Next(events)).Record);
            await Task.Delay(200);
            release.Release();
            Assert.Equal("connection/resumed", (await Next(events)).Type);
            Assert.Equal("c", (await Next(events)).Record);
            Assert.Equal(new[] { "t10", "t15" }, froms.ToArray());
            w.Dispose();
            c.Dispose();
        }

        [Fact]
        public async Task ASlowReplayDropsTheOldestHeldEventsPastTheLimit()
        {
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                release.Wait(Wait);
                return "{\"result\":[]}";
            });
            var prev = WatchHandle.HeldLimit;
            WatchHandle.HeldLimit = 5;
            try
            {
                var c = engine.Client();
                var w = c.Watch(new WatchInterest { Records = new[] { "r1", "r2", "r3", "r4", "r5", "r6", "r7" } }, new WatchOptions { Backfill = true, BackfillLimit = 7 });
                var events = w.Events().GetAsyncEnumerator();
                var pipe = engine.NextStream();
                engine.NextSet();
                await w.Subscribed.WaitAsync(Wait);
                pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"after\":{},\"ts\":\"t1\"}");
                Assert.Equal("t1", (await Next(events)).Ts);
                pipe.End();
                var next = engine.NextStream();
                engine.NextSet();
                for (var i = 1; i <= 7; i++)
                    next.Event("{\"type\":\"record/update\",\"record-xid\":\"r" + i + "\",\"after\":{},\"ts\":\"t" + (10 + i) + "\"}");
                await Task.Delay(300);
                release.Set();
                var resumed = await Next(events);
                Assert.Equal(("connection/resumed", 2), (resumed.Type, resumed.HeldDropped));
                Assert.Equal("r3", (await Next(events)).Record);
                Assert.Equal("r4", (await Next(events)).Record);
                Assert.Equal("r5", (await Next(events)).Record);
                Assert.Equal("r6", (await Next(events)).Record);
                Assert.Equal("r7", (await Next(events)).Record);
                w.Dispose();
                c.Dispose();
            }
            finally
            {
                WatchHandle.HeldLimit = prev;
            }
        }

        [Fact]
        public async Task AHeldSentinelSurvivesTheLimit()
        {
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                started.Set();
                release.Wait(Wait);
                return "{\"result\":[]}";
            });
            var prev = WatchHandle.HeldLimit;
            WatchHandle.HeldLimit = 5;
            try
            {
                var c = engine.Client();
                var w = c.Watch(new WatchInterest { Records = new[] { "r1", "r2", "r3", "r4", "r5", "r6", "r7" } }, new WatchOptions { Backfill = true, BackfillLimit = 7 });
                var events = w.Events().GetAsyncEnumerator();
                var pipe = engine.NextStream();
                engine.NextSet();
                await w.Subscribed.WaitAsync(Wait);
                pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"after\":{},\"ts\":\"t1\"}");
                Assert.Equal("t1", (await Next(events)).Ts);
                pipe.End();
                var next = engine.NextStream();
                engine.NextSet();
                Assert.True(started.Wait(Wait));
                w.PushSentinel(new WatchEvent { Type = "records/unreadable", Sid = "sa", Code = "RECORD_NOT_READABLE", Records = new List<string> { "r1" } });
                for (var i = 1; i <= 7; i++)
                    next.Event("{\"type\":\"record/update\",\"record-xid\":\"r" + i + "\",\"after\":{},\"ts\":\"t" + (10 + i) + "\"}");
                await Task.Delay(300);
                release.Set();
                Assert.Equal("connection/resumed", (await Next(events)).Type);
                Assert.Equal("records/unreadable", (await Next(events)).Type);
                Assert.Equal("r4", (await Next(events)).Record);
                Assert.Equal("r5", (await Next(events)).Record);
                Assert.Equal("r6", (await Next(events)).Record);
                Assert.Equal("r7", (await Next(events)).Record);
                w.Dispose();
                c.Dispose();
            }
            finally
            {
                WatchHandle.HeldLimit = prev;
            }
        }

        [Fact]
        public async Task SessionEndedIsNeverParkedBehindAReplay()
        {
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                started.Set();
                release.Wait(Wait);
                return "{\"result\":[]}";
            });
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1" }, ActingSession = "sa" });
            pipe.End();
            var next = engine.NextStream();
            engine.NextSet();
            Assert.True(started.Wait(Wait));
            next.Event("{\"type\":\"session/ended\",\"sid\":\"sa\"}");
            await Task.Delay(300);
            release.Set();
            Assert.Equal("session/ended", (await Next(events)).Type);
            Assert.False(await events.MoveNextAsync().AsTask().WaitAsync(Wait));
            w.Dispose();
        }

        [Fact]
        public async Task SessionEndedComesAfterTheSentinelsHeldBehindAReplay()
        {
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            var engine = BackfillEngine(_ =>
            {
                started.Set();
                release.Wait(Wait);
                return "{\"result\":[]}";
            });
            var (_, w, events, pipe) = await Backfilling(engine, new WatchInterest { Records = new[] { "r1" }, ActingSession = "sa" });
            pipe.End();
            var next = engine.NextStream();
            engine.NextSet();
            Assert.True(started.Wait(Wait));
            w.PushSentinel(new WatchEvent { Type = "records/unreadable" });
            next.Event("{\"type\":\"session/ended\",\"sid\":\"sa\"}");
            await Task.Delay(300);
            release.Set();
            Assert.Equal("records/unreadable", (await Next(events)).Type);
            Assert.Equal("session/ended", (await Next(events)).Type);
            Assert.False(await events.MoveNextAsync().AsTask().WaitAsync(Wait));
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
                "{\"recordXid\":\"r1\",\"op\":\"change\",\"attributeXid\":\"A2\",\"value\":2,\"ts\":\"t3\",\"actor\":\"u1\"}",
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
