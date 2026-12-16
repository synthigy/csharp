using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class HistoryTests
    {
        static JsonNode Body(Stub s, int i = 0) => s.Requests[i].Json!;

        [Fact]
        public async Task GetAtSendsTheRecordAndTime()
        {
            var stub = new Stub().Reply(200, "{\"result\":{\"title\":\"A\"}}");
            var r = await stub.Client().History.GetAtAsync("m1", "2026-01-01T00:00:00Z", new HistoryOptions { Tenant = "t1", IncludeDeleted = true });
            Assert.Equal("http://engine.test/history", stub.Requests[0].Url);
            Assert.Equal("{\"op\":\"get-at\",\"opts\":{\"record-xid\":\"m1\",\"at\":\"2026-01-01T00:00:00Z\",\"tenant\":\"t1\",\"include-deleted?\":true}}", Body(stub).ToJsonString());
            Assert.Equal("A", r!["title"]!.GetValue<string>());
        }

        [Fact]
        public async Task EventsDefaultTheUpperBoundToNow()
        {
            var stub = new Stub().Reply(200, "{\"result\":[]}").Reply(200, "{\"result\":[]}");
            var h = stub.Client().History;
            await h.EventsAsync();
            await h.EventsAsync("m1", new HistoryOptions { From = "a", To = "b", Limit = 5, Track = "entity" });
            var between = Body(stub)["opts"]!["between"]!.AsArray();
            Assert.Null(between[0]);
            Assert.True(DateTime.Parse(between[1]!.GetValue<string>()).ToUniversalTime() > DateTime.UtcNow.AddMinutes(-1));
            Assert.False(Body(stub)["opts"]!.AsObject().ContainsKey("record-xid"));
            Assert.Equal("{\"between\":[\"a\",\"b\"],\"record-xid\":\"m1\",\"limit\":5,\"track\":\"entity\"}", Body(stub, 1)["opts"]!.ToJsonString());
        }

        [Fact]
        public async Task DiffTimelineAndSinceHaveTheirShapes()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(200, "{\"result\":[]}") };
            var h = stub.Client().History;
            await h.DiffAsync("m1", "t0", "t1");
            await h.TimelineAsync(new HistoryOptions { GroupBy = ":actor", From = "a", To = "b", Limit = 2 });
            await h.SinceAsync(new HistoryOptions { Cursor = "c1", Seq = 0, Track = "entity" });
            Assert.Equal("{\"op\":\"diff\",\"opts\":{\"record-xid\":\"m1\",\"from-ts\":\"t0\",\"to-ts\":\"t1\"}}", Body(stub, 0).ToJsonString());
            Assert.Equal("{\"op\":\"timeline\",\"opts\":{\"between\":[\"a\",\"b\"],\"group-by\":\":actor\",\"limit\":2}}", Body(stub, 1).ToJsonString());
            Assert.Equal("{\"op\":\"since\",\"opts\":{\"cursor\":\"c1\",\"seq\":0,\"track\":\"entity\"}}", Body(stub, 2).ToJsonString());
        }

        [Fact]
        public async Task A404MeansNoAuditProvider()
        {
            var stub = new Stub().Reply(404, "").Reply(400, "{\"error\":{\"message\":\"bad\",\"code\":\"INVALID_BODY\"}}");
            var c = stub.Client();
            Assert.Equal(("HISTORY_UNAVAILABLE", "not_found"), await Code(() => c.History.SinceAsync()));
            Assert.Equal(("INVALID_BODY", "validation"), await Code(() => c.History.SinceAsync()));
        }

        static async Task<(string, string)> Code(Func<Task> f)
        {
            var e = await Assert.ThrowsAsync<SynthigyException>(f);
            return (e.Code, e.Category);
        }
    }

    public class OnboardTests
    {
        [Fact]
        public async Task OnboardSendsTheOptionsAndDecodesTheLink()
        {
            var stub = new Stub().Reply(200, "{\"onboard_url\":\"https://e/claim?t=1\",\"expires_at\":1700000000000,\"user\":{\"xid\":\"u1\"}}");
            var r = await stub.Client().OnboardAsync("u1", new OnboardOptions { Reset = true, Methods = new[] { "password" }, TtlSeconds = 60, ReturnUrl = "https://app/done" });
            Assert.Equal("http://engine.test/oauth/onboard", stub.Requests[0].Url);
            Assert.Equal("{\"xid\":\"u1\",\"reset\":true,\"methods\":[\"password\"],\"ttl_seconds\":60,\"return_url\":\"https://app/done\"}", stub.Requests[0].Json!.ToJsonString());
            Assert.Equal(("https://e/claim?t=1", 1700000000000L, "u1"), (r.OnboardUrl, r.ExpiresAt, r.User.Xid));
        }

        [Fact]
        public async Task UnsetOptionsAreLeftOut()
        {
            var stub = new Stub().Reply(200, "{\"onboard_url\":\"u\",\"expires_at\":1,\"user\":{\"xid\":\"u1\"}}");
            await stub.Client().OnboardAsync("u1");
            Assert.Equal("{\"xid\":\"u1\"}", stub.Requests[0].Json!.ToJsonString());
        }

        [Theory]
        [InlineData(403, "provision_forbidden", "PROVISION_FORBIDDEN")]
        [InlineData(404, "user_not_found", "USER_NOT_FOUND")]
        [InlineData(400, "xid_required", "XID_REQUIRED")]
        public async Task ABareErrorCodeBecomesTheCode(int status, string wire, string code)
        {
            var stub = new Stub().Reply(status, "{\"error\":\"" + wire + "\"}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().OnboardAsync("u1"));
            Assert.Equal((code, status), (e.Code, e.Status));
        }

        [Fact]
        public async Task AnErrorObjectKeepsTheServersFields()
        {
            var stub = new Stub().Reply(400, "{\"error\":{\"message\":\"not registered\",\"code\":\"RETURN_URL_NOT_REGISTERED\",\"hint\":\"register it\",\"doc\":\"errors/return_url\"}}");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().OnboardAsync("u1", new OnboardOptions { ReturnUrl = "x" }));
            Assert.Equal(("RETURN_URL_NOT_REGISTERED", "register it", "errors/return_url"), (e.Code, e.Hint, e.Doc));
        }

        [Fact]
        public async Task ANonJsonErrorIsAnHttpError()
        {
            var stub = new Stub().Reply(502, "<html>");
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().OnboardAsync("u1"));
            Assert.Equal(("HTTP_ERROR", 502), (e.Code, e.Status));
        }

        [Fact]
        public async Task CompleteRedeemsTheTicket()
        {
            var stub = new Stub().Reply(200, "{\"user\":{\"xid\":\"u1\"},\"active\":true}").Reply(403, "{\"error\":\"claim_invalid\"}");
            var c = stub.Client();
            var r = await c.OnboardCompleteAsync("tk");
            Assert.Equal(("http://engine.test/oauth/onboard/complete", "{\"ticket\":\"tk\"}"), (stub.Requests[0].Url, stub.Requests[0].Json!.ToJsonString()));
            Assert.Equal(("u1", true), (r.User.Xid, r.Active));
            Assert.Equal("CLAIM_INVALID", (await Assert.ThrowsAsync<SynthigyException>(() => c.OnboardCompleteAsync("tk"))).Code);
        }
    }

    public class LoginTests
    {
        static SynthigyClient Client(Stub stub, ILoginStore? store = null, string? id = "web", string? secret = "s3") => new SynthigyClient(new ClientOptions
        {
            Endpoint = "http://engine.test", Token = "t", ClientId = id, ClientSecret = secret, LoginStore = store, HttpClient = new HttpClient(stub),
        });

        static string Jwt(object claims) => "h." + SynthigyClient.Base64Url(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(claims))) + ".s";

        static Dictionary<string, string> Query(string url) =>
            new Uri(url).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

        [Fact]
        public async Task LoginNeedsACredentialedClientAndAStore()
        {
            var stub = new Stub();
            var o = new LoginStartOptions { RedirectUri = "http://app/cb" };
            Assert.Equal("LOGIN_REQUIRES_CONFIDENTIAL_CLIENT", (await Assert.ThrowsAsync<SynthigyException>(() => Client(stub, new MemoryLoginStore(), secret: null).LoginStartAsync(o))).Code);
            Assert.Equal("NO_LOGIN_STORE", (await Assert.ThrowsAsync<SynthigyException>(() => Client(stub).LoginStartAsync(o))).Code);
            Assert.Equal("NO_LOGIN_STORE", (await Assert.ThrowsAsync<SynthigyException>(() => Client(stub).LoginCancelAsync("s"))).Code);
            Assert.Equal("LOGIN_REQUIRES_CONFIDENTIAL_CLIENT", (await Assert.ThrowsAsync<SynthigyException>(() => Client(stub, new MemoryLoginStore()).LoginStartAsync(new LoginStartOptions()))).Code);
        }

        [Fact]
        public async Task StartBuildsAPkceAuthorizeUrlAndStoresTheLogin()
        {
            var store = new MemoryLoginStore();
            var url = await Client(new Stub(), store).LoginStartAsync(new LoginStartOptions { RedirectUri = "http://app/cb", ReturnTo = "/after", PublicEndpoint = "https://public.example/" });
            Assert.StartsWith("https://public.example/oauth/authorize?", url);
            var q = Query(url);
            Assert.Equal(("code", "web", "http://app/cb", "openid", "S256"), (q["response_type"], q["client_id"], q["redirect_uri"], q["scope"], q["code_challenge_method"]));
            var pending = await store.TakeAsync(q["state"], CancellationToken.None);
            Assert.Equal(("/after", q["nonce"]), (pending!.ReturnTo, pending.Nonce));
            using var sha = System.Security.Cryptography.SHA256.Create();
            Assert.Equal(q["code_challenge"], SynthigyClient.Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(pending.CodeVerifier))));
        }

        [Fact]
        public async Task CompleteExchangesTheCodeAndNamesTheUser()
        {
            var store = new MemoryLoginStore();
            var stub = new Stub();
            var c = Client(stub, store);
            var q = Query(await c.LoginStartAsync(new LoginStartOptions { RedirectUri = "http://app/cb", ReturnTo = "/home" }));
            stub.Reply(200, "{\"access_token\":\"" + Jwt(new { sid = "sid-1" }) + "\",\"scope\":\"openid profile\",\"id_token\":\"" + Jwt(new { xid = "u1", sub = "alice", nonce = q["nonce"] }) + "\"}");
            var r = await c.LoginCompleteAsync("code1", q["state"], "http://app/cb");
            Assert.Equal(("u1", "sid-1", "alice", "/home"), (r.User.Xid, r.User.Sid, r.User.Name, r.ReturnTo));
            Assert.Equal(new[] { "openid", "profile" }, r.User.Scopes);
            var form = stub.Requests[0].Body;
            Assert.Contains("grant_type=authorization_code", form);
            Assert.Contains("code=code1", form);
            Assert.Contains("client_secret=s3", form);
            Assert.Null(stub.Requests[0].Authorization);
            Assert.Equal("LOGIN_STATE_UNKNOWN", (await Assert.ThrowsAsync<SynthigyException>(() => c.LoginCompleteAsync("code1", q["state"], "http://app/cb"))).Code);
        }

        [Theory]
        [InlineData(400, "{\"error\":\"invalid_grant\"}", "LOGIN_EXCHANGE_FAILED")]
        [InlineData(200, "not json", "LOGIN_EXCHANGE_FAILED")]
        [InlineData(200, "{\"access_token\":\"at\"}", "LOGIN_EXCHANGE_FAILED")]
        [InlineData(200, "NOXID", "LOGIN_EXCHANGE_FAILED")]
        [InlineData(200, "BADNONCE", "LOGIN_NONCE_MISMATCH")]
        public async Task CompleteRefusesABadExchange(int status, string body, string code)
        {
            var store = new MemoryLoginStore();
            var stub = new Stub();
            var c = Client(stub, store);
            var q = Query(await c.LoginStartAsync(new LoginStartOptions { RedirectUri = "http://app/cb" }));
            if (body == "NOXID") body = "{\"id_token\":\"" + Jwt(new { sub = "a", nonce = q["nonce"] }) + "\"}";
            if (body == "BADNONCE") body = "{\"id_token\":\"" + Jwt(new { xid = "u1", nonce = "other" }) + "\"}";
            stub.Reply(status, body);
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.LoginCompleteAsync("code", q["state"], "http://app/cb"));
            Assert.Equal(code, e.Code);
            Assert.Single(stub.Requests);
        }

        [Fact]
        public async Task CancelAnswersWhereTheVisitorWasHeadedOnce()
        {
            var store = new MemoryLoginStore();
            var c = Client(new Stub(), store);
            var q = Query(await c.LoginStartAsync(new LoginStartOptions { RedirectUri = "http://app/cb", ReturnTo = "/x" }));
            Assert.Equal("/x", await c.LoginCancelAsync(q["state"]));
            Assert.Null(await c.LoginCancelAsync(q["state"]));
            Assert.Null(await c.LoginCancelAsync(""));
        }

        [Fact]
        public async Task AnExpiredLoginIsRefusedEvenWhenTheStoreKeptIt()
        {
            var store = new ForeverStore();
            await store.PutAsync("old", new PendingLogin { CreatedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(11), ReturnTo = "/" }, CancellationToken.None);
            var e = await Assert.ThrowsAsync<SynthigyException>(() => Client(new Stub(), store).LoginCompleteAsync("c", "old", "http://app/cb"));
            Assert.Equal("LOGIN_STATE_UNKNOWN", e.Code);
            var mem = new MemoryLoginStore(TimeSpan.FromMilliseconds(1));
            await mem.PutAsync("s", new PendingLogin { CreatedAt = DateTimeOffset.UtcNow }, CancellationToken.None);
            await Task.Delay(20);
            Assert.Null(await mem.TakeAsync("s", CancellationToken.None));
        }

        sealed class ForeverStore : ILoginStore
        {
            readonly Dictionary<string, PendingLogin> d = new Dictionary<string, PendingLogin>();
            public Task PutAsync(string s, PendingLogin l, CancellationToken ct) { d[s] = l; return Task.CompletedTask; }
            public Task<PendingLogin?> TakeAsync(string s, CancellationToken ct) => Task.FromResult(d.TryGetValue(s, out var l) ? l : null);
        }
    }

    public class FilesTests
    {
        const string Info = "{\"xid\":\"f1\",\"name\":\"logo.png\",\"size\":3,\"hash\":\"abc\",\"status\":\"ready\",\"content_type\":\"image/png\",\"uploaded_by\":{\"xid\":\"u1\",\"name\":\"alice\"},\"folder\":{\"xid\":\"d1\",\"path\":\"/site/\"},\"public\":true}";

        static Stream Bytes(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

        [Fact]
        public async Task PutByPathOrXidSendsTheBytesAndHeaders()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(200, Info) };
            var f = stub.Client().Files;
            var fi = await f.PutAsync("/site/logo.png", Bytes("png"), new FileOptions { ContentType = "image/png", IfMatch = "h0", ActingSession = "u9" });
            await f.PutAsync("f1", Bytes("png2"));
            await f.PutNewAsync("note.txt", Bytes("hi"));
            Assert.Equal((HttpMethod.Put, "http://engine.test/files?path=%2Fsite%2Flogo.png"), (stub.Requests[0].Method, stub.Requests[0].Url));
            Assert.Equal(("png", "image/png", "\"h0\"", "u9", "3"), (stub.Requests[0].Body, stub.Requests[0].Headers["Content-Type"], stub.Requests[0].Headers["If-Match"], stub.Requests[0].Headers["X-Acting-Session"], stub.Requests[0].Headers["Content-Length"]));
            Assert.Equal("http://engine.test/files/f1", stub.Requests[1].Url);
            Assert.Equal((HttpMethod.Post, "http://engine.test/files?name=note.txt"), (stub.Requests[2].Method, stub.Requests[2].Url));
            Assert.Equal(("f1", "image/png", "alice", "/site/", true), (fi.Xid, fi.ContentType, fi.UploadedBy!.Name, fi.Folder!.Path, fi.Public));
        }

        [Fact]
        public async Task PutRefusesBadInputBeforeSending()
        {
            var stub = new Stub();
            var f = stub.Client().Files;
            Assert.Equal("INVALID_PATH", (await Assert.ThrowsAsync<SynthigyException>(() => f.PutAsync("", Bytes("x")))).Code);
            Assert.Equal("NAME_REQUIRED", (await Assert.ThrowsAsync<SynthigyException>(() => f.PutNewAsync("", Bytes("x")))).Code);
            Assert.Equal("UNSUPPORTED_MEDIA_TYPE", (await Assert.ThrowsAsync<SynthigyException>(() => f.PutAsync("/a", Bytes("x"), new FileOptions { ContentType = "application/x-www-form-urlencoded" }))).Code);
            Assert.Empty(stub.Requests);
        }

        [Fact]
        public async Task ASeekableBodySurvivesATokenRefreshAndAStreamIsSentOnce()
        {
            var stub = new Stub()
                .Reply(200, "{\"access_token\":\"a\",\"expires_in\":3600}").Reply(401, "")
                .Reply(200, "{\"access_token\":\"b\",\"expires_in\":3600}").Reply(200, Info)
                .Reply(401, "");
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://engine.test", ClientId = "a", ClientSecret = "b", HttpClient = new HttpClient(stub) });
            await c.Files.PutAsync("/a.txt", Bytes("bytes"));
            Assert.Equal("bytes", stub.Requests[3].Body);
            var e = await Assert.ThrowsAsync<SynthigyException>(() => c.Files.PutAsync("/a.txt", new OneShot(Encoding.UTF8.GetBytes("once"))));
            Assert.Equal("UNAUTHORIZED", e.Code);
            Assert.Equal(5, stub.Requests.Count);
        }

        sealed class OneShot : MemoryStream
        {
            public OneShot(byte[] b) : base(b) { }
            public override bool CanSeek => false;
        }

        [Fact]
        public async Task InfoIsNullForAMissingFileAndRefusalsKeepTheirCode()
        {
            var stub = new Stub()
                .Reply(404, "{\"error\":{\"message\":\"no\",\"code\":\"FILE_NOT_FOUND\"}}")
                .Reply(404, "{\"error\":{\"message\":\"route\",\"code\":\"NOT_FOUND\"}}")
                .Reply(404, "")
                .Reply(403, "{\"error\":{\"message\":\"no\",\"code\":\"ROW_FORBIDDEN\",\"rule\":\"file_access\"}}")
                .Reply(500, "plain");
            var f = stub.Client().Files;
            Assert.Null(await f.InfoAsync("/nope.png"));
            Assert.Equal("http://engine.test/files/info?path=%2Fnope.png", stub.Requests[0].Url);
            Assert.Equal("FILES_UNAVAILABLE", (await Assert.ThrowsAsync<SynthigyException>(() => f.InfoAsync("f1"))).Code);
            Assert.Equal("FILES_UNAVAILABLE", (await Assert.ThrowsAsync<SynthigyException>(() => f.InfoAsync("f1"))).Code);
            Assert.Equal("file_access", (await Assert.ThrowsAsync<SynthigyException>(() => f.InfoAsync("f1"))).Rule);
            Assert.Equal(("HTTP_ERROR", 500), await Code(() => f.InfoAsync("f1")));
        }

        static async Task<(string, int)> Code(Func<Task> f)
        {
            var e = await Assert.ThrowsAsync<SynthigyException>(f);
            return (e.Code, e.Status);
        }

        [Fact]
        public async Task TheClientTimeoutSparesFileBytes()
        {
            var handler = new SlowBytes();
            var c = new SynthigyClient(new ClientOptions { Endpoint = "http://engine.test", Token = "t", Timeout = TimeSpan.FromMilliseconds(50), HttpClient = new HttpClient(handler) });
            using var d = await c.Files.DownloadAsync("f1");
            Assert.Equal("slow", new StreamReader(d.Body).ReadToEnd());
            await c.Files.PutAsync("/x", Bytes("x"));
        }

        sealed class SlowBytes : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
            {
                await Task.Delay(200, ct);
                return Stub.Response(200, r.Method == HttpMethod.Get ? "slow" : Info);
            }
        }

        [Fact]
        public async Task DownloadSendsRangeVersionAndConditionalHeaders()
        {
            var stub = new Stub()
                .Reply(_ => { var r = Stub.Response(206, "ng"); r.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\""); return r; })
                .Reply(_ => new HttpResponseMessage(HttpStatusCode.NotModified))
                .Reply(200, Info).Reply(200, "old");
            var f = stub.Client().Files;
            using (var d = await f.DownloadAsync("f1", new FileOptions { Range = (1, 2) }))
            {
                Assert.Equal(("bytes=1-2", true, "abc", "ng"), (stub.Requests[0].Headers["Range"], d.Partial, d.Hash, new StreamReader(d.Body).ReadToEnd()));
            }
            using (var d = await f.DownloadAsync("/site/logo.png", new FileOptions { IfNoneMatch = "abc" }))
            {
                Assert.Equal((true, "abc", "\"abc\""), (d.NotModified, d.Hash, stub.Requests[1].Headers["If-None-Match"]));
                Assert.Equal("http://engine.test/files?path=%2Fsite%2Flogo.png", stub.Requests[1].Url);
            }
            using (var d = await f.DownloadAsync("/site/logo.png", new FileOptions { Version = 7, Range = (null, 100) }))
            {
                Assert.Equal("http://engine.test/files/f1/versions/7", stub.Requests[3].Url);
                Assert.Equal("bytes=-100", stub.Requests[3].Headers["Range"]);
            }
        }

        [Fact]
        public async Task ZipSendsBothLists()
        {
            var stub = new Stub().Reply(200, "PK");
            using var z = await stub.Client().Files.ZipAsync(new[] { "f1" }, null);
            Assert.Equal(("http://engine.test/files/zip", "{\"files\":[\"f1\"],\"folders\":[]}"), (stub.Requests[0].Url, stub.Requests[0].Body));
        }

        [Fact]
        public async Task ListSearchAndMove()
        {
            var stub = new Stub()
                .Reply(200, "{\"files\":[" + Info + "]}")
                .Reply(200, "{\"folders\":[{\"xid\":\"d2\",\"name\":\"Logos Old\",\"path\":\"/site/logos-old/\"},{\"xid\":\"d3\",\"name\":\"css\",\"path\":\"/site/css/\"}]}")
                .Reply(200, "{\"files\":[]}")
                .Reply(200, "{\"results\":[{\"type\":\"folder\",\"xid\":\"d1\",\"name\":\"site\",\"path\":\"/site/\"},{\"type\":\"file\",\"xid\":\"f1\",\"name\":\"logo.png\",\"path\":\"/site/logo.png\"}],\"truncated\":true}")
                .Reply(200, Info)
                .Reply(200, Info)
                .Reply(200, "{\"xid\":\"d1\",\"name\":\"2026\",\"path\":\"/archive/2026/\"}");
            var f = stub.Client().Files;
            var list = await f.ListAsync(new FileOptions { Folder = "/site/", Query = "logo", Limit = 10, Offset = 5 });
            await f.ListAsync(new FileOptions { NoFolder = true, Folder = "/ignored/" });
            var found = await f.SearchAsync("site logo", new FileOptions { Folder = "/site/" });
            await f.MoveAsync("f1", "/brand/new.png");
            await f.MoveAsync("/site/logo.png", "/brand/");
            var (_, moved) = await f.MoveAsync("/site/", "/archive/2026/");
            Assert.Equal("http://engine.test/files?q=logo&limit=10&offset=5&folder=%2Fsite%2F", stub.Requests[0].Url);
            Assert.Equal("http://engine.test/files/folders?parent=%2Fsite%2F", stub.Requests[1].Url);
            Assert.Equal(new[] { "Logos Old" }, list.Folders.Select(d => d.Name));
            Assert.Equal("http://engine.test/files?folderless=true", stub.Requests[2].Url);
            Assert.Equal(("site", "logo.png", "/site/logo.png", true), (found.Results[0].Folder!.Name, found.Results[1].File!.Name, found.Results[1].Path, found.Truncated));
            Assert.Equal("{\"folder\":\"/brand/\",\"name\":\"new.png\"}", stub.Requests[4].Body);
            Assert.Equal("PATCH", stub.Requests[4].Method.Method);
            Assert.Equal("{\"folder\":\"/brand/\"}", stub.Requests[5].Body);
            Assert.Equal(("http://engine.test/files/folders?path=%2Fsite%2F", "{\"name\":\"2026\",\"parent\":\"/archive/\"}"), (stub.Requests[6].Url, stub.Requests[6].Body));
            Assert.Equal("/archive/2026/", moved!.Path);
            Assert.Equal("INVALID_PATH", (await Assert.ThrowsAsync<SynthigyException>(() => f.MoveAsync("f1", "new.png"))).Code);
        }

        [Fact]
        public async Task FoldersSharingAndDelete()
        {
            var stub = new Stub { Fallback = s => Stub.Response(200, s.Url.Contains("/access") ? "{\"read\":{\"users\":[{\"xid\":\"u1\"}],\"groups\":[]},\"write\":{\"users\":[],\"groups\":[]},\"delete\":{\"users\":[],\"groups\":[]}}" : "{\"xid\":\"d1\",\"name\":\"img\",\"path\":\"/site/img/\",\"writable\":true,\"public\":true,\"cache\":60,\"settings\":{\"public\":true,\"cache\":null}}") };
            var f = stub.Client().Files;
            var d = await f.FolderAsync("/site/img/", new FileOptions().SetPublic(true).InheritCache().SetCanLink(false));
            await f.ShareAsync("/site/", "read", new[] { "u1" }, null);
            await f.UnshareAsync("d1", "write", null, new[] { "g1" });
            var access = await f.AccessAsync("/site/");
            await f.DeleteAsync("/site/old/");
            await f.DeleteAsync("/site/a.png");
            Assert.Equal((HttpMethod.Put, "http://engine.test/files/folders?path=%2Fsite%2Fimg%2F", "{\"public\":true,\"cache\":null,\"can_link\":false}"), (stub.Requests[0].Method, stub.Requests[0].Url, stub.Requests[0].Body));
            Assert.Equal(("/site/img/", true, 60, true, null), (d.Path, d.Writable, d.Cache, d.Settings.Public, d.Settings.Cache));
            Assert.Equal(("http://engine.test/files/folders/share?path=%2Fsite%2F", "{\"access\":\"read\",\"users\":[\"u1\"],\"groups\":[]}"), (stub.Requests[1].Url, stub.Requests[1].Body));
            Assert.Equal("http://engine.test/files/folders/d1/unshare", stub.Requests[2].Url);
            Assert.Equal("u1", access.Read.Users.Single().Xid);
            Assert.Equal((HttpMethod.Delete, "http://engine.test/files/folders?path=%2Fsite%2Fold%2F"), (stub.Requests[4].Method, stub.Requests[4].Url));
            Assert.Equal("http://engine.test/files?path=%2Fsite%2Fa.png", stub.Requests[5].Url);
        }

        [Fact]
        public async Task VersionsRestoreAndLinksResolveAPathFirst()
        {
            var stub = new Stub()
                .Reply(200, Info).Reply(200, "{\"versions\":[{\"id\":7,\"at\":\"t\",\"by\":\"u1\",\"hash\":\"h\",\"size\":3,\"content_type\":\"image/png\",\"current\":true}]}")
                .Reply(200, Info)
                .Reply(200, "{\"xid\":\"l1\",\"file\":\"f1\",\"created_by\":\"u1\",\"expires_at\":\"t\",\"max_downloads\":3,\"downloads\":0,\"inline\":true,\"url\":\"https://e/l/x\"}")
                .Reply(200, "{\"links\":[{\"xid\":\"l1\",\"file\":\"f1\"}]}")
                .Reply(200, "")
                .Reply(404, "{\"error\":{\"message\":\"no\",\"code\":\"FILE_NOT_FOUND\"}}");
            var f = stub.Client().Files;
            var versions = await f.VersionsAsync("/site/logo.png");
            await f.RestoreAsync("f1", 7);
            var link = await f.LinkAsync("f1", new FileOptions { LinkExpires = 60, LinkMaxDownloads = 3, Inline = true });
            var links = await f.LinksAsync("f1");
            await f.UnlinkAsync("l1");
            Assert.Equal(("http://engine.test/files/info?path=%2Fsite%2Flogo.png", "http://engine.test/files/f1/versions"), (stub.Requests[0].Url, stub.Requests[1].Url));
            Assert.Equal((7L, true), (versions.Single().Id, versions.Single().Current));
            Assert.Equal((HttpMethod.Post, "http://engine.test/files/f1/versions/7/restore"), (stub.Requests[2].Method, stub.Requests[2].Url));
            Assert.Equal("{\"expires\":60,\"max_downloads\":3,\"inline\":true}", stub.Requests[3].Body);
            Assert.Equal(("https://e/l/x", 3), (link.Url, link.MaxDownloads));
            Assert.Single(links);
            Assert.Equal((HttpMethod.Delete, "http://engine.test/files/links/l1"), (stub.Requests[5].Method, stub.Requests[5].Url));
            Assert.Equal(("FILE_NOT_FOUND", 404), await Code(() => f.LinkAsync("/gone.png")));
        }

        [Fact]
        public void UrlsNeedNoRequest()
        {
            var f = new Stub().Client().Files;
            Assert.Equal("http://engine.test/files/f1", f.Url("f1"));
            Assert.Equal("http://engine.test/files/path/site/my%20logo%2B1.png?disposition=inline", f.Url("/site/my logo+1.png", new FileOptions { Inline = true }));
        }

        [Fact]
        public async Task ServeRelaysTheBrowsersConditionalsAndTheEnginesAnswer()
        {
            var stub = new Stub()
                .Reply(_ =>
                {
                    var r = Stub.Response(206, "ng");
                    r.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"abc\"");
                    r.Headers.TryAddWithoutValidation("X-Secret", "no");
                    r.Content.Headers.TryAddWithoutValidation("Content-Disposition", "inline; filename=logo.png");
                    return r;
                })
                .Reply(403, "{\"error\":{\"message\":\"no\",\"code\":\"ROW_FORBIDDEN\"}}");
            var f = stub.Client().Files;
            using (var s = await f.ServeAsync("/site/logo.png", new Dictionary<string, string> { ["range"] = "bytes=1-", ["Cookie"] = "c" }, o: new FileOptions { Inline = true, ActingSession = "u1" }))
            {
                Assert.Equal((206, "\"abc\"", "inline; filename=logo.png", "ng"), (s.Status, s.Headers["ETag"], s.Headers["Content-Disposition"], new StreamReader(s.Body).ReadToEnd()));
                Assert.False(s.Headers.ContainsKey("X-Secret"));
                Assert.Equal(("bytes=1-", "u1"), (stub.Requests[0].Headers["Range"], stub.Requests[0].Headers["X-Acting-Session"]));
                Assert.False(stub.Requests[0].Headers.ContainsKey("Cookie"));
                Assert.Equal("http://engine.test/files?path=%2Fsite%2Flogo.png&disposition=inline", stub.Requests[0].Url);
            }
            using (var s = await f.ServeAsync("f1", new Dictionary<string, string>()))
                Assert.Equal(403, s.Status);
        }

        [Fact]
        public async Task FileCallsIgnoreTheClientsKeyFormat()
        {
            var stub = new Stub().Reply(200, Info);
            var fi = await stub.Client(keyFormat: "camel").Files.InfoAsync("f1");
            Assert.Equal("image/png", fi!.ContentType);
            Assert.DoesNotContain("key_format", stub.Requests[0].Url);
        }
    }
}
