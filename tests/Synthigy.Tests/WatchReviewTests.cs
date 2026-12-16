using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    /// <summary>The e2e review fixes: resume after re-post, deploy notices, refusal scope, names, coalescing, fold, live query.</summary>
    [Collection("env")]
    public class WatchReviewTests
    {
        public WatchReviewTests()
        {
            SynthigyClient.InitialBackoff = TimeSpan.FromMilliseconds(20);
            SynthigyClient.RefreshCoalesce = TimeSpan.FromMilliseconds(10);
        }

        internal static ChannelReader<WatchEvent> Collect(IAsyncEnumerable<WatchEvent> events)
        {
            var ch = Channel.CreateUnbounded<WatchEvent>();
            _ = Task.Run(async () =>
            {
                try { await foreach (var ev in events) ch.Writer.TryWrite(ev); }
                catch (Exception) { }
                ch.Writer.TryComplete();
            });
            return ch.Reader;
        }

        internal static async Task<WatchEvent?> Poll(ChannelReader<WatchEvent> q, int ms)
        {
            using var cts = new CancellationTokenSource(ms);
            try { return await q.ReadAsync(cts.Token); }
            catch (OperationCanceledException) { return null; }
            catch (ChannelClosedException) { return null; }
        }

        internal static async Task<WatchEvent> NextOf(ChannelReader<WatchEvent> q) =>
            await Poll(q, 5000) ?? throw new TimeoutException("no event");

        internal static async Task Until(Func<bool> condition)
        {
            var end = DateTime.UtcNow.AddSeconds(5);
            while (!condition())
            {
                if (DateTime.UtcNow > end) throw new TimeoutException("condition never held");
                await Task.Delay(5);
            }
        }

        static WatchInterest Records(params string[] xids) => new WatchInterest { Records = xids.ToList() };

        static HttpResponseMessage Refusal(string code, string? entity, string? relation)
        {
            var err = new JsonObject { ["message"] = "refused", ["code"] = code };
            if (entity != null) err["entity"] = entity;
            if (relation != null) err["relation"] = relation;
            return Stub.Response(400, new JsonObject { ["error"] = err }.ToJsonString());
        }

        [Fact]
        public async Task ResumedFollowsTheRepostAndReachesOnlyWatchesOpenAtTheDrop()
        {
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sets = 0;
            var engine = new Engine
            {
                OnSubscriptionSetAsync = async (set, ct) =>
                {
                    if (Interlocked.Increment(ref sets) == 2) await release.Task;
                    return Stub.Response(200, "{\"ok\":true}");
                },
            };
            using var c = engine.Client();
            var w = c.Watch(Records("r1"));
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            pipe.End();
            var second = engine.NextStream();
            await Until(() => Volatile.Read(ref sets) >= 2);
            second.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"ts\":\"t5\",\"after\":{\"title\":\"B\"}}");
            Assert.Null(await Poll(q, 200));
            var late = c.Watch(Records("r9"));
            var lq = Collect(late.Events());
            release.SetResult(true);
            Assert.Equal("connection/resumed", (await NextOf(q)).Type);
            Assert.Equal("record/update", (await NextOf(q)).Type);
            Assert.Null(await Poll(lq, 300));
        }

        [Fact]
        public async Task ARepostIsNotStuckBehindAPostToTheDroppedStream()
        {
            var sets = 0;
            var engine = new Engine
            {
                OnSubscriptionSetAsync = async (set, ct) =>
                {
                    if (Interlocked.Increment(ref sets) == 2) await Task.Delay(Timeout.Infinite, ct);
                    return Stub.Response(200, "{\"ok\":true}");
                },
            };
            using var c = engine.Client();
            var w = c.Watch(Records("r1"));
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            w.SetInterestInternal(Records("r1", "r2"));
            await Until(() => Volatile.Read(ref sets) >= 2);
            pipe.End();
            Assert.Equal("connection/resumed", (await NextOf(q)).Type);
        }

        [Fact]
        public async Task OneDeployAnnouncesOnce()
        {
            var engine = new Engine();
            using var c = engine.Client();
            var w = c.Watch(Records("r1"));
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            foreach (var a in new[] { "busy", "deploy", "deploy", "idle" })
            {
                pipe.Event("{\"action\":\"" + a + "\"}", name: "runtime-model");
                await Task.Delay(100);
            }
            Assert.Equal("schema/changed", (await NextOf(q)).Type);
            Assert.Null(await Poll(q, 300));
        }

        [Fact]
        public async Task ADropInsideADeployAnnouncesOnResume()
        {
            var engine = new Engine();
            using var c = engine.Client();
            var w = c.Watch(Records("r1"));
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            pipe.Event("{\"action\":\"busy\"}", name: "runtime-model");
            await Task.Delay(50);
            pipe.End();
            engine.NextStream();
            Assert.Equal("connection/resumed", (await NextOf(q)).Type);
            Assert.Equal("schema/changed", (await NextOf(q)).Type);
        }

        [Theory]
        [InlineData("movie", null, "Nope", "UNKNOWN_ENTITY", "nope", null, "nope")]
        [InlineData("user", "user.no_such", null, "UNKNOWN_RELATION", "user", "no_such", "no_such")]
        [InlineData("movie", null, "Nope", "ENTITY_NOT_READABLE", "nope", null, "nope")]
        [InlineData("user", "user.no_such", null, "RELATION_NOT_READABLE", "user", "no_such", "no_such")]
        [InlineData("user", "user.no_such", null, "INVALID_RELATION_NAME", "user", "no_such", "no_such")]
        public async Task ARefusedNameRejectsOnlyItsWatch(string goodEntity, string? badRelation, string? badEntity, string code, string entity, string? relation, string marker)
        {
            var engine = new Engine
            {
                OnSubscriptionSet = set => set.ToJsonString().Contains(marker) ? Refusal(code, entity, relation) : Stub.Response(200, "{\"ok\":true}"),
            };
            using var c = engine.Client();
            var g = c.Watch(new WatchInterest { Entities = new List<string> { goodEntity } });
            var gq = Collect(g.Events());
            engine.NextStream();
            await g.Subscribed;
            var bad = badEntity != null
                ? new WatchInterest { Entities = new List<string> { badEntity } }
                : new WatchInterest { Relations = new List<string> { badRelation! } };
            var b = c.Watch(bad);
            var bq = Collect(b.Events());
            Assert.Equal("subscription/rejected", (await NextOf(bq)).Type);
            await Until(() => !c.Multiplexer().Registered(b));
            Assert.Null(await Poll(gq, 300));
            Assert.True(c.Multiplexer().Registered(g));
        }

        [Fact]
        public async Task ANamedRefusalMatchingNoWatchReachesEveryWatch()
        {
            var refuse = 0;
            var engine = new Engine
            {
                OnSubscriptionSet = _ => Volatile.Read(ref refuse) == 1 ? Refusal("UNKNOWN_ENTITY", "ghost", null) : Stub.Response(200, "{\"ok\":true}"),
            };
            using var c = engine.Client();
            var a = c.Watch(new WatchInterest { Entities = new List<string> { "movie" } });
            var b = c.Watch(new WatchInterest { Entities = new List<string> { "actor" } });
            var aq = Collect(a.Events());
            var bq = Collect(b.Events());
            engine.NextStream();
            await a.Subscribed;
            await b.Subscribed;
            Volatile.Write(ref refuse, 1);
            a.SetInterestInternal(new WatchInterest { Entities = new List<string> { "movie", "user" } });
            Assert.Equal("subscription/rejected", (await NextOf(aq)).Type);
            Assert.Equal("subscription/rejected", (await NextOf(bq)).Type);
            Assert.True(c.Multiplexer().Registered(a) && c.Multiplexer().Registered(b));
        }

        [Fact]
        public async Task AFatalStreamErrorDuringAResumeReachesTheWatch()
        {
            var sets = 0;
            var engine = new Engine
            {
                OnSubscriptionSetAsync = async (set, ct) =>
                {
                    if (Interlocked.Increment(ref sets) == 2) await Task.Delay(Timeout.Infinite, ct);
                    return Stub.Response(200, "{\"ok\":true}");
                },
            };
            using var c = engine.Client();
            var w = c.Watch(Records("r1"));
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            pipe.End();
            var second = engine.NextStream();
            await Until(() => Volatile.Read(ref sets) >= 2);
            engine.OnEvents = () => Stub.Response(403, "{\"error\":{\"message\":\"no\",\"code\":\"ENTITY_FORBIDDEN\"}}");
            second.End();
            Assert.Equal("subscription/rejected", (await NextOf(q)).Type);
        }

        [Fact]
        public async Task ARepostRefusedByNameAfterAReconnectReachesTheWatchItEnds()
        {
            var sets = 0;
            var engine = new Engine
            {
                OnSubscriptionSet = _ => Interlocked.Increment(ref sets) == 2 ? Refusal("UNKNOWN_ENTITY", "movie", null) : Stub.Response(200, "{\"ok\":true}"),
            };
            using var c = engine.Client();
            var w = c.Watch(new WatchInterest { Entities = new List<string> { "movie" } });
            var q = Collect(w.Events());
            var pipe = engine.NextStream();
            await w.Subscribed;
            pipe.End();
            engine.NextStream();
            Assert.Equal("subscription/rejected", (await NextOf(q)).Type);
            await Until(() => !c.Multiplexer().Registered(w));
        }

        [Fact]
        public async Task ALiveQueryPostsItsEntityInTheEngineForm()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[]") };
            using var c = engine.Client();
            var open = c.WatchQueryAsync("MovieActor", null, Selection.Fields("xid"));
            engine.NextStream();
            var q = await open;
            Assert.Equal(new[] { "movieactor" }, q.Handle.Interest.Entities);
            Assert.Contains("\"movieactor\"", engine.NextSet().ToJsonString());
            q.Dispose();
        }

        [Fact]
        public void NamesTakeTheEngineForm()
        {
            var n = new WatchInterest
            {
                Entities = new List<string> { "Movie Rating", "movie-rating" },
                Relations = new List<string> { "Movie -> Actors", "Movie.Actors" },
            }.Normalized();
            Assert.Equal(new[] { "movie_rating" }, n.Entities);
            Assert.Equal(new[] { "movie.actors" }, n.Relations);
        }

        static WatchEvent Rec(string type, string xid, string key, string value) =>
            new WatchEvent { Type = type, Record = xid, After = new JsonObject { [key] = value } };

        static List<WatchEvent> Drain(CoalesceBuffer b)
        {
            b.CloseAfterDrain();
            var got = new List<WatchEvent>();
            var e = b.ReadAllAsync().GetAsyncEnumerator();
            while (e.MoveNextAsync().AsTask().Result) got.Add(e.Current);
            return got;
        }

        [Fact]
        public void AnInsertFollowedByAnUpdateStaysAnInsert()
        {
            var b = new CoalesceBuffer("coalesce", 100);
            b.Push(Rec("record/insert", "r", "title", "A"));
            var up = Rec("record/update", "r", "year", "1979");
            up.Before = new JsonObject { ["year"] = "1978" };
            b.Push(up);
            var got = Drain(b);
            Assert.Single(got);
            Assert.Equal(("record/insert", "A", "1979"), (got[0].Type, got[0].After!["title"]!.GetValue<string>(), got[0].After!["year"]!.GetValue<string>()));
            Assert.Null(got[0].Before);
        }

        [Fact]
        public void SentinelsAndReplaysAreNeverEvicted()
        {
            var b = new CoalesceBuffer("coalesce", 2);
            b.Push(new WatchEvent { Type = "connection/resumed" });
            var replay = Rec("record/update", "z", "t", "0");
            replay.FromBackfill = true;
            b.Push(replay);
            foreach (var x in new[] { "a", "b", "c" }) b.Push(Rec("record/update", x, "t", x));
            Assert.Equal(new[] { "resumed", "z", "b", "c" }, Drain(b).Select(e => e.Type == "connection/resumed" ? "resumed" : e.Record));
        }

        [Fact]
        public void AFoldKeepsTheLatestValueOnATimestampTie()
        {
            var rows = new List<JsonObject>
            {
                (JsonObject)JsonNode.Parse("{\"record-xid\":\"r\",\"op\":\"change\",\"attribute-xid\":\"A\",\"value\":\"new\",\"ts\":\"t2\",\"actor\":\"u2\",\"request\":\"q2\",\"txid\":\"x2\"}")!,
                (JsonObject)JsonNode.Parse("{\"record-xid\":\"r\",\"op\":\"change\",\"attribute-xid\":\"A\",\"value\":\"old\",\"ts\":\"t2\",\"actor\":\"u1\",\"request\":\"q1\",\"txid\":\"x1\"}")!,
            };
            var got = SynthigyClient.FoldHistory(rows, new HashSet<string> { "r" }, "t1");
            Assert.Single(got);
            Assert.Equal(("new", "u2", "q2", "x2"), (got[0].After!["A"]!.GetValue<string>(), got[0].Actor, got[0].Request, got[0].Txid));
        }

        [Fact]
        public void AFoldBreaksATimestampTieBySeq()
        {
            var rows = new List<JsonObject>
            {
                (JsonObject)JsonNode.Parse("{\"record-xid\":\"r\",\"op\":\"change\",\"attribute-xid\":\"A\",\"value\":\"old\",\"ts\":\"t2\",\"seq\":1}")!,
                (JsonObject)JsonNode.Parse("{\"record-xid\":\"r\",\"op\":\"change\",\"attribute-xid\":\"A\",\"value\":\"new\",\"ts\":\"t2\",\"seq\":2}")!,
            };
            var got = SynthigyClient.FoldHistory(rows, new HashSet<string> { "r" }, "t1");
            Assert.Equal("new", got.Single().After!["A"]!.GetValue<string>());
        }

        [Fact]
        public async Task AClosedLiveQueryNeverReadsAgainAndEndsWithItsWatch()
        {
            var reads = 0;
            var engine = new Engine { OnData = _ => { Interlocked.Increment(ref reads); return Stub.Ok("[{\"xid\":\"m1\"}]"); } };
            using var c = engine.Client();
            var open = c.WatchQueryAsync("movie", null, Selection.Fields("xid"));
            engine.NextStream();
            var q = await open;
            q.Handle.Dispose();
            await Until(() => q.IsClosed);
            var before = Volatile.Read(ref reads);
            await q.RefreshAsync(null);
            Assert.Equal(before, Volatile.Read(ref reads));
        }

        [Fact]
        public async Task AGrownWindowIsReadOnceMoreAfterItIsPosted()
        {
            var reads = 0;
            var rows = "[{\"xid\":\"m1\"}]";
            var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var engine = new Engine
            {
                OnData = _ => { Interlocked.Increment(ref reads); log.Enqueue("read"); return Stub.Ok(Volatile.Read(ref rows)); },
                OnSubscriptionSetAsync = async (set, ct) =>
                {
                    if (set.ToJsonString().Contains("m2"))
                    {
                        await Task.Delay(200, ct);
                        log.Enqueue("set");
                    }
                    return Stub.Response(200, "{\"ok\":true}");
                },
            };
            using var c = engine.Client();
            var open = c.WatchQueryAsync("movie", null, Selection.Fields("xid"));
            var pipe = engine.NextStream();
            var q = await open;
            var events = Collect(q.Events());
            var before = Volatile.Read(ref reads);
            Volatile.Write(ref rows, "[{\"xid\":\"m1\"},{\"xid\":\"m2\"}]");
            pipe.Event("{\"type\":\"entity/touched\",\"entity\":\"movie\",\"operations\":[\"insert\"],\"ts\":\"t2\"}");
            Assert.Equal("query/added", (await NextOf(events)).Type);
            await Until(() => Volatile.Read(ref reads) >= before + 2);
            Assert.Equal("read", log.Last());
            Assert.Contains("set", log);
            q.Dispose();
        }

        [Fact]
        public async Task ALiveQueryTakesItsEntityOps()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[]") };
            using var c = engine.Client();
            var open = c.WatchQueryAsync("movie", null, Selection.Fields("xid"), new CallOptions { EntityOps = new[] { "insert", "update" } });
            engine.NextStream();
            var q = await open;
            Assert.Equal(new[] { "insert", "update" }, q.Handle.Interest.EntityOps);
            Assert.Contains("\"update\"", engine.NextSet().ToJsonString());
            q.Dispose();
        }
    }

    public class TransportTests
    {
        [Theory]
        [InlineData(System.Net.Sockets.SocketError.ConnectionRefused)]
        [InlineData(System.Net.Sockets.SocketError.HostNotFound)]
        [InlineData(System.Net.Sockets.SocketError.NetworkUnreachable)]
        [InlineData(System.Net.Sockets.SocketError.TimedOut)]
        public void ARequestThatNeverLeftIsRetryable(System.Net.Sockets.SocketError code)
        {
            var e = SynthigyException.Transport(new HttpRequestException("not sent", new System.Net.Sockets.SocketException((int)code)));
            Assert.Equal(("NETWORK_ERROR", true), (e.Code, e.Retryable));
            Assert.NotNull(e.InnerException);
        }

        [Fact]
        public void AResetAfterSendIsNotRetryable()
        {
            var e = SynthigyException.Transport(new HttpRequestException("reset", new System.IO.IOException("reset", new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionReset))));
            Assert.Equal(("NETWORK_ERROR", false), (e.Code, e.Retryable));
        }

        [Fact]
        public async Task AClientTimeoutIsNotRetryable()
        {
            var c = new SynthigyClient(new ClientOptions
            {
                Endpoint = "http://engine.test", Token = "t", Timeout = TimeSpan.FromMilliseconds(50),
                HttpClient = new HttpClient(new Hang()) { Timeout = Timeout.InfiniteTimeSpan },
            });
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("movie"));
            Assert.Equal(("TIMEOUT", false), (e.Code, e.Retryable));
        }

        sealed class Hang : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            {
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException();
            }
        }
    }
}
