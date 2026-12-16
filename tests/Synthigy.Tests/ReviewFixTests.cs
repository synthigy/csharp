using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class ReviewFixTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        static async Task<T> Next<T>(IAsyncEnumerator<T> e)
        {
            var move = e.MoveNextAsync().AsTask();
            if (await Task.WhenAny(move, Task.Delay(Wait)) != move) throw new TimeoutException("no event");
            Assert.True(move.Result);
            return e.Current;
        }

        [Theory]
        [InlineData("\r\n@get one\nmovie")]
        [InlineData("\n@get one\nmovie")]
        [InlineData("  @get one\nmovie")]
        public void AHeaderAfterBlankLinesIsKept(string source) =>
            Assert.Equal(source, Ops.XsqlDocument(source, "search"));

        [Fact]
        public async Task AWatchedGetHasItsRow()
        {
            var engine = new Engine { OnData = _ => Stub.Ok("{\"xid\":\"m1\",\"title\":\"Alien\"}") };
            var open = engine.Client().WatchQueryXsqlAsync("@get one\nmovie\n  title", null, new CallOptions { WireOp = "get", Entity = "movie" });
            engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            Assert.Equal("m1", q.Initial[0]["xid"]!.GetValue<string>());
            Assert.Equal(new[] { "m1" }, q.Handle.Interest.Records);
        }

        [Fact]
        public async Task ALiveQueryKeepsRefreshingAfterItsRowsAreGone()
        {
            var rows = "[{\"xid\":\"m1\",\"title\":\"Alien\"}]";
            var engine = new Engine { OnData = _ => Stub.Ok(Volatile.Read(ref rows)) };
            var c = engine.Client();
            var open = c.WatchQueryAsync("movie", null, Selection.Fields("xid", "title"));
            var pipe = engine.NextStream();
            using var q = await open.WaitAsync(Wait);
            var events = q.Events().GetAsyncEnumerator();
            Volatile.Write(ref rows, "[]");
            pipe.Event("{\"type\":\"record/delete\",\"record-xid\":\"m1\",\"txid\":\"tx1\"}");
            Assert.Equal("query/removed", (await Next(events)).Type);
            Assert.True(SpinWait.SpinUntil(() => q.Handle.Interest.Records.Count == 0, Wait), "the dead row is still watched");
            Volatile.Write(ref rows, "[{\"xid\":\"m1\",\"title\":\"Aliens\"}]");
            pipe.Event("{\"type\":\"entity/touched\",\"entity\":\"movie\",\"operations\":[\"insert\"],\"ts\":\"t2\"}");
            Assert.Equal("query/added", (await Next(events)).Type);
        }

        [Fact]
        public async Task AFailedSubscriptionPostIsSentAgain()
        {
            var fail = 1;
            var engine = new Engine
            {
                OnSubscriptionSet = _ => Interlocked.Exchange(ref fail, 0) == 1
                    ? Stub.Response(500, "{\"error\":{\"message\":\"boom\",\"code\":\"INTERNAL_ERROR\"}}")
                    : Stub.Response(200, "{\"ok\":true}"),
            };
            using var w = engine.Client().Watch(new WatchInterest { Records = new[] { "r1" } });
            var events = w.Events().GetAsyncEnumerator();
            engine.NextStream();
            engine.NextSet();
            Assert.Equal("subscription/rejected", (await Next(events)).Type);
            w.SetInterest(new WatchInterest { Records = new[] { "r1" } });
            Assert.Contains("r1", engine.NextSet().ToJsonString());
        }

        [Fact]
        public async Task AWatchAfterARefusedStreamOpensANewOne()
        {
            var engine = new Engine { OnEvents = () => Stub.Response(403, "{\"error\":{\"message\":\"no\",\"code\":\"ENTITY_FORBIDDEN\"}}") };
            var c = engine.Client();
            using (var first = c.Watch(new WatchInterest { Records = new[] { "r1" } }))
            {
                var events = first.Events().GetAsyncEnumerator();
                Assert.Equal("subscription/rejected", (await Next(events)).Type);
                engine.OnEvents = null;
                using var second = c.Watch(new WatchInterest { Records = new[] { "r2" } });
                engine.NextStream();
            }
        }

        [Fact]
        public async Task ATokenAnswerWithoutAnAccessTokenIsRefused()
        {
            var stub = new Stub { Fallback = s => s.Url.EndsWith("/oauth/token") ? Stub.Response(200, "{\"expires_in\":3600}") : Stub.Response(200, Stub.Ok("[]")) };
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(stub) });
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("m"));
            Assert.Equal(("UNAUTHORIZED", "auth"), (e.Code, e.Category));
        }

        [Fact]
        public async Task AStringExpiresInIsUnderstood()
        {
            var mints = 0;
            var stub = new Stub
            {
                Fallback = s =>
                {
                    if (s.Url.EndsWith("/oauth/token")) { Interlocked.Increment(ref mints); return Stub.Response(200, "{\"access_token\":\"t\",\"expires_in\":\"3600\"}"); }
                    return Stub.Response(200, Stub.Ok("[]"));
                },
            };
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(stub) });
            await c.SearchAsync("m");
            await c.SearchAsync("m");
            Assert.Equal(1, mints);
        }
    }
}
