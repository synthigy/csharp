using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class SubscriptionTests
    {
        static (Stub, SynthigyClient) Make()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(200, "{\"ok\":true}") };
            return (stub, stub.Client());
        }

        static string Set(Stub stub, int i) => stub.Requests[i].Json!["subscriptions"]!.ToJsonString();

        [Fact]
        public async Task SubscribeSendsTheWholeSetAndAnswersAHandle()
        {
            var (stub, c) = Make();
            var h = await c.SubscribeAsync(new Descriptor(new[] { "b", "a" }));
            Assert.Equal("http://engine.test/data/subscription/set", stub.Requests[0].Url);
            Assert.Equal("[{\"type\":\"data\",\"records\":[\"a\",\"b\"]}]", Set(stub, 0));
            Assert.Equal(h, await c.SubscribeAsync(new Descriptor(new[] { "a", "b" })));
            Assert.Equal("named", await c.SubscribeAsync(new Descriptor(new[] { "z" }), "named"));
        }

        [Fact]
        public async Task SubscribeThenUnsubscribeEmptiesTheSet()
        {
            var (stub, c) = Make();
            var h = await c.SubscribeAsync(new Descriptor(new[] { "a" }));
            await c.UnsubscribeAsync(h);
            Assert.Equal("[]", Set(stub, 1));
        }

        [Fact]
        public async Task UnsubscribingAnUnknownHandleSendsNothing()
        {
            var (stub, c) = Make();
            await c.UnsubscribeAsync("nope");
            await c.UnsubscribeModelAsync();
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task OperationsNarrowADescriptor()
        {
            var (stub, c) = Make();
            await c.SubscribeAsync(new Descriptor(new[] { "a" }, new[] { "update", "link" }));
            Assert.Equal("[{\"type\":\"data\",\"records\":[\"a\"],\"operations\":[\"link\",\"update\"]}]", Set(stub, 0));
        }

        [Fact]
        public void AnEmptyDescriptorIsRefused() =>
            Assert.Equal("EMPTY_RECORDS", Assert.Throws<SynthigyException>(() => new Descriptor(new string[0])).Code);

        [Fact]
        public async Task ModelSubscriptionsHaveTwoVariants()
        {
            var (stub, c) = Make();
            await c.SubscribeModelAsync();
            await c.SubscribeModelAsync(raw: true);
            await c.UnsubscribeModelAsync();
            Assert.Equal("[{\"type\":\"runtime-model\"}]", Set(stub, 0));
            Assert.Equal("[{\"type\":\"deployed-model\"},{\"type\":\"runtime-model\"}]", Set(stub, 1));
            Assert.Equal("[{\"type\":\"deployed-model\"}]", Set(stub, 2));
        }

        [Fact]
        public async Task SetReplacesAndClearEmpties()
        {
            var (stub, c) = Make();
            await c.SubscribeModelAsync();
            await c.SetSubscriptionsAsync(new[] { new Descriptor(new[] { "x" }), new Descriptor(new[] { "y" }) });
            await c.ClearSubscriptionsAsync();
            Assert.Equal(2, stub.Requests[1].Json!["subscriptions"]!.AsArray().Count);
            Assert.DoesNotContain("runtime-model", Set(stub, 1));
            Assert.Equal("[]", Set(stub, 2));
        }

        [Fact]
        public async Task StatusIsAGet()
        {
            var stub = new Stub().Reply(200, "{\"subscriptions\":[]}");
            var status = await stub.Client().SubscriptionsAsync();
            Assert.Equal("http://engine.test/data/subscription/status", stub.Requests[0].Url);
            Assert.True(status.ContainsKey("subscriptions"));
        }

        [Fact]
        public async Task ARefusedSetThrowsTheEnginesError()
        {
            var stub = new Stub().Reply(400, "{\"error\":{\"message\":\"bad\",\"code\":\"INVALID_SUBSCRIPTION\"}}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SubscribeAsync(new Descriptor(new[] { "a" })));
            Assert.Equal(("INVALID_SUBSCRIPTION", 400), (e.Code, e.Status));
        }
    }
}
