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
    public class MoreErrorAuthTests
    {
        [Theory]
        [InlineData("UNAUTHORIZED", "auth", false)]
        [InlineData("ROW_FORBIDDEN", "iam", false)]
        [InlineData("XSQL_PARSE_ERROR", "validation", false)]
        [InlineData("UNKNOWN_ENTITY", "not_found", false)]
        [InlineData("UNIQUE_VIOLATION", "conflict", false)]
        [InlineData("TIMEOUT", "rate_limit", true)]
        [InlineData("SERVER_BUSY", "rate_limit", true)]
        [InlineData("BAD_DATA_SHAPE", "validation", false)]
        [InlineData("REF_NOT_FOUND", "not_found", false)]
        [InlineData("GUARD_VIOLATION", "conflict", false)]
        [InlineData("DB_UNAVAILABLE", "internal", true)]
        [InlineData("DB_ERROR", "internal", false)]
        [InlineData("NETWORK_ERROR", "network", true)]
        [InlineData("INTERNAL_ERROR", "internal", true)]
        [InlineData("FILES_MIGRATING", "internal", true)]
        [InlineData("NO_TOKEN", "auth", false)]
        [InlineData("NOT_CONNECTED", "validation", false)]
        [InlineData("UNKNOWN_GRANTEE", "validation", false)]
        [InlineData("SOMETHING_NEW", "internal", false)]
        public void CodesHaveTheirCategory(string code, string category, bool retryable)
        {
            var e = new SynthigyException("m", code);
            Assert.Equal((category, retryable), (e.Category, e.Retryable));
        }

        [Fact]
        public void AnErrorPrintsItsMessageAndCode() =>
            Assert.Equal("synthigy: boom (INTERNAL_ERROR)", new SynthigyException("boom", "INTERNAL_ERROR").ToString());

        [Fact]
        public async Task AnErrorWithoutRuleOrDocLeavesThemNull()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"m\",\"code\":\"UNKNOWN_ENTITY\"}}]}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("x"));
            Assert.Null(e.Rule);
            Assert.Null(e.Doc);
            Assert.Null(e.Attribute);
        }

        [Fact]
        public async Task EveryEndpointKeepsDocRuleAndAttribute()
        {
            const string err = "{\"error\":{\"message\":\"m\",\"code\":\"INVALID_BODY\",\"rule\":\"r1\",\"doc\":\"errors/r1\",\"attribute\":\"a1\"}}";
            var stub = new Stub { Fallback = _ => Stub.Response(400, err) };
            var c = stub.Client();
            var calls = new List<Func<Task>>
            {
                () => c.SearchAsync("movie"),
                () => c.SchemaAsync(),
                () => c.LintAsync("x"),
                () => c.CompileAsync("x"),
                () => c.SubscribeAsync(new Descriptor(new[] { "a" })),
                () => c.SubscriptionsAsync(),
            };
            foreach (var call in calls)
            {
                var e = await Assert.ThrowsAsync<SynthigyException>(call);
                Assert.Equal(("INVALID_BODY", "r1", "errors/r1", "a1", 400), (e.Code, e.Rule, e.Doc, e.Attribute, e.Status));
            }
        }

        [Fact]
        public async Task OtherOAuthRefusalsHaveTheirOwnCodes()
        {
            foreach (var (refusal, code) in new[] { ("invalid_scope", "INVALID_SCOPE"), ("invalid_target", "INVALID_AUDIENCE"), ("access_denied", "UNAUTHORIZED") })
            {
                var stub = new Stub().Reply(400, "{\"error\":\"" + refusal + "\"}");
                var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(stub) });
                Assert.Equal(code, (await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("m"))).Code);
            }
            var plain = new Stub().Reply(500, "oops");
            var pc = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(plain) });
            var pe = await Assert.ThrowsAsync<SynthigyException>(() => pc.SearchAsync("m"));
            Assert.Equal(("UNAUTHORIZED", 500), (pe.Code, pe.Status));
            Assert.Contains("oops", pe.Message);
        }

        [Fact]
        public async Task ConcurrentCallsShareOneMint()
        {
            var mints = 0;
            var stub = new Stub
            {
                Fallback = s =>
                {
                    if (s.Url.EndsWith("/oauth/token")) { Interlocked.Increment(ref mints); Thread.Sleep(50); return Stub.Response(200, "{\"access_token\":\"t\",\"expires_in\":3600}"); }
                    return Stub.Response(200, Stub.Ok("[]"));
                },
            };
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(new Locked(stub)) });
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => c.SearchAsync("m")));
            Assert.Equal(1, mints);
        }

        [Fact]
        public async Task ATokenAboutToExpireIsMintedAgain()
        {
            var stub = new Stub()
                .Reply(200, "{\"access_token\":\"short\",\"expires_in\":10}").Reply(200, Stub.Ok("[]"))
                .Reply(200, "{\"access_token\":\"next\",\"expires_in\":3600}").Reply(200, Stub.Ok("[]"));
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(stub) });
            await c.SearchAsync("m");
            await c.SearchAsync("m");
            Assert.Equal("Bearer next", stub.Requests[3].Authorization);
        }

        [Fact]
        public async Task AStaticTokenIsNotRetriedOn401()
        {
            var stub = new Stub().Reply(401, "");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("m"));
            Assert.Equal("UNAUTHORIZED", e.Code);
            Assert.Single(stub.Requests);
        }

        [Fact]
        public async Task ThePipeBeatsTheEnvTokenAndA401AsksAgain()
        {
            var pipe = new AnonymousPipe();
            var asks = new List<JsonNode>();
            var tokens = new Queue<string>(new[] { "stale", "fresh" });
            SupervisedIO.Override = new SupervisedIO(pipe.Reader, new LineTap(new System.IO.StringWriter(), line =>
            {
                var ask = JsonNode.Parse(line)!;
                lock (asks) asks.Add(ask);
                pipe.Write("{\"jsonrpc\":\"2.0\",\"id\":" + ask["id"] + ",\"result\":{\"token\":\"" + tokens.Dequeue() + "\",\"expires_in\":300}}");
            }));
            try
            {
                var stub = new Stub().Reply(401, "").Reply(200, Stub.Ok("[]"));
                Env.Without(() =>
                {
                    Environment.SetEnvironmentVariable("SYNTHIGY_SUPERVISED", "1");
                    Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", "env-token");
                    var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", HttpClient = new HttpClient(stub) });
                    c.SearchAsync("m").GetAwaiter().GetResult();
                });
                Assert.Equal(new[] { "Bearer stale", "Bearer fresh" }, stub.Requests.Select(r => r.Authorization));
                Assert.Equal(2, asks.Count);
                Assert.NotEqual(asks[0]["id"]!.ToJsonString(), asks[1]["id"]!.ToJsonString());
            }
            finally
            {
                SupervisedIO.Override = null;
            }
        }

        [Fact]
        public async Task AMalformedLineDoesNotKillTheReader()
        {
            var pipe = new AnonymousPipe();
            var n = 0;
            var io = new SupervisedIO(pipe.Reader, new LineTap(new System.IO.StringWriter(), line =>
            {
                var id = JsonNode.Parse(line)!["id"];
                pipe.Write("{\"jsonrpc\":\"2.0\",\"id\":");
                pipe.Write("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"token\":\"t" + (++n) + "\",\"expires_in\":0}}");
            }));
            Assert.Equal("t1", await io.GetTokenAsync("a", CancellationToken.None));
            Assert.Equal("t2", await io.GetTokenAsync("a", CancellationToken.None));
        }

        [Fact]
        public async Task ConcurrentSupervisedAsksShareOneTokenRequest()
        {
            var pipe = new AnonymousPipe();
            var asks = 0;
            var io = new SupervisedIO(pipe.Reader, new LineTap(new System.IO.StringWriter(), line =>
            {
                Interlocked.Increment(ref asks);
                var id = JsonNode.Parse(line)!["id"];
                _ = Task.Run(async () =>
                {
                    await Task.Delay(100);
                    pipe.Write("{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"result\":{\"token\":\"t\",\"expires_in\":3600}}");
                });
            }));
            var tokens = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => io.GetTokenAsync("a", CancellationToken.None)));
            Assert.All(tokens, t => Assert.Equal("t", t));
            Assert.Equal(1, Volatile.Read(ref asks));
        }

        [Fact]
        public async Task AnAnswerWithoutATokenIsNoToken()
        {
            var pipe = new AnonymousPipe();
            var io = new SupervisedIO(pipe.Reader, new LineTap(new System.IO.StringWriter(), line =>
                pipe.Write("{\"jsonrpc\":\"2.0\",\"id\":" + JsonNode.Parse(line)!["id"] + ",\"result\":{}}")));
            var e = await Assert.ThrowsAsync<SynthigyException>(() => io.GetTokenAsync("", CancellationToken.None));
            Assert.Equal(("NO_TOKEN", "auth.token response carried no token"), (e.Code, e.Message));
        }

        sealed class Locked : DelegatingHandler
        {
            readonly object gate = new object();
            public Locked(HttpMessageHandler inner) : base(inner) { }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            {
                lock (gate) return Task.FromResult(base.SendAsync(r, ct).GetAwaiter().GetResult());
            }
        }
    }
}
