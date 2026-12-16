using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class TypedOpTests
    {
        [Fact]
        public async Task KeyedExecRunsOneRequestInOrderAndDecodesSlots()
        {
            var stub = new Stub();
            stub.Reply(200, "{\"results\":[{\"ok\":true,\"data\":{\"count\":1}},"
                + "{\"ok\":true,\"data\":[{\"title\":\"A\"}]},"
                + "{\"ok\":false,\"error\":{\"message\":\"nope\",\"code\":\"FORBIDDEN\"}},"
                + "{\"ok\":true,\"data\":null}]}");
            var c = stub.Client();

            var keyed = new Dictionary<string, object?>
            {
                ["write"] = TypedOp<JsonNode>.Raw(Ops.Stack("movie", new Dictionary<string, object?> { ["title"] = "M" })),
                ["list"] = TypedOp<Dictionary<string, object>>.Of(Ops.Search("movie", null, null)),
                ["fails"] = TypedOp<Dictionary<string, object>>.Of(Ops.Search("movie", null, null)),
                ["raw"] = Ops.Whoami(),
            };
            var result = await c.ExecAsync(keyed);

            Assert.Single(stub.Requests);
            var ops = (JsonArray)stub.Requests[0].Json!["operations"]!;
            Assert.Equal("stack", (string)ops[0]!["op"]!);
            Assert.Equal("search", (string)ops[1]!["op"]!);
            Assert.Equal("whoami", (string)ops[3]!["op"]!);
            Assert.Equal("{\"count\":1}", ((JsonNode)result["write"]!).ToJsonString());
            var rows = Assert.IsType<List<Dictionary<string, object>>>(result["list"]);
            Assert.Equal("A", ((System.Text.Json.JsonElement)rows[0]["title"]!).GetString());
            var failure = Assert.IsType<SynthigyException>(result["fails"]);
            Assert.Equal("FORBIDDEN", failure.Code);
            Assert.IsType<OpResult>(result["raw"]);
        }

        [Fact]
        public async Task KeyedExecThrowOnErrorThrowsTheFirstFailure()
        {
            var stub = new Stub();
            stub.Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"nope\",\"code\":\"FORBIDDEN\"}},"
                + "{\"ok\":true,\"data\":[]}]}");
            var c = stub.Client();

            var keyed = new Dictionary<string, object?>
            {
                ["bad"] = TypedOp<Dictionary<string, object>>.Of(Ops.Search("movie", null, null)),
                ["good"] = TypedOp<Dictionary<string, object>>.Of(Ops.Search("movie", null, null)),
            };
            var options = new CallOptions { ThrowOnError = true };
            var ex = await Assert.ThrowsAsync<SynthigyException>(() => c.ExecAsync(keyed, options));
            Assert.Equal("FORBIDDEN", ex.Code);
        }

        [Fact]
        public async Task KeyedExecForwardsActingSessionAndKeyFormat()
        {
            var stub = new Stub();
            stub.Reply(200, Stub.Ok("[]"));
            var c = stub.Client();
            var options = new CallOptions { ActingSession = "s-1", KeyFormat = "camel" };

            var keyed = new Dictionary<string, object?>
            {
                ["list"] = TypedOp<Dictionary<string, object>>.Of(Ops.Search("movie", null, null)),
            };
            await c.ExecAsync(keyed, options);

            var body = stub.Requests[0].Json!;
            Assert.Equal("s-1", (string?)body["acting_sid"]);
            Assert.Equal("camel", (string?)body["key_format"]);
        }

        [Fact]
        public async Task ExecOpDecodesAndThrowsOnFailure()
        {
            var stub = new Stub();
            stub.Reply(200, Stub.Ok("[{\"total\":7}]"));
            var c = stub.Client();
            var op = TypedOp<Dictionary<string, object>>.Of(Ops.SqlTemplate("SELECT 7"));
            var rows = await c.ExecOpAsync(op);
            Assert.Equal(7L, ((System.Text.Json.JsonElement)rows![0]["total"]!).GetInt64());

            stub.Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"boom\",\"code\":\"OPERATION_ERROR\"}}]}");
            await Assert.ThrowsAsync<SynthigyException>(() => c.ExecOpAsync(op));
        }

        [Fact]
        public async Task ExecOpGetDecodesNullAndSliceDecodesEmpty()
        {
            var stub = new Stub();
            stub.Reply(200, Stub.Ok("null"));
            var c = stub.Client();
            Assert.Null(await c.ExecOpAsync(TypedOp<Dictionary<string, object>>.One(Ops.Get("movie", null, null))));

            stub.Reply(200, Stub.Ok("null"));
            var slice = await c.ExecOpAsync(TypedOp<object>.Slice(Ops.Slice("movie", null, null)));
            Assert.Empty(Assert.IsType<Dictionary<string, bool>>(slice!));
        }
    }
}
