using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Synthigy.LiveTests.Live;

namespace Synthigy.LiveTests
{
    [Collection("live")]
    public class CoreLiveTests
    {
        const string E = "SYNTHIGY_ENDPOINT", Id = "SYNTHIGY_CLIENT_ID", Secret = "SYNTHIGY_CLIENT_SECRET";

        [LiveFact(E, Id, Secret)]
        public async Task TheSharedClientServesEveryVerb()
        {
            SynthigyClient.Connect(new ClientOptions { Endpoint = Endpoint, ClientId = Env(Id), ClientSecret = Env(Secret) });
            try
            {
                Assert.NotEmpty(await SynthigyClient.Default.TokenAsync());
                var rows = await SynthigyClient.Default.SearchAsync(Entity, new Args { ["_limit"] = 3 }, Selection.Fields("name"));
                Assert.NotEmpty(rows);
            }
            finally
            {
                SynthigyClient.Disconnect();
            }
        }

        [LiveFact(E, Id, Secret)]
        public async Task ClientCredentialsMintAToken()
        {
            using var c = Client();
            Assert.NotEmpty(await c.TokenAsync());
            var me = await c.WhoamiAsync();
            Assert.Equal(Env(Id), me.Client?.Id);
            Assert.True(me.Superuser);
        }

        [LiveFact(E, Id, Secret)]
        public async Task SchemaListsTheEntities()
        {
            using var c = Client();
            var schema = await c.SchemaAsync();
            Assert.True(schema.ContainsKey("entities"));
        }

        [LiveFact(E, Id, Secret)]
        public async Task SearchAnswersRowsWithXids()
        {
            using var c = Client();
            var rows = await c.SearchAsync(Entity, new Args { ["_limit"] = 3 }, Selection.Fields("xid"));
            Assert.NotEmpty(rows);
            Assert.All(rows, r => Assert.NotNull(Str(r["xid"])));
        }

        [LiveFact(E, Id, Secret)]
        public async Task SqlTemplateCounts()
        {
            using var c = Client();
            var rows = await c.SqlTemplateAsync("SELECT count(*) AS n FROM {" + Entity + "}");
            Assert.True(Num(Assert.Single(rows)["n"]) > 0);
        }

        [LiveFact(E, Id, Secret)]
        public async Task RuntimeModelIsNotEmpty()
        {
            using var c = Client();
            var rm = await c.RuntimeModelAsync();
            Assert.NotNull(rm);
            Assert.NotEmpty(rm!.ToJsonString().Trim('{', '}', '[', ']'));
        }

        [LiveFact(E, Id, Secret)]
        public async Task AnUnknownSessionIsRefused()
        {
            using var c = Client();
            var e = await Refused(() => c.SearchAsync(Entity, new Args { ["_limit"] = 1 }, Selection.Fields("xid"),
                new CallOptions { ActingSession = "definitely-not-a-real-session-xid" }));
            Assert.Equal("SESSION_NOT_FOUND", e.Code);
        }

        [LiveFact(E, Id, Secret)]
        public async Task ASeededSessionRunsWhoamiAsItsUser()
        {
            using var c = Client();
            var person = await c.SyncAsync("User", new Dictionary<string, object?> { ["name"] = "cs-acting-" + Xid.New(), ["active"] = true, ["type"] = "PERSON" }, new CallOptions { Returning = true });
            var xid = person!["xid"]!.GetValue<string>();
            try
            {
                var sid = await c.SeedSessionAsync(xid);
                Assert.Equal(xid, (await c.WhoamiAsync(new CallOptions { ActingSession = sid })).Xid);
                Assert.True((await c.WhoamiAsync()).Client!.MayAct);
            }
            finally { await c.DeleteAsync("User", new Dictionary<string, object?> { ["xid"] = xid }); }
        }

        [LiveFact(E, Id, Secret)]
        public async Task AnOperationEntryCountsRelatedRows()
        {
            using var c = Client();
            var sel = new Selection
            {
                ["title"] = null,
                ["actors"] = new List<object?> { new Dictionary<string, object?> { ["alias"] = "cast", ["op"] = "count" } },
            };
            var rows = await c.SearchAsync("movie", new Args { ["_limit"] = 2 }, sel, new CallOptions { KeyFormat = "kebab" });
            Assert.NotEmpty(rows);
            Assert.NotNull(Num(rows[0]["cast"]));
        }

        [LiveFact(E, Id, Secret)]
        public async Task TheAggregateOpIsGone()
        {
            using var c = Client();
            var res = await c.ExecAsync(new[]
            {
                new Operation { ["op"] = "aggregate", ["entity"] = Entity, ["args"] = new Dictionary<string, object?>(), ["selections"] = new Dictionary<string, object?> { ["count"] = null } },
            });
            var r = Assert.Single(res);
            Assert.False(r.Ok);
            Assert.Equal("UNKNOWN_OP", r.Error!.Code);
        }

        [LiveFact(E, Id, Secret)]
        public async Task ARelationProjectionKeepsParentsWithoutChildren()
        {
            using var c = Client();
            var limit = new Args { ["_limit"] = 200 };
            var plain = await c.SearchAsync("user", limit, Selection.Fields("xid"));
            var left = await c.SearchAsync("user", limit, new Selection { ["xid"] = null, ["roles"] = Selection.Fields("name") });
            var inner = await c.SearchAsync("user", limit, new Selection
            {
                ["xid"] = null,
                ["roles"] = Selection.Rel(Selection.Fields("name"), new Args { ["_join"] = "inner" }),
            });
            Assert.Equal(plain.Count, left.Count);
            Assert.True(inner.Count < plain.Count, $"inner {inner.Count} should drop users without roles (plain {plain.Count})");
        }

        [LiveFact(E, Id, Secret)]
        public async Task WritesRoundTrip()
        {
            using var c = Client();
            var xid = Xid.New();
            var name = "__cs_sdk_wc_" + xid + "__";
            try
            {
                var silent = await c.SyncAsync("user", new Dictionary<string, object?> { ["xid"] = xid, ["name"] = name, ["type"] = "ROBOT", ["active"] = true });
                Assert.Equal(1, Num(silent!["count"]));
                Assert.False(silent.ContainsKey("xid"));

                var got = await c.GetAsync("user", new Args { ["xid"] = xid }, Selection.Fields("xid", "name", "type", "active"));
                Assert.Equal(name, Str(got!["name"]));
                Assert.Equal("ROBOT", Str(got["type"]));
                Assert.True(got["active"]!.GetValue<bool>());

                await c.StackAsync("user", new Dictionary<string, object?> { ["xid"] = xid, ["active"] = false });
                got = await c.GetAsync("user", new Args { ["xid"] = xid }, Selection.Fields("active"));
                Assert.False(got!["active"]!.GetValue<bool>());

                var echoed = await c.SyncAsync("user", new Dictionary<string, object?> { ["xid"] = xid, ["name"] = name + "-edited", ["type"] = "ROBOT", ["active"] = true },
                    new CallOptions { Returning = true });
                Assert.Equal(xid, Str(echoed!["xid"]));
                Assert.Equal(name + "-edited", Str(echoed["name"]));

                Assert.True(await c.DeleteAsync("user", new Dictionary<string, object?> { ["xid"] = xid }));
                Assert.Null(await c.GetAsync("user", new Args { ["xid"] = xid }, Selection.Fields("xid")));
            }
            finally
            {
                await c.PurgeAsync("user", new Args { ["xid"] = Filter.Eq(xid) }, Selection.Fields("xid"));
            }
        }

        [LiveFact(E, Id, Secret)]
        public async Task ASqlTemplateWatchRefreshesOnAWrite()
        {
            using var c = Client();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var w = await c.WatchSqlTemplateAsync("SELECT count(*) AS n FROM {user}", null, new[] { "user" }, ct: cts.Token);
            var before = Num(w.First()!["n"]);
            Assert.NotNull(before);
            var xid = Xid.New();
            try
            {
                await Task.Delay(500);
                await c.SyncAsync("user", new Dictionary<string, object?> { ["xid"] = xid, ["name"] = "__cs_sdk_watch_" + xid, ["type"] = "ROBOT", ["active"] = true });
                await Eventually(() => Num(w.First()?["n"]) == before + 1, $"the count never moved from {before}");
            }
            finally
            {
                await c.PurgeAsync("user", new Args { ["xid"] = Filter.Eq(xid) }, Selection.Fields("xid"));
            }
        }

        [LiveFact(E, Id, Secret)]
        public async Task ListenOpensTheStream()
        {
            using var c = Client();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            Event? first = null;
            await foreach (var ev in c.ListenAsync(cts.Token))
            {
                first = ev;
                break;
            }
            Assert.Equal("sse/open", first?.Type);
        }

        [LiveFact(E, Id, Secret, "SYNTHIGY_PROVISION_CLIENT_ID", "SYNTHIGY_PROVISION_CLIENT_SECRET")]
        public async Task AScopedProvisionerOnboardsItsOwnAccount()
        {
            var provId = Env("SYNTHIGY_PROVISION_CLIENT_ID");
            using var c = Client(provId, Env("SYNTHIGY_PROVISION_CLIENT_SECRET"));
            using var root = Client();
            var username = "sdk-onboard-cs-" + Xid.New() + "@example.com";
            try
            {
                var me = await c.GetAsync("user", new Args { ["name"] = provId }, new Selection { ["groups"] = Selection.Fields("xid") });
                var group = Str((me!["groups"] as JsonArray)?.FirstOrDefault()?["xid"]);
                var account = new Dictionary<string, object?> { ["name"] = username, ["active"] = false };
                if (group != null) account["owner_groups"] = new List<object?> { new Dictionary<string, object?> { ["xid"] = group } };
                await c.SyncAsync("user", account);
                var xid = Str((await c.GetAsync("user", new Args { ["name"] = username }, Selection.Fields("xid")))!["xid"]);
                Assert.NotNull(xid);

                var o = await c.OnboardAsync(xid!, new OnboardOptions { Methods = new[] { "password" } });
                Assert.NotEmpty(o.OnboardUrl);
                Assert.True(o.ExpiresAt > 0);
                var again = await c.OnboardAsync(xid!, new OnboardOptions { Reset = true });
                Assert.Equal(xid, again.User.Xid);

                var e = await Refused(() => c.OnboardAsync("does-not-exist-" + username));
                Assert.Equal("USER_NOT_FOUND", e.Code);

                var p = await Refused(() => c.PurgeAsync("user", new Args { ["name"] = Filter.Eq(username) }, Selection.Fields("xid")));
                Assert.Equal("iam", p.Category);
            }
            finally
            {
                await root.PurgeAsync("user", new Args { ["name"] = Filter.Eq(username) }, Selection.Fields("xid"));
            }
        }
    }
}
