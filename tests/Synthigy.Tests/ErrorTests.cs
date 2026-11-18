using System;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class ErrorTests
    {
        [Fact]
        public async Task AFailedOpKeepsEveryServerField()
        {
            var stub = new Stub().Reply(200,
                "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"no such movie\",\"code\":\"REF_NOT_FOUND\",\"rule\":\"linked_record\"," +
                "\"doc\":\"errors/linked_record\",\"entity\":\"Movie\",\"attribute\":\"title\",\"relation\":\"actors\",\"hint\":\"h\"," +
                "\"line\":3,\"col\":7,\"start\":{\"line\":3,\"col\":7},\"available\":[\"a\",\"b\"],\"details\":{\"k\":1}}}]}", "rid-9");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("movie"));
            Assert.Equal("REF_NOT_FOUND", e.Code);
            Assert.Equal("linked_record", e.Rule);
            Assert.Equal("errors/linked_record", e.Doc);
            Assert.Equal("Movie", e.Entity);
            Assert.Equal("title", e.Attribute);
            Assert.Equal("actors", e.Relation);
            Assert.Equal("h", e.Hint);
            Assert.Equal(3, e.Line);
            Assert.Equal(7, e.Start!.Col);
            Assert.Equal(new[] { "a", "b" }, e.Available);
            Assert.Equal(1, e.Details!.Value.GetProperty("k").GetInt32());
            Assert.Equal("rid-9", e.RequestId);
        }

        [Fact]
        public async Task ExecLeavesPerOpErrorsOnTheResults()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":true,\"data\":[]},{\"ok\":false,\"error\":{\"message\":\"m\",\"code\":\"UNKNOWN_ENTITY\"}}]}");
            var results = await stub.Client().ExecAsync(new[] { Ops.Search("movie", null, null), Ops.Search("nope", null, null) });
            Assert.True(results[0].Ok);
            Assert.Equal("not_found", results[1].Error!.Category);
            Assert.Throws<SynthigyException>(() => results[1].As<object>());
        }

        [Fact]
        public async Task ATopLevelErrorThrows()
        {
            var stub = new Stub().Reply(200, "{\"error\":{\"message\":\"bad\",\"code\":\"NO_OPERATIONS\"}}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().ExecAsync(Array.Empty<Operation>()));
            Assert.Equal("validation", e.Category);
            Assert.False(e.Retryable);
        }

        [Fact]
        public async Task AForbiddenReplyKeepsItsBodyOrFallsBackToForbidden()
        {
            var stub = new Stub()
                .Reply(403, "{\"error\":{\"message\":\"no\",\"code\":\"ENTITY_FORBIDDEN\",\"doc\":\"errors/entity_access\"}}")
                .Reply(403, "nope");
            var c = stub.Client();
            var withBody = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("movie"));
            var bare = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("movie"));
            Assert.Equal(("ENTITY_FORBIDDEN", "errors/entity_access", 403), (withBody.Code, withBody.Doc, withBody.Status));
            Assert.Equal(("FORBIDDEN", "iam"), (bare.Code, bare.Category));
        }

        [Fact]
        public async Task ANonJsonFailureIsAnHttpError()
        {
            var stub = new Stub().Reply(502, "<html>bad gateway</html>");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("movie"));
            Assert.Equal(("HTTP_ERROR", 502, true), (e.Code, e.Status, e.Retryable));
            Assert.Equal("<html>bad gateway</html>", e.Details!.Value.GetString());
        }

        [Fact]
        public async Task TheServerDecidesRetryable()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"m\",\"code\":\"INTERNAL_ERROR\",\"retryable\":false}}]}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("movie"));
            Assert.False(e.Retryable);
        }

        [Fact]
        public async Task ASlowEngineTimesOut()
        {
            var c = new SynthigyClient(new ClientOptions
            {
                Endpoint = "http://engine.test",
                Token = "t",
                Timeout = TimeSpan.FromMilliseconds(50),
                HttpClient = new System.Net.Http.HttpClient(new Slow()),
            });
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("movie"));
            Assert.Equal(("TIMEOUT", "rate_limit"), (e.Code, e.Category));
        }

        sealed class Slow : System.Net.Http.HttpMessageHandler
        {
            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage r, System.Threading.CancellationToken ct)
            {
                await Task.Delay(5000, ct);
                return Stub.Response(200, Stub.Ok("[]"));
            }
        }

        [Fact]
        public async Task TheCallersOwnCancellationStaysACancellation()
        {
            var stub = new Stub { Fallback = _ => throw new TaskCanceledException() };
            using var cts = new System.Threading.CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stub.Client().SearchAsync("movie", ct: cts.Token));
        }
    }
}
