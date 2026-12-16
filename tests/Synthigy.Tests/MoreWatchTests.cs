using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class MoreWatchTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        public MoreWatchTests()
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

        static async Task<bool> Ends<T>(IAsyncEnumerator<T> e)
        {
            var move = e.MoveNextAsync().AsTask();
            if (await Task.WhenAny(move, Task.Delay(Wait)) != move) return false;
            return !await move;
        }

        static string Update(string xid, string extra = "") => "{\"type\":\"record/update\",\"record-xid\":\"" + xid + "\",\"after\":{}" + extra + "}";

        async Task<(Engine, SynthigyClient, WatchHandle, EventPipe)> Open(WatchInterest interest)
        {
            var engine = new Engine();
            var c = engine.Client();
            var w = c.Watch(interest);
            var pipe = engine.NextStream();
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            return (engine, c, w, pipe);
        }

        [Fact]
        public async Task EveryEventsCallSeesTheWholeStream()
        {
            var (_, _, w, pipe) = await Open(new WatchInterest { Records = new[] { "r" } });
            var a = w.Events().GetAsyncEnumerator();
            var b = w.Events().GetAsyncEnumerator();
            pipe.Event(Update("r"));
            Assert.Equal("r", (await Next(a)).Record);
            Assert.Equal("r", (await Next(b)).Record);
        }

        [Fact]
        public async Task EventsBeforeTheFirstEventsCallAreKept()
        {
            var (_, _, w, pipe) = await Open(new WatchInterest { Records = new[] { "r" } });
            pipe.Event(Update("r", ",\"txid\":\"early\""));
            await Task.Delay(100);
            Assert.Equal("early", (await Next(w.Events().GetAsyncEnumerator())).Txid);
        }

        [Fact]
        public async Task AddRemoveAndSetInterestResubscribe()
        {
            var (engine, _, w, _) = await Open(new WatchInterest { Records = new[] { "a" } });
            w.Add("c", "b");
            Assert.Equal("[\"a\",\"b\",\"c\"]", engine.NextSet()["subscriptions"]![0]!["records"]!.ToJsonString());
            w.Remove("a");
            Assert.Equal("[\"b\",\"c\"]", engine.NextSet()["subscriptions"]![0]!["records"]!.ToJsonString());
            w.SetInterest(new WatchInterest { Entities = new[] { "movie" } });
            Assert.Equal("[{\"type\":\"entity\",\"entities\":[\"movie\"]},{\"type\":\"runtime-model\"}]", engine.NextSet()["subscriptions"]!.ToJsonString());
            Assert.Equal("EMPTY_INTEREST", Assert.Throws<SynthigyException>(() => w.SetInterest(new WatchInterest())).Code);
        }

        [Fact]
        public void AnEmptyInterestIsRefused() =>
            Assert.Equal("EMPTY_INTEREST", Assert.Throws<SynthigyException>(() => new Engine().Client().Watch(new WatchInterest())).Code);

        [Fact]
        public void ASessionAloneIsAnInterest()
        {
            var n = new WatchInterest { ActingSession = "sa" }.Normalized();
            Assert.Empty(n.Records);
            Assert.Equal("sa", n.ActingSession);
        }

        [Fact]
        public async Task OpsNarrowWhichEventsArrive()
        {
            var (_, _, w, pipe) = await Open(new WatchInterest { Records = new[] { "r" }, Ops = new[] { "delete", "link" } });
            var e = w.Events().GetAsyncEnumerator();
            pipe.Event(Update("r"));
            pipe.Event("{\"type\":\"relation/link\",\"data\":[\"r\",\"o\"]}");
            pipe.Event("{\"type\":\"record/delete\",\"record-xid\":\"r\",\"before\":{\"t\":1}}");
            var link = await Next(e);
            Assert.Equal(("relation/link", "o"), (link.Type, link.Data[1]));
            var del = await Next(e);
            Assert.Equal(new[] { "t" }, del.Changed);
        }

        [Fact]
        public async Task AReconnectSaysConnectionResumedAndResubscribes()
        {
            var (engine, _, w, pipe) = await Open(new WatchInterest { Records = new[] { "r" } });
            var e = w.Events().GetAsyncEnumerator();
            pipe.End();
            engine.NextStream();
            Assert.Equal("connection/resumed", (await Next(e)).Type);
            Assert.Contains("\"r\"", engine.NextSet().ToJsonString());
        }

        [Fact]
        public async Task DisposingTheLastWatchClosesTheStream()
        {
            var (engine, c, w, pipe) = await Open(new WatchInterest { Records = new[] { "r" } });
            var e = w.Events().GetAsyncEnumerator();
            w.Dispose();
            Assert.True(await Ends(e));
            var next = c.Watch(new WatchInterest { Records = new[] { "s" } });
            engine.NextStream();
            await next.Subscribed.WaitAsync(Wait);
            next.Dispose();
        }

        [Fact]
        public async Task DisposingTheClientEndsEveryWatch()
        {
            var (_, c, w, _) = await Open(new WatchInterest { Records = new[] { "r" } });
            var e = w.Events().GetAsyncEnumerator();
            c.Dispose();
            Assert.True(await Ends(e));
        }

        [Fact]
        public async Task ConnectAgainClosesThePreviousClientsWatches()
        {
            var engine = new Engine();
            var first = SynthigyClient.Connect(new ClientOptions { Endpoint = "http://engine.test", Token = "t", HttpClient = new HttpClient(engine) });
            try
            {
                var w = first.Watch(new WatchInterest { Records = new[] { "r" } });
                engine.NextStream();
                var e = w.Events().GetAsyncEnumerator();
                SynthigyClient.Connect(new ClientOptions { Endpoint = "http://engine.test", Token = "t", HttpClient = new HttpClient(engine) });
                Assert.True(await Ends(e));
            }
            finally
            {
                SynthigyClient.Disconnect();
            }
        }

        [Fact]
        public async Task KeepAliveOpensTheStreamAtOnce()
        {
            var engine = new Engine();
            using var c = new SynthigyClient(new ClientOptions { Endpoint = "http://engine.test", Token = "t", KeepAlive = true, HttpClient = new HttpClient(engine) });
            engine.NextStream();
            var w = c.Watch(new WatchInterest { Records = new[] { "r" } });
            engine.NextSet();
            await w.Subscribed.WaitAsync(Wait);
            w.Dispose();
            await Task.Delay(100);
            Assert.Empty(engine.Opened);
        }

        [Fact]
        public async Task ASchemaWatchHearsDeploys()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var sw = c.WatchSchema();
            var pipe = engine.NextStream();
            var e = sw.Events().GetAsyncEnumerator();
            pipe.Event("{\"action\":\"deploy\"}", name: "runtime-model");
            Assert.Equal("schema/changed", (await Next(e)).Type);
        }

        [Fact]
        public async Task AnSqlTemplateWatchRefreshesWhenItsEntityIsTouched()
        {
            var n = 1;
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"n\":" + Volatile.Read(ref n) + "}]") };
            var c = engine.Client();
            var open = c.WatchSqlTemplateAsync("SELECT count(*) n FROM {movie}", null, new[] { "movie" });
            var pipe = engine.NextStream();
            using var s = await open.WaitAsync(Wait);
            Assert.Equal(1, s.First()!["n"]!.GetValue<int>());
            var e = s.Events().GetAsyncEnumerator();
            Volatile.Write(ref n, 2);
            pipe.Event("{\"type\":\"entity/touched\",\"entity\":\"movie\",\"ts\":\"t1\"}");
            var ev = await Next(e);
            Assert.Equal(("result/changed", "t1"), (ev.Type, ev.Ts));
            Assert.Equal(2, ev.Raw!["after"]![0]!["n"]!.GetValue<int>());
            Assert.Equal(2, s.Value<Count>().Single().N);
            Assert.Equal(2, s.First<Count>()!.N);
        }

        public class Count { public int N { get; set; } }

        [Fact]
        public async Task ALiveQueryReportsAddedAndRemovedRows()
        {
            var rows = "[{\"xid\":\"a\"}]";
            var engine = new Engine { OnData = _ => Stub.Ok(Volatile.Read(ref rows)) };
            var c = engine.Client();
            var open = c.WatchQueryAsync("movie");
            var pipe = engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var e = q.Events().GetAsyncEnumerator();
            Volatile.Write(ref rows, "[{\"xid\":\"b\",\"title\":\"B\"}]");
            pipe.Event(Update("a"));
            var got = new[] { await Next(e), await Next(e) }.OrderBy(x => x.Type).ToList();
            Assert.Equal(("query/added", "b"), (got[0].Type, got[0].Record));
            Assert.Equal(("query/removed", "a"), (got[1].Type, got[1].Record));
            Assert.Equal("B", q.List<Movie>().Single().Title);
            Assert.Equal("a", q.InitialAs<Movie>().Single().Xid);
        }

        [Fact]
        public async Task TheQueryWatchEntityTrackIsInsertScopedOnTheWire()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"xid\":\"m-1\"}]") };
            var c = engine.Client();
            var open = c.WatchQueryAsync("Movie");
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var subs = engine.NextSet()["subscriptions"]!;
            var item = ((JsonArray)subs).Where(i => (string?)i!["type"] == "entity").Single();
            Assert.Equal("movie", ((JsonArray)item["entities"]!).Single()!.GetValue<string>());
            Assert.Equal("insert", ((JsonArray)item["operations"]!).Single()!.GetValue<string>());
        }

        [Fact]
        public void AnEntityPokeHonorsEntityOps()
        {
            var i = new WatchInterest { Entities = new[] { "movie" }, EntityOps = new[] { "insert" } }.Normalized();
            bool Matches(string json) => i.Matches(Event.Parse(json)!);
            Assert.True(Matches("{\"type\":\"entity/touched\",\"entity\":\"movie\",\"operations\":[\"insert\",\"update\"]}"));
            Assert.False(Matches("{\"type\":\"entity/touched\",\"entity\":\"movie\",\"operations\":[\"update\",\"delete\"]}"));
            Assert.True(Matches("{\"type\":\"entity/touched\",\"entity\":\"movie\"}"));
            Assert.False(Matches("{\"type\":\"entity/touched\",\"entity\":\"other\",\"operations\":[\"insert\"]}"));
        }

        static WatchInterest Acting(string sid, params string[] xids) => new WatchInterest { Records = xids, ActingSession = sid };

        [Fact]
        public async Task ADeadSessionClosesOnlyItsOwnWatches()
        {
            var engine = new Engine { OnSubscriptionSet = _ => Stub.Response(200, "{\"ok\":true,\"sessions\":{\"sa\":{\"code\":\"SESSION_INACTIVE\"}}}") };
            var c = engine.Client();
            using var a = c.Watch(Acting("sa", "rA"));
            using var b = c.Watch(Acting("sb", "rB"));
            engine.NextStream();
            var ea = a.Events().GetAsyncEnumerator();
            var ended = await Next(ea);
            Assert.Equal("session/ended", ended.Type);
            Assert.Equal("sa", ended.Sid);
            Assert.Equal("SESSION_INACTIVE", ended.Code);
            Assert.False(await ea.MoveNextAsync());
            Assert.Single(b.Interest.Records);
        }

        [Fact]
        public async Task UnreadableRecordsLeaveTheWatchInterestAndAreReported()
        {
            var engine = new Engine { OnSubscriptionSet = _ => Stub.Response(200, "{\"ok\":true,\"sessions\":{\"sa\":{\"code\":\"RECORD_NOT_READABLE\",\"records\":[\"bobs\"]}}}") };
            var c = engine.Client();
            using var w = c.Watch(Acting("sa", "bobs", "r4"));
            engine.NextStream();
            var ev = await Next(w.Events().GetAsyncEnumerator());
            Assert.Equal("records/unreadable", ev.Type);
            Assert.Equal(new[] { "bobs" }, ev.Records);
            Assert.Equal(new[] { "r4" }, w.Interest.Records);
        }

        [Fact]
        public async Task ASessionThatLosesEveryRecordKeepsItsWatch()
        {
            var engine = new Engine { OnSubscriptionSet = _ => Stub.Response(200, "{\"ok\":true,\"sessions\":{\"sa\":{\"code\":\"RECORD_NOT_READABLE\",\"records\":[\"bobs\"]}}}") };
            var c = engine.Client();
            using var w = c.Watch(Acting("sa", "bobs"));
            engine.NextStream();
            Assert.Equal("records/unreadable", (await Next(w.Events().GetAsyncEnumerator())).Type);
            Assert.Empty(w.Interest.Records);
            engine.NextSet();
            Assert.Equal("[{\"type\":\"runtime-model\"}]", engine.NextSet()["subscriptions"]!.ToJsonString());
        }

        [Fact]
        public async Task AnActingSessionQueryWatchMayHoldNoRows()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[]") };
            var c = engine.Client();
            var open = c.WatchQueryXsqlAsync("movie\n  title", null, new CallOptions { Entity = "MovieRating", ActingSession = "sid-1" });
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            Assert.Empty(q.Handle.Interest.Records);
            Assert.Equal("sid-1", q.Handle.Interest.ActingSession);
        }

        [Fact]
        public async Task ASessionEndedPushClosesThatSidsWatches()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var a = c.Watch(Acting("sa", "rA"));
            using var b = c.Watch(Acting("sb", "rB"));
            var pipe = engine.NextStream();
            engine.NextSet();
            var ea = a.Events().GetAsyncEnumerator();
            pipe.Event("{\"type\":\"session/ended\",\"sid\":\"sa\"}");
            Assert.Equal("session/ended", (await Next(ea)).Type);
            Assert.False(await ea.MoveNextAsync());
            Assert.Single(b.Interest.Records);
        }

        [Fact]
        public async Task AnActingSessionQueryWatchSendsNoEntityTrack()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[{\"xid\":\"m-1\"}]") };
            var c = engine.Client();
            var open = c.WatchQueryAsync("Movie", options: new CallOptions { ActingSession = "sid-1" });
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var subs = (JsonArray)engine.NextSet()["subscriptions"]!;
            Assert.DoesNotContain(subs, i => (string?)i!["type"] == "entity");
        }

        [Fact]
        public async Task ARefusedRefreshReachesTheLiveQueryWithItsError()
        {
            var fail = false;
            var engine = new Engine
            {
                OnData = _ => Volatile.Read(ref fail)
                    ? "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"gone\",\"code\":\"ENTITY_NOT_READABLE\",\"rule\":\"entity_access\"}}]}"
                    : Stub.Ok("[{\"xid\":\"a\"}]"),
            };
            var c = engine.Client();
            var open = c.WatchQueryAsync("movie");
            var pipe = engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var e = q.Events().GetAsyncEnumerator();
            Volatile.Write(ref fail, true);
            pipe.Event(Update("a"));
            var ev = await Next(e);
            Assert.Equal("subscription/rejected", ev.Type);
            Assert.Equal("entity_access", Assert.IsType<SynthigyException>(ev.Error).Rule);
        }

        [Fact]
        public async Task AnEmptyLiveQueryWatchesItsEntityAndTheSchemasRelations()
        {
            var engine = new Engine
            {
                OnData = _ => Stub.Ok("[]"),
                Schema = "{\"entities\":{\"movie\":{\"xid\":\"E1\",\"xids\":{\"attributes\":{\"title\":\"A1\"},\"relations\":{\"actors\":\"R2\",\"genres\":\"R1\"}}}}}",
            };
            var c = engine.Client();
            var open = c.WatchQueryAsync("Movie");
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            Assert.Equal(new[] { "R1", "R2" }, q.Handle.Interest.RelationXids);
            Assert.Equal("title", c.Multiplexer().Resolver.AttributeName("A1"));
        }

        [Fact]
        public async Task WithNoRowsAndNoRelationsTheQueryWatchesItsEntity()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("[]") };
            var c = engine.Client();
            var open = c.WatchQueryXsqlAsync("movie\n  title", null, new CallOptions { Entity = "MovieRating" });
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            Assert.Equal(new[] { "movierating" }, q.Handle.Interest.Entities);
        }

        [Fact]
        public void NestedRowsAreWatchedToo() =>
            Assert.Equal(new[] { "a", "b", "c" }, QueryWatch.AllXids(new[] { (JsonObject)JsonNode.Parse("{\"xid\":\"b\",\"actors\":[{\"xid\":\"a\",\"agent\":{\"xid\":\"c\"}}],\"title\":\"x\"}")! }));

        [Theory]
        [InlineData("movieRating", "movie-rating")]
        [InlineData("Movie Rating", "movie-rating")]
        [InlineData("movie_rating", "movie-rating")]
        [InlineData("HTTPServer", "httpserver")]
        [InlineData("v2Thing", "v2-thing")]
        public void EntityNamesKebab(string name, string kebab) => Assert.Equal(kebab, SchemaResolver.Kebab(name));
    }
}
