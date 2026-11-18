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
        public async Task ALiveXsqlListActingAsAUserSeesOnlyHerRows()
        {
            var alice = new CallOptions { ActingAs = Env("SYNTHIGY_RLS_TEST_ALICE") };
            var bob = new CallOptions { ActingAs = Env("SYNTHIGY_RLS_TEST_BOB") };
            using var c = Client(Env("SYNTHIGY_RLS_TEST_CLIENT_ID"), Env("SYNTHIGY_RLS_TEST_CLIENT_SECRET"), Env("SYNTHIGY_RLS_TEST_ENDPOINT"));
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(1));

            var plain = await c.QueryRecordsAsync(RlsList, null, alice, cts.Token);
            var alpha = Find(plain, "Project Alpha");
            Assert.NotNull(alpha);
            Assert.Null(Find(plain, "Project Beta"));
            var beta = Find(await c.QueryRecordsAsync(RlsList, null, bob, cts.Token), "Project Beta");
            Assert.NotNull(beta);

            using var w = await c.WatchQueryXsqlAsync(RlsList, null, new CallOptions { ActingAs = alice.ActingAs, WireOp = "search", Entity = "project" }, cts.Token);
            Assert.Equal(Names(plain), Names(w.List()));

            var run = "cs-" + Xid.New();
            await c.SyncAsync("project", new Dictionary<string, object?> { ["xid"] = Str(alpha!["xid"]), ["description"] = "alice " + run }, alice, cts.Token);
            await c.SyncAsync("project", new Dictionary<string, object?> { ["xid"] = Str(beta!["xid"]), ["description"] = "bob " + run }, bob, cts.Token);
            await Eventually(() => Str(Find(w.List(), "Project Alpha")?["description"]) == "alice " + run, "alice's change never reached her watch");
            Assert.Equal(Names(plain), Names(w.List()));
        }
    }
}
