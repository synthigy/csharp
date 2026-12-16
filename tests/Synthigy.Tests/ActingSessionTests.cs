using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class ActingSessionTests
    {
        static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

        public ActingSessionTests()
        {
            SynthigyClient.InitialBackoff = TimeSpan.FromMilliseconds(20);
            SynthigyClient.RefreshCoalesce = TimeSpan.FromMilliseconds(10);
        }

        [Fact]
        public async Task CreateSessionSeedsAndReadsTheSid()
        {
            var stub = new Stub()
                .Reply(200, Stub.Ok("[{\"xid\":\"cl-1\"}]"))
                .Reply(200, Stub.Ok("{\"count\":1}"))
                .Reply(200, Stub.Ok("[{\"xid\":\"sid-9\"}]"));
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://engine.test/", Token = "t0", ClientId = "bff", HttpClient = new HttpClient(stub) });
            Assert.Equal("sid-9", await c.SeedSessionAsync("u-1"));
            Assert.Equal(3, stub.Requests.Count);
            foreach (var r in stub.Requests)
            {
                Assert.Equal("snake", r.Json!["key_format"]!.GetValue<string>());
                Assert.False(r.Json!.ContainsKey("acting_sid"));
            }
            Assert.Equal("bff", stub.Requests[0].Json!["operations"]![0]!["args"]!["id"]!["_eq"]!.GetValue<string>());
            var row = stub.Requests[1].Json!["operations"]![0]!["data"]!;
            Assert.Equal(32, row["id"]!.GetValue<string>().Length);
            Assert.Equal((true, "u-1", "cl-1", "seeded"),
                (row["active"]!.GetValue<bool>(), row["user"]!["xid"]!.GetValue<string>(), row["client"]!["xid"]!.GetValue<string>(), row["context"]!["flow"]!.GetValue<string>()));
            Assert.Equal(row["started"]!.GetValue<string>(), row["authorized_at"]!.GetValue<string>());
            Assert.Equal(row["id"]!.GetValue<string>(), stub.Requests[2].Json!["operations"]![0]!["args"]!["id"]!["_eq"]!.GetValue<string>());
        }

        [Fact]
        public async Task TheUnionPostsOneDataItemPerSession()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var own = c.Watch(new WatchInterest { Records = new[] { "own" } });
            engine.NextStream();
            engine.NextSet();
            using var a1 = c.Watch(new WatchInterest { Records = new[] { "a1" }, ActingSession = "sid-a" });
            using var a2 = c.Watch(new WatchInterest { Records = new[] { "a2" }, ActingSession = "sid-a", Ops = new[] { "insert" } });
            using var b1 = c.Watch(new WatchInterest { Records = new[] { "b1" }, ActingSession = "sid-b", Ops = new[] { "update" } });
            JsonArray? items = null;
            for (var i = 0; i < 10 && items == null; i++)
            {
                var set = engine.NextSet();
                var arr = (JsonArray)set["subscriptions"]!;
                if (arr.Count(x => x!["type"]!.GetValue<string>() == "data") == 3) items = arr;
            }
            Assert.NotNull(items);
            var data = items!.Select(x => x!.AsObject()).Where(x => x["type"]!.GetValue<string>() == "data")
                .ToDictionary(x => x["acting_sid"]?.GetValue<string>() ?? "");
            Assert.Equal("[\"own\"]", data[""]["records"]!.ToJsonString());
            Assert.Equal("[\"a1\",\"a2\"]", data["sid-a"]["records"]!.ToJsonString());
            Assert.Null(data["sid-a"]["operations"]);
            Assert.Equal("[\"update\"]", data["sid-b"]["operations"]!.ToJsonString());
        }

        [Fact]
        public async Task AnActingWatchGetsNoRowValuesAnOwnWatchKeepsThem()
        {
            var engine = new Engine();
            var c = engine.Client();
            using var own = c.Watch(new WatchInterest { Records = new[] { "r1" } });
            using var acting = c.Watch(new WatchInterest { Records = new[] { "r1" }, ActingSession = "sid-a" });
            var ownEvents = own.Events().GetAsyncEnumerator();
            var actingEvents = acting.Events().GetAsyncEnumerator();
            var pipe = engine.NextStream();
            engine.NextSet();
            await own.Subscribed.WaitAsync(Wait);
            await acting.Subscribed.WaitAsync(Wait);
            pipe.Event("{\"type\":\"record/update\",\"record-xid\":\"r1\",\"before\":{\"n\":1},\"after\":{\"n\":2}}");
            Assert.True(await actingEvents.MoveNextAsync().AsTask().WaitAsync(Wait));
            var a = actingEvents.Current;
            Assert.Equal("r1", a.Record);
            Assert.Null(a.Before);
            Assert.Null(a.After);
            Assert.Null(a.Changed);
            Assert.True(await ownEvents.MoveNextAsync().AsTask().WaitAsync(Wait));
            Assert.NotNull(ownEvents.Current.After);
        }

        [Fact]
        public void TheSessionIsPartOfTheDescriptorKey() =>
            Assert.NotEqual(new Descriptor(new[] { "r" }).Key, new Descriptor(new[] { "r" }, null, "sid-a").Key);
    }
}
