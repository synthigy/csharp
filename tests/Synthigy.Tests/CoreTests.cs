using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class Movie
    {
        public string Xid { get; set; } = "";
        public string Title { get; set; } = "";
        public int ReleaseYear { get; set; }
    }

    public class CoreTests
    {
        static readonly CallOptions Acting = new CallOptions { ActingSession = "user-1", KeyFormat = "camel" };

        [Fact]
        public async Task EveryVerbForwardsActingSessionAndKeyFormat()
        {
            var stub = new Stub { Fallback = s => Stub.Response(200, Stub.Ok(s.Json!["operations"]![0]!["op"]!.GetValue<string>() switch
            {
                "get" or "sync" or "stack" or "whoami" or "deploy" => "{\"count\":1}",
                "delete" => "true",
                "release" => "1",
                "slice" => "{\"actors\":true}",
                _ => "[]",
            })) };
            var c = stub.Client();
            var sel = Selection.Fields("title");
            var calls = new List<Func<Task>>
            {
                () => c.SearchAsync("movie", null, sel, Acting),
                () => c.SearchAsync<Movie>("movie", null, sel, Acting),
                () => c.GetAsync("movie", new Args { ["xid"] = "x" }, sel, Acting),
                () => c.GetAsync<Movie>("movie", new Args { ["xid"] = "x" }, sel, Acting),
                () => c.SyncAsync("movie", new { title = "A" }, Acting),
                () => c.StackAsync("movie", new { title = "A" }, Acting),
                () => c.SyncManyAsync("movie", new object[] { new { title = "A" } }, Acting),
                () => c.StackManyAsync("movie", new object[] { new { title = "A" } }, Acting),
                () => c.SliceAsync("movie", null, Selection.Fields("actors"), Acting),
                () => c.DeleteAsync("movie", new { xid = "x" }, Acting),
                () => c.PurgeAsync("movie", null, sel, Acting),
                () => c.ClaimAsync("movie", new Args { ["_limit"] = 1 }, sel, Acting),
                () => c.ClaimAsync<Movie>("movie", new Args { ["_limit"] = 1 }, sel, Acting),
                () => c.RenewAsync("movie", new[] { "x" }, null, Acting),
                () => c.ReleaseAsync("movie", new[] { "x" }, Acting),
                () => c.SqlTemplateAsync("SELECT 1", null, Acting),
                () => c.SqlTemplateAsync<Movie>("SELECT 1", null, Acting),
                () => c.QueryAsync("movie\n  title", null, Acting),
                () => c.QueryAsync<Movie>("movie\n  title", null, Acting),
                () => c.QueryRecordsAsync("movie\n  title", null, Acting),
                () => c.SearchTreeAsync("node", "parent", null, sel, Acting),
                () => c.GetTreeAsync("node", "r", "parent", sel, Acting),
                () => c.GetTreeFlatAsync("node", "r", "parent", sel, Acting),
                () => c.DeployedModelAsync(Acting),
                () => c.RuntimeModelAsync(Acting),
                () => c.WhoamiAsync(Acting),
                () => c.DeployAsync("export", Acting),
                () => c.DestroyAsync("ds", Acting),
                () => c.ExecAsync(new[] { Ops.Search("movie", null, sel) }, Acting),
            };
            foreach (var call in calls) await call();
            Assert.Equal(calls.Count, stub.Requests.Count);
            foreach (var r in stub.Requests)
            {
                Assert.Equal("http://engine.test/data", r.Url);
                Assert.Equal("Bearer t0", r.Authorization);
                Assert.Equal("user-1", r.Json!["acting_sid"]!.GetValue<string>());
                Assert.Equal("camel", r.Json!["key_format"]!.GetValue<string>());
            }
        }

        [Fact]
        public async Task TheClientKeyFormatIsTheDefaultAndACallOverridesIt()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[]")).Reply(200, Stub.Ok("[]"));
            var c = stub.Client(keyFormat: "kebab");
            await c.SearchAsync("movie");
            await c.SearchAsync("movie", options: new CallOptions { KeyFormat = "snake" });
            Assert.Equal("kebab", stub.Requests[0].Json!["key_format"]!.GetValue<string>());
            Assert.Equal("snake", stub.Requests[1].Json!["key_format"]!.GetValue<string>());
            Assert.False(stub.Requests[0].Json!.ContainsKey("acting_sid"));
        }

        [Fact]
        public async Task SelectionsTravelInTheWireShape()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[]"));
            await stub.Client().SearchAsync("movie", new Args { ["title"] = Filter.Eq("A"), ["_limit"] = 5 }, new Selection
            {
                ["title"] = null,
                ["genres"] = Selection.Fields("name"),
                ["actors"] = Selection.Rel(Selection.Fields("name"), new Args { ["_limit"] = 2 }, "cast"),
                ["tags"] = new[] { "label" },
            });
            var op = stub.Requests[0].Json!["operations"]![0]!;
            Assert.Equal("search", op["op"]!.GetValue<string>());
            Assert.Equal("{\"_eq\":\"A\"}", op["args"]!["title"]!.ToJsonString());
            var s = op["selections"]!;
            Assert.Null(s["title"]);
            Assert.Equal("[{\"selections\":{\"name\":null}}]", s["genres"]!.ToJsonString());
            Assert.Equal("[{\"selections\":{\"name\":null},\"args\":{\"_limit\":2},\"alias\":\"cast\"}]", s["actors"]!.ToJsonString());
            Assert.Equal("[{\"selections\":{\"label\":null}}]", s["tags"]!.ToJsonString());
        }

        [Fact]
        public async Task TypedReadsDecodeSnakeCaseIntoProperties()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[{\"xid\":\"x1\",\"title\":\"Alien\",\"release_year\":1979}]"));
            var movies = await stub.Client().SearchAsync<Movie>("movie");
            Assert.Equal(1979, Assert.Single(movies).ReleaseYear);
        }

        [Fact]
        public async Task WritesAreSilentUnlessReturning()
        {
            var stub = new Stub().Reply(200, Stub.Ok("{\"count\":2}")).Reply(200, Stub.Ok("[{\"xid\":\"a\"},{\"xid\":\"b\"}]"));
            var c = stub.Client();
            var silent = await c.SyncManyAsync("movie", new object[] { new { title = "A" }, new { title = "B" } });
            var echoed = await c.SyncManyAsync("movie", new object[] { new { title = "A" }, new { title = "B" } }, new CallOptions { Returning = true });
            Assert.Equal(2, silent.Count);
            Assert.Empty(silent.Records);
            Assert.Equal(new[] { "a", "b" }, echoed.Records.Select(r => r["xid"]!.GetValue<string>()));
            Assert.False(stub.Requests[0].Json!["operations"]![0]!["returning"]!.GetValue<bool>());
            Assert.True(stub.Requests[1].Json!["operations"]![0]!["returning"]!.GetValue<bool>());
        }

        [Fact]
        public async Task DeleteAndDestroyAnswerTrue()
        {
            var stub = new Stub().Reply(200, Stub.Ok("true")).Reply(200, Stub.Ok("true"));
            var c = stub.Client();
            Assert.True(await c.DeleteAsync("movie", new { xid = "x" }));
            Assert.True(await c.DestroyAsync("ds1"));
            var destroy = stub.Requests[1].Json!["operations"]![0]!;
            Assert.Equal("{\"op\":\"delete\",\"entity\":\"dataset\",\"data\":{\"xid\":\"ds1\"}}", destroy.ToJsonString());
        }

        [Fact]
        public async Task ABareXsqlBodyGetsAVerbHeader()
        {
            var stub = new Stub().Reply(200, Stub.Ok("[]")).Reply(200, Stub.Ok("null")).Reply(200, Stub.Ok("[]"));
            var c = stub.Client();
            await c.QueryAsync("movie\n  title", new Dictionary<string, object?> { ["since"] = 1990 });
            await c.QueryOneAsync<Movie>("movie (xid = ?x)\n  title", null, new CallOptions { WireOp = "get" });
            await c.QueryAsync("@search movies\nmovie\n  title");
            Assert.Equal("@search _q\nmovie\n  title", stub.Requests[0].Json!["operations"]![0]!["xsql"]!.GetValue<string>());
            Assert.Equal(1990, stub.Requests[0].Json!["operations"]![0]!["params"]!["since"]!.GetValue<int>());
            Assert.StartsWith("@get _q\n", stub.Requests[1].Json!["operations"]![0]!["xsql"]!.GetValue<string>());
            Assert.Equal("@search movies\nmovie\n  title", stub.Requests[2].Json!["operations"]![0]!["xsql"]!.GetValue<string>());
        }

        [Fact]
        public async Task TreeReadsComposeUnlessRaw()
        {
            const string rows = "[{\"xid\":\"r\",\"parent\":null},{\"xid\":\"a\",\"parent\":{\"xid\":\"r\"}},{\"xid\":\"b\",\"parent\":{\"xid\":\"a\"}}]";
            var stub = new Stub().Reply(200, Stub.Ok(rows)).Reply(200, Stub.Ok(rows)).Reply(200, Stub.Ok(rows));
            var c = stub.Client();
            var tree = await c.GetTreeAsync("node", "r", "parent", Selection.Fields("xid"));
            var forest = await c.SearchTreeAsync("node", "parent", null, Selection.Fields("xid"));
            var flat = await c.SearchTreeAsync("node", "parent", null, Selection.Fields("xid"), new CallOptions { Raw = true });
            Assert.Equal("b", tree!["_children"]![0]!["_children"]![0]!["xid"]!.GetValue<string>());
            Assert.Equal("r", Assert.Single(forest)["xid"]!.GetValue<string>());
            Assert.Equal(3, flat.Count);
        }

        [Fact]
        public async Task SchemaLintAndCompileUseTheirRoutes()
        {
            var stub = new Stub()
                .Reply(200, "{\"entities\":{}}")
                .Reply(200, "{\"diagnostics\":[{\"severity\":\"error\",\"message\":\"m\",\"from\":1,\"to\":2,\"start\":{\"line\":1,\"col\":2}}]}")
                .Reply(200, "{\"results\":[{\"ok\":true,\"operation\":{\"op\":\"search\",\"entity\":\"movie\"}}]}");
            var c = stub.Client();
            await c.SchemaAsync(new[] { "movie", "actor" });
            var diags = await c.LintAsync("movie", new CallOptions { LintEntity = "movie" });
            var op = await c.CompileAsync("movie\n  title");
            Assert.Equal("http://engine.test/schema?entities=movie%2Cactor", stub.Requests[0].Url);
            Assert.Equal(HttpMethod.Get, stub.Requests[0].Method);
            Assert.Equal(2, Assert.Single(diags).Start!.Col);
            Assert.Equal("movie", stub.Requests[1].Json!["entity"]!.GetValue<string>());
            Assert.Equal("http://engine.test/compile", stub.Requests[2].Url);
            Assert.Equal("movie", op["entity"]!.GetValue<string>());
        }

        [Fact]
        public void XidsHaveTheEngineShape()
        {
            Assert.Equal("1111111111111111111111", Xid.Encode(new byte[16]));
            var one = new byte[16];
            one[15] = 1;
            Assert.Equal("1111111111111111111112", Xid.Encode(one));
            var x = Xid.New();
            Assert.Equal(22, x.Length);
            Assert.DoesNotContain(x, ch => "0OIl".Contains(ch));
            Assert.NotEqual(x, Xid.New());
        }
    }
}
