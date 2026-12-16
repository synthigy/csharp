using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Xunit;
using static Synthigy.LiveTests.Live;

namespace Synthigy.LiveTests
{
    [Collection("live")]
    public class IdentityLiveTests
    {
        static async Task<NameValueCollection> BrowserLoginAsync(string endpoint, string authorizeUrl, string user, string password)
        {
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            static NameValueCollection Query(HttpResponseMessage r) => HttpUtility.ParseQueryString(new Uri(r.RequestMessage!.RequestUri!, r.Headers.Location!).Query);
            using var page = await http.GetAsync(authorizeUrl);
            var state = Query(page)["state"];
            using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = user, ["password"] = password, ["state"] = state! });
            using var done = await http.PostAsync(endpoint + "/oauth/login", form);
            return Query(done);
        }

        [LiveFact("SYNTHIGY_ENDPOINT", "SYNTHIGY_TEST_LOGIN_CLIENT_ID", "SYNTHIGY_TEST_LOGIN_CLIENT_SECRET", "SYNTHIGY_TEST_LOGIN_USER", "SYNTHIGY_TEST_LOGIN_PASSWORD")]
        public async Task ABrowserLoginCompletesAndAWrongSecretIsRefused()
        {
            var id = Env("SYNTHIGY_TEST_LOGIN_CLIENT_ID");
            var user = Env("SYNTHIGY_TEST_LOGIN_USER");
            var password = Env("SYNTHIGY_TEST_LOGIN_PASSWORD");
            var redirect = Env("SYNTHIGY_TEST_LOGIN_REDIRECT", "http://127.0.0.1:9/cs-sdk/callback");
            var store = new MemoryLoginStore();
            using var c = new SynthigyClient(new ClientOptions { Endpoint = Endpoint, ClientId = id, ClientSecret = Env("SYNTHIGY_TEST_LOGIN_CLIENT_SECRET"), LoginStore = store });

            var xids = new List<string>();
            for (var i = 0; i < 2; i++)
            {
                var url = await c.LoginStartAsync(new LoginStartOptions { RedirectUri = redirect, ReturnTo = "/after", Scope = "openid profile" });
                var cb = await BrowserLoginAsync(Endpoint, url, user, password);
                var res = await c.LoginCompleteAsync(cb["code"]!, cb["state"]!, redirect);
                Assert.Equal(user, res.User.Name);
                Assert.NotEmpty(res.User.Xid);
                Assert.Equal("/after", res.ReturnTo);
                Assert.Contains("openid", res.User.Scopes);
                Assert.NotEmpty(Str(res.Tokens["access_token"]) ?? "");
                xids.Add(res.User.Xid);
            }
            Assert.Equal(xids[0], xids[1]);

            using var bad = new SynthigyClient(new ClientOptions { Endpoint = Endpoint, ClientId = id, ClientSecret = "wrong", LoginStore = store });
            var raw = await c.LoginStartAsync(new LoginStartOptions { RedirectUri = redirect });
            var cb2 = await BrowserLoginAsync(Endpoint, raw, user, password);
            var e = await Refused(() => bad.LoginCompleteAsync(cb2["code"]!, cb2["state"]!, redirect));
            Assert.Equal("LOGIN_EXCHANGE_FAILED", e.Code);
            Assert.Contains(e.Status, new[] { 400, 401 });
        }

        const string RlsList = "@search list\nproject\n  xid\n  name\n  description";

        static List<string> Names(IEnumerable<JsonObject> rows) => rows.Select(r => Str(r["name"])).OfType<string>().OrderBy(n => n, StringComparer.Ordinal).ToList();

        static JsonObject? Find(IEnumerable<JsonObject> rows, string name) => rows.FirstOrDefault(r => Str(r["name"]) == name);

        [LiveFact("SYNTHIGY_RLS_TEST_ENDPOINT", "SYNTHIGY_RLS_TEST_CLIENT_ID", "SYNTHIGY_RLS_TEST_CLIENT_SECRET", "SYNTHIGY_RLS_TEST_ALICE", "SYNTHIGY_RLS_TEST_BOB")]
        public async Task ALiveXsqlListActingSessionAUserSeesOnlyHerRows()
        {
            using var c = Client(Env("SYNTHIGY_RLS_TEST_CLIENT_ID"), Env("SYNTHIGY_RLS_TEST_CLIENT_SECRET"), Env("SYNTHIGY_RLS_TEST_ENDPOINT"));
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var alice = new CallOptions { ActingSession = await c.SeedSessionAsync(Env("SYNTHIGY_RLS_TEST_ALICE"), cts.Token) };
            var bob = new CallOptions { ActingSession = await c.SeedSessionAsync(Env("SYNTHIGY_RLS_TEST_BOB"), cts.Token) };

            var asAlice = await c.QueryRecordsAsync(RlsList, null, alice, cts.Token);
            var hiring = Find(asAlice, "Hiring Plan");
            var mobile = Find(asAlice, "Mobile App");
            Assert.NotNull(hiring);
            Assert.NotNull(mobile);
            var plain = await c.QueryRecordsAsync(RlsList, null, bob, cts.Token);
            Assert.Equal(new[] { "Mobile App", "Website Relaunch" }, Names(plain));

            using var w = await c.WatchQueryXsqlAsync(RlsList, null, new CallOptions { ActingSession = bob.ActingSession, WireOp = "search", Entity = "project" }, cts.Token);
            Assert.Equal(Names(plain), Names(w.List()));

            var run = "cs-" + Xid.New();
            await c.SyncAsync("project", new Dictionary<string, object?> { ["xid"] = Str(hiring!["xid"]), ["description"] = "alice " + run }, alice, cts.Token);
            await c.SyncAsync("project", new Dictionary<string, object?> { ["xid"] = Str(mobile!["xid"]), ["description"] = "bob " + run }, bob, cts.Token);
            await Eventually(() => Str(Find(w.List(), "Mobile App")?["description"]) == "bob " + run, "bob's change never reached his watch");
            Assert.Equal(Names(plain), Names(w.List()));
        }

        [LiveFact("SYNTHIGY_RLS_TEST_ENDPOINT", "SYNTHIGY_RLS_TEST_CLIENT_ID", "SYNTHIGY_RLS_TEST_CLIENT_SECRET", "SYNTHIGY_RLS_TEST_OTHER_ID", "SYNTHIGY_RLS_TEST_OTHER_SECRET", "SYNTHIGY_RLS_TEST_ALICE", "SYNTHIGY_RLS_TEST_BOB")]
        public async Task ASessionStreamIsSignalOnlyRefusesUnreadableRecordsAndBelongsToItsClient()
        {
            using var c = Client(Env("SYNTHIGY_RLS_TEST_CLIENT_ID"), Env("SYNTHIGY_RLS_TEST_CLIENT_SECRET"), Env("SYNTHIGY_RLS_TEST_ENDPOINT"));
            var sid = await c.SeedSessionAsync(Env("SYNTHIGY_RLS_TEST_BOB"));
            var projects = await c.QueryRecordsAsync(RlsList);
            var mobile = Str(Find(projects, "Mobile App")!["xid"]);
            var hiring = Str(Find(projects, "Hiring Plan")!["xid"]);

            using (var bad = c.Watch(new WatchInterest { Records = new[] { hiring }, ActingSession = sid }))
            {
                var seen = new List<WatchEvent>();
                _ = Task.Run(async () => { await foreach (var e in bad.Events()) lock (seen) seen.Add(e); });
                await Eventually(() => { lock (seen) return seen.Any(e => e.Type == "records/unreadable"); }, "no unreadable sentinel");
                WatchEvent dropped; lock (seen) dropped = seen.First(e => e.Type == "records/unreadable");
                Assert.Equal("RECORD_NOT_READABLE", dropped.Code);
                Assert.Equal(new[] { hiring }, dropped.Records);
            }

            using var w = c.Watch(new WatchInterest { Records = new[] { mobile }, ActingSession = sid });
            var events = new List<WatchEvent>();
            _ = Task.Run(async () => { await foreach (var e in w.Events()) lock (events) events.Add(e); });
            await w.Subscribed;
            await Task.Delay(1000);
            await c.StackAsync("project", new Dictionary<string, object?> { ["xid"] = mobile, ["description"] = "poke " + DateTime.UtcNow.Ticks });
            await Eventually(() => { lock (events) return events.Any(e => e.Record == mobile); }, "the project's change never arrived");
            WatchEvent got; lock (events) got = events.First(e => e.Record == mobile);
            Assert.Null(got.Before);
            Assert.Null(got.After);

            using var other = Client(Env("SYNTHIGY_RLS_TEST_OTHER_ID"), Env("SYNTHIGY_RLS_TEST_OTHER_SECRET"), Env("SYNTHIGY_RLS_TEST_ENDPOINT"));
            var e2 = await Refused(() => other.WhoamiAsync(new CallOptions { ActingSession = sid }));
            Assert.Equal("SESSION_CLIENT_MISMATCH", e2.Code);
        }
    }
}
