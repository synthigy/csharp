using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;
using static Synthigy.LiveTests.Live;

namespace Synthigy.LiveTests
{
    /// <summary>A refused name rejects only its own watch; two spellings of one entity both hear.</summary>
    [Collection("live")]
    public class ReviewLiveTests
    {
        const string E = "SYNTHIGY_ENDPOINT", Id = "SYNTHIGY_CLIENT_ID", Secret = "SYNTHIGY_CLIENT_SECRET";

        static ChannelReader<WatchEvent> Collect(IAsyncEnumerable<WatchEvent> events)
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

        static async Task<WatchEvent> WaitType(ChannelReader<WatchEvent> q, string type)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var ev = await q.ReadAsync(cts.Token);
                if (ev.Type == type) return ev;
            }
        }

        static async Task InsertRobot(SynthigyClient c)
        {
            var xid = Xid.New();
            await c.SyncAsync("user", new Dictionary<string, object?> { ["xid"] = xid, ["name"] = "__cs_review_" + xid, ["type"] = "ROBOT", ["active"] = true });
            await c.PurgeAsync("user", new Args { ["xid"] = Filter.Eq(xid) }, Selection.Fields("xid"));
        }

        [LiveFact(E, Id, Secret)]
        public Task AnUnknownEntityRejectsOnlyItsWatch() => RefusedNameRejectsOnlyItsWatch("No Such Entity", null);

        [LiveFact(E, Id, Secret)]
        public Task AnUnknownRelationRejectsOnlyItsWatch() => RefusedNameRejectsOnlyItsWatch(null, "user.no_such_relation");

        static async Task RefusedNameRejectsOnlyItsWatch(string? badEntity, string? badRelation)
        {
            using var c = Client();
            using var good = c.Watch(new WatchInterest { Entities = new List<string> { "user" } });
            var gq = Collect(good.Events());
            await good.Subscribed;
            var bad = c.Watch(badEntity != null
                ? new WatchInterest { Entities = new List<string> { badEntity } }
                : new WatchInterest { Relations = new List<string> { badRelation! } });
            var bq = Collect(bad.Events());
            await WaitType(bq, "subscription/rejected");
            await Eventually(() => !c.Multiplexer().Registered(bad), "the refused watch stayed open");
            await InsertRobot(c);
            Assert.Equal("user", (await WaitType(gq, "entity/touched")).Entity);
        }

        [LiveFact(E, Id, Secret)]
        public async Task TwoSpellingsOfOneEntityBothHear()
        {
            using var c = Client();
            using var a = c.Watch(new WatchInterest { Entities = new List<string> { "User" } });
            using var b = c.Watch(new WatchInterest { Entities = new List<string> { "user" } });
            var aq = Collect(a.Events());
            var bq = Collect(b.Events());
            await a.Subscribed;
            await b.Subscribed;
            await InsertRobot(c);
            await WaitType(aq, "entity/touched");
            await WaitType(bq, "entity/touched");
        }
    }
}
