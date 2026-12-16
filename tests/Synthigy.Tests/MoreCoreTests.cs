using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class MoreCoreTests
    {
        static JsonNode Op(Stub stub, int i = 0) => stub.Requests[i].Json!["operations"]![0]!;

        [Fact]
        public async Task GetSendsFlatArgsAndAnswersNullForNoRecord()
        {
            var stub = new Stub().Reply(200, Stub.Ok("null")).Reply(200, Stub.Ok("null"));
            var c = stub.Client();
            Assert.Null(await c.GetAsync("movie", new Args { ["xid"] = "m1" }, Selection.Fields("title")));
            Assert.Null(await c.GetAsync<Movie>("movie", new Args { ["xid"] = "m1" }));
            Assert.Equal("{\"op\":\"get\",\"entity\":\"movie\",\"args\":{\"xid\":\"m1\"},\"selections\":{\"title\":null}}", Op(stub).ToJsonString());
        }

        [Fact]
        public async Task WriteVerbsHaveTheirOpShapes()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(200, Stub.Ok("{\"count\":1}")) };
            var c = stub.Client();
            await c.SyncAsync("movie", new Dictionary<string, object?> { ["title"] = "A" });
            await c.StackAsync("movie", new { Title = "B", ReleaseYear = 1999 }, new CallOptions { Returning = true });
            Assert.Equal("{\"op\":\"sync\",\"entity\":\"movie\",\"data\":{\"title\":\"A\"},\"returning\":false}", Op(stub, 0).ToJsonString());
            Assert.Equal("{\"op\":\"stack\",\"entity\":\"movie\",\"data\":{\"title\":\"B\",\"release_year\":1999},\"returning\":true}", Op(stub, 1).ToJsonString());
        }

        [Fact]
        public async Task SyncManySendsOneOpWithEveryRecord()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"count\":3}"));
            var r = await stub.Client().SyncManyAsync("movie", Enumerable.Range(1, 3).Select(i => (object)new { title = "m" + i }));
            Assert.Equal(3, r.Count);
            Assert.Single(stub.Requests[0].Json!["operations"]!.AsArray());
            Assert.Equal(3, Op(stub)["data"]!.AsArray().Count);
        }

        [Fact]
        public async Task SliceDecodesTheRelationMap()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"actors\":true,\"genres\":false}"));
            var r = await stub.Client().SliceAsync("movie", null, Selection.Fields("actors", "genres"));
            Assert.True(r["actors"]);
            Assert.False(r["genres"]);
        }

        [Fact]
        public async Task PurgeAnswersTheRawData()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"xid\":\"gone\"}"));
            var r = await stub.Client().PurgeAsync("movie", new Args { ["xid"] = Filter.Eq("gone") });
            Assert.Equal("gone", r!["xid"]!.GetValue<string>());
        }

        [Fact]
        public async Task ClaimRenewAndReleaseSendTheirOps()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[{\"xid\":\"j-1\"}]")).Reply(200, Stub.Ok("[{\"xid\":\"j-1\"}]")).Reply(200, Stub.Ok("1"));
            var c = stub.Client();
            var rows = await c.ClaimAsync("job", new Args { ["_limit"] = 2 }, Selection.Fields("xid"));
            Assert.Equal("j-1", rows[0]["xid"]!.GetValue<string>());
            var claim = stub.Requests[0].Json!["operations"]![0]!;
            Assert.Equal("claim", claim["op"]!.GetValue<string>());
            Assert.Equal(2, claim["args"]!["_limit"]!.GetValue<int>());
            await c.RenewAsync("job", new[] { "j-1", "j-2" });
            var renew = stub.Requests[1].Json!["operations"]![0]!;
            Assert.Equal("claim", renew["op"]!.GetValue<string>());
            Assert.Equal(2, renew["args"]!["xid"]!["_in"]!.AsArray().Count);
            Assert.Equal(2, renew["args"]!["_limit"]!.GetValue<int>());
            Assert.True(renew["selections"]!.AsObject().ContainsKey("xid"));
            Assert.Empty(await c.RenewAsync("job", new string[0]));
            Assert.Equal(1, await c.ReleaseAsync("job", new[] { "j-1" }));
            var release = stub.Requests[2].Json!["operations"]![0]!;
            Assert.Equal("release", release["op"]!.GetValue<string>());
            Assert.Equal(3, stub.Requests.Count);
        }

        [Fact]
        public async Task ReleaseOfAnotherHoldersRowIsRecordLocked()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"code\":\"RECORD_LOCKED\",\"message\":\"held\"}}]}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().ReleaseAsync("job", new[] { "j-1" }));
            Assert.Equal("RECORD_LOCKED", e.Code);
        }

        [Fact]
        public async Task DeleteAnswersFalseWhenTheEngineSaysSo()
        {
            var stub = new Stub().Reply(200, Stub.Ok("false"));
            Assert.False(await stub.Client().DeleteAsync("movie", new { xid = "x" }));
        }

        [Fact]
        public async Task DeploySendsTheExportVerbatim()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"deployed\":true,\"version\":\"1.0.0\",\"dataset\":\"ds9\"}"));
            var ack = await stub.Client().DeployAsync("[\"~#transit\",{}]");
            Assert.Equal("[\"~#transit\",{}]", Op(stub)["data"]!.GetValue<string>());
            Assert.Equal((true, "1.0.0", "ds9"), (ack.Deployed, ack.Version, ack.Dataset));
        }

        [Fact]
        public async Task DestroyAnswersTrueWhateverTheEngineSends()
        {
            var stub = new Stub().Reply(200, Stub.Ok("null"));
            Assert.True(await stub.Client().DestroyAsync("ds"));
        }

        [Fact]
        public async Task WhoamiDecodesTheIdentity()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"xid\":\"u1\",\"name\":\"svc\",\"active\":true,\"superuser\":false,\"roles\":[\"Reader\"],\"groups\":[],\"client\":{\"id\":\"svc\",\"may_act\":true}}"));
            var me = await stub.Client().WhoamiAsync(new CallOptions { ActingSession = "u2" });
            Assert.Equal(("u1", true, "Reader", true), (me.Xid, me.Active, me.Roles.Single(), me.Client!.MayAct));
            Assert.Equal("{\"op\":\"whoami\"}", Op(stub).ToJsonString());
        }

        [Fact]
        public async Task SqlTemplateSendsPositionalOrNamedParams()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[{\"n\":1}]")).Reply(200, Stub.Ok("[]")).Reply(200, Stub.Ok("[]"));
            var c = stub.Client();
            var rows = await c.SqlTemplateAsync("SELECT count(*) n FROM {movie} WHERE {movie.release_year} > ?", new object[] { 1990 });
            await c.SqlTemplateAsync("SELECT 1 WHERE ?since > 0", new Dictionary<string, object?> { ["since"] = 1 });
            await c.SqlTemplateAsync("SELECT 1");
            Assert.Equal(1, rows[0]["n"]!.GetValue<int>());
            Assert.Equal("[1990]", Op(stub, 0)["params"]!.ToJsonString());
            Assert.Equal("{\"since\":1}", Op(stub, 1)["params"]!.ToJsonString());
            Assert.Equal("[]", Op(stub, 2)["params"]!.ToJsonString());
        }

        [Fact]
        public async Task TypedReadsOfNothingAreEmptyNotNull()
        {
            var stub = new Stub().Reply(200, Stub.Ok("null")).Reply(200, Stub.Ok("[]"));
            var c = stub.Client();
            Assert.Empty(await c.SearchAsync<Movie>("movie"));
            Assert.Empty(await c.QueryAsync<Movie>("movie\n  title"));
        }

        [Fact]
        public async Task ATypedReadThatDoesNotFitIsAnInternalError()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[{\"release_year\":\"not a number\"}]"));
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync<Movie>("movie"));
            Assert.Equal("INTERNAL_ERROR", e.Code);
        }

        [Fact]
        public async Task ExecBatchesOpsInOneRequestAndDecodesEachResult()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":true,\"data\":[{\"title\":\"A\",\"xid\":\"1\",\"release_year\":1}]},{\"ok\":true,\"data\":{\"count\":2}}]}", "rid-1");
            var results = await stub.Client().ExecAsync(new[] { Ops.Search("movie", null, Selection.Fields("title")), Ops.Sync("movie", new[] { new { title = "a" }, new { title = "b" } }) });
            Assert.Single(stub.Requests);
            Assert.Equal("A", results[0].As<List<Movie>>()!.Single().Title);
            Assert.Equal(2, results[1].Data!["count"]!.GetValue<int>());
            Assert.All(results, r => Assert.Equal("rid-1", r.RequestId));
        }

        [Fact]
        public async Task AnEmptyStaticTokenSendsNoAuthorization()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[]"));
            await stub.Client(token: "").SearchAsync("movie");
            Assert.Null(stub.Requests[0].Authorization);
        }

        [Fact]
        public async Task EveryRequestCarriesARequestId()
        {
            var ids = new List<string>();
            var handler = new Stub { Fallback = _ => Stub.Response(200, Stub.Ok("[]")) };
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://e.test", Token = "t", HttpClient = new System.Net.Http.HttpClient(new Capture(ids, handler)) });
            await c.SearchAsync("a");
            await c.SearchAsync("b");
            Assert.Equal(2, ids.Distinct().Count());
            Assert.All(ids, id => Assert.Equal(16, id.Length));
        }

        sealed class Capture : System.Net.Http.DelegatingHandler
        {
            readonly List<string> ids;
            public Capture(List<string> ids, System.Net.Http.HttpMessageHandler inner) : base(inner) => this.ids = ids;
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage r, System.Threading.CancellationToken ct)
            {
                ids.Add(r.Headers.GetValues("X-Request-Id").Single());
                return base.SendAsync(r, ct);
            }
        }

        [Fact]
        public async Task SchemaWithoutNamesHasNoQuery()
        {
            var stub = new Stub().Reply(200, "{\"entities\":{\"movie\":{}}}");
            var s = await stub.Client().SchemaAsync();
            Assert.Equal("http://engine.test/schema", stub.Requests[0].Url);
            Assert.True(s["entities"]!.AsObject().ContainsKey("movie"));
        }

        [Fact]
        public async Task LintWithNoDiagnosticsIsAnEmptyList()
        {
            var stub = new Stub().Reply(200, "{}");
            Assert.Empty(await stub.Client().LintAsync("movie\n  title"));
        }

        [Fact]
        public async Task ARefusedCompileThrowsTheOpsError()
        {
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"unexpected\",\"code\":\"XSQL_PARSE_ERROR\",\"line\":2,\"col\":3}}]}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().CompileAsync("movie (("));
            Assert.Equal(("XSQL_PARSE_ERROR", 2, 3), (e.Code, e.Line, e.Col));
        }

        [Fact]
        public async Task ModelsAnswerTheRawData()
        {
            var stub = new Stub().Reply(200, Stub.Ok("\"transit-string\"")).Reply(200, Stub.Ok("{\"entities\":[]}"));
            var c = stub.Client();
            Assert.Equal("transit-string", (await c.DeployedModelAsync())!.GetValue<string>());
            Assert.NotNull((await c.RuntimeModelAsync())!["entities"]);
            Assert.Equal("{\"op\":\"runtime-model\"}", Op(stub, 1).ToJsonString());
        }

        [Fact]
        public async Task AnXsqlBodyWithLeadingWhitespaceBeforeItsVerbIsLeftAlone()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[]"));
            await stub.Client().QueryAsync("\n  @search q\nmovie\n  title");
            Assert.Equal("\n  @search q\nmovie\n  title", Op(stub)["xsql"]!.GetValue<string>());
        }
    }
}
