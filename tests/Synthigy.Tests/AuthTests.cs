using System;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class AuthTests
    {
        static SynthigyClient Credentials(Stub stub) => new SynthigyClient(new ClientOptions
        {
            Endpoint = "http://engine.test",
            ClientId = "svc",
            ClientSecret = "s3cr3t",
            HttpClient = new HttpClient(stub),
        });

        static string Token(string t, int expiresIn = 3600) => "{\"access_token\":\"" + t + "\",\"expires_in\":" + expiresIn + "}";

        [Fact]
        public async Task ClientCredentialsMintForThePlatformAudienceAndCache()
        {
            var stub = new Stub().Reply(200, Token("a1")).Reply(200, Stub.Ok("[]")).Reply(200, Stub.Ok("[]"));
            var c = Credentials(stub);
            await c.SearchAsync("movie");
            await c.SearchAsync("movie");
            Assert.Equal(3, stub.Requests.Count);
            Assert.Equal("http://engine.test/oauth/token", stub.Requests[0].Url);
            Assert.Contains("grant_type=client_credentials", stub.Requests[0].Body);
            Assert.Contains("client_id=svc", stub.Requests[0].Body);
            Assert.Contains("audience=https%3A%2F%2Fsynthigy.com", stub.Requests[0].Body);
            Assert.Equal("Bearer a1", stub.Requests[2].Authorization);
        }

        [Fact]
        public async Task A401MintsAgainOnceThenThrowsUnauthorized()
        {
            var stub = new Stub()
                .Reply(200, Token("old")).Reply(401, "")
                .Reply(200, Token("new")).Reply(200, Stub.Ok("[]"))
                .Reply(401, "").Reply(200, Token("newer")).Reply(401, "", "rid-401");
            var c = Credentials(stub);
            await c.SearchAsync("movie");
            Assert.Equal("Bearer new", stub.Requests[3].Authorization);
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.SearchAsync("movie"));
            Assert.Equal(("UNAUTHORIZED", 401, "rid-401"), (e.Code, e.Status, e.RequestId));
        }

        [Fact]
        public async Task ARefusedClientNamesTheFix()
        {
            var stub = new Stub().Reply(401, "{\"error\":\"invalid_client\",\"error_description\":\"unknown client\"}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => Credentials(stub).SearchAsync("movie"));
            Assert.Equal("INVALID_CLIENT", e.Code);
            Assert.Contains("unknown client", e.Message);
            Assert.Contains("client id and secret", e.Hint);
        }

        [Fact]
        public async Task TokenAsyncMintsForAnotherAudience()
        {
            var stub = new Stub().Reply(200, Token("other"));
            var t = await Credentials(stub).TokenAsync(new CallOptions { Audience = "https://api.example.com" });
            Assert.Equal("other", t);
            Assert.Contains("audience=https%3A%2F%2Fapi.example.com", stub.Requests[0].Body);
        }

        [Fact]
        public void WithoutAnyTokenSourceTheErrorTeachesTheFix()
        {
            Env.Without(() =>
            {
                var e = Assert.Throws<SynthigyException>(() => new SynthigyClient(new ClientOptions { Endpoint = "http://engine.test" }));
                Assert.Equal("NO_TOKEN", e.Code);
                Assert.Contains("synthigy exec", e.Message);
                var noEndpoint = Assert.Throws<SynthigyException>(() => new SynthigyClient(new ClientOptions { Token = "t" }));
                Assert.Equal("NO_ENDPOINT", noEndpoint.Code);
            });
        }

        [Fact]
        public void TheEnvironmentSuppliesEndpointAndToken()
        {
            Env.Without(() =>
            {
                Environment.SetEnvironmentVariable("SYNTHIGY_ENDPOINT", "http://from-env.test");
                Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", "env-token");
                var c = new SynthigyClient();
                Assert.Equal("http://from-env.test", c.Endpoint);
                Assert.Equal("env-token", c.TokenAsync().Result);
            });
        }

        [Fact]
        public void ConnectReplacesTheDefaultAndDisconnectClearsIt()
        {
            Assert.Equal("NOT_CONNECTED", Assert.Throws<SynthigyException>(() => SynthigyClient.Default).Code);
            var a = SynthigyClient.Connect(new ClientOptions { Endpoint = "http://a.test", Token = "" });
            Assert.Same(a, SynthigyClient.Default);
            var b = SynthigyClient.Connect(new ClientOptions { Endpoint = "http://b.test", Token = "" });
            Assert.Same(b, SynthigyClient.Default);
            SynthigyClient.Disconnect();
            Assert.Throws<SynthigyException>(() => SynthigyClient.Default);
        }

        [Fact]
        public async Task ASupervisedAskGetsItsTokenOverStdio()
        {
            var parentOut = new AnonymousPipe();
            var childOut = new StringWriter();
            var io = new SupervisedIO(parentOut.Reader, new LineTap(childOut, line =>
            {
                var ask = JsonNode.Parse(line)!;
                Assert.Equal("auth.token", ask["method"]!.GetValue<string>());
                Assert.Equal("https://synthigy.com", ask["params"]!["audience"]!.GetValue<string>());
                parentOut.Write("not json at all");
                parentOut.Write("{\"jsonrpc\":\"1.0\",\"id\":" + ask["id"] + ",\"result\":{\"token\":\"wrong\"}}");
                parentOut.Write("{\"jsonrpc\":\"2.0\",\"id\":" + ask["id"] + ",\"result\":{\"token\":\"piped\",\"expires_in\":\"120\"}}");
            }));
            Assert.Equal("piped", await io.GetTokenAsync("https://synthigy.com", CancellationToken.None));
            Assert.Equal("piped", await io.GetTokenAsync("https://synthigy.com", CancellationToken.None));
            Assert.Single(childOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }

        [Fact]
        public async Task AParentThatHangsUpFailsTheAskFast()
        {
            var io = new SupervisedIO(new StringReader(""), new StringWriter());
            var started = DateTime.UtcNow;
            var e = await Assert.ThrowsAsync<SynthigyException>(() => io.GetTokenAsync("", CancellationToken.None));
            Assert.Equal("NO_TOKEN", e.Code);
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
        }

        [Fact]
        public async Task ADeniedAskCarriesTheParentsMessage()
        {
            var parentOut = new AnonymousPipe();
            var io = new SupervisedIO(parentOut.Reader, new LineTap(new StringWriter(), line =>
                parentOut.Write("{\"jsonrpc\":\"2.0\",\"id\":" + JsonNode.Parse(line)!["id"] + ",\"error\":{\"message\":\"profile has no client\"}}")));
            var e = await Assert.ThrowsAsync<SynthigyException>(() => io.GetTokenAsync("", CancellationToken.None));
            Assert.Equal(("NO_TOKEN", "profile has no client"), (e.Code, e.Message));
        }
    }

    [CollectionDefinition("env", DisableParallelization = true)]
    public class EnvCollection
    {
    }

    public static class Env
    {
        static readonly string[] Keys = { "SYNTHIGY_ENDPOINT", "SYNTHIGY_TOKEN", "SYNTHIGY_SUPERVISED", "SYNTHIGY_AUDIENCE" };

        public static void Without(Action body)
        {
            var saved = Array.ConvertAll(Keys, Environment.GetEnvironmentVariable);
            foreach (var k in Keys) Environment.SetEnvironmentVariable(k, null);
            try { body(); }
            finally { for (var i = 0; i < Keys.Length; i++) Environment.SetEnvironmentVariable(Keys[i], saved[i]); }
        }
    }

    public sealed class AnonymousPipe
    {
        readonly System.Collections.Concurrent.BlockingCollection<string> lines = new System.Collections.Concurrent.BlockingCollection<string>();
        public TextReader Reader => new BlockingReader(lines);
        public void Write(string line) => lines.Add(line);

        sealed class BlockingReader : TextReader
        {
            readonly System.Collections.Concurrent.BlockingCollection<string> lines;
            public BlockingReader(System.Collections.Concurrent.BlockingCollection<string> lines) => this.lines = lines;
            public override string? ReadLine() => lines.Take();
        }
    }

    public sealed class LineTap : TextWriter
    {
        readonly TextWriter inner;
        readonly Action<string> onLine;
        public LineTap(TextWriter inner, Action<string> onLine) { this.inner = inner; this.onLine = onLine; }
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(string? value)
        {
            inner.Write(value);
            foreach (var line in (value ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries)) onLine(line);
        }
    }
}
