using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>One login in flight, from LoginStartAsync to the callback.</summary>
    public sealed class PendingLogin
    {
        [JsonPropertyName("code_verifier")] public string CodeVerifier { get; set; } = "";
        [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";
        [JsonPropertyName("return_to")] public string ReturnTo { get; set; } = "/";
        [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    }

    /// <summary>Holds in-flight logins; TakeAsync is one-shot and answers null for an unknown or expired state.</summary>
    public interface ILoginStore
    {
        Task PutAsync(string state, PendingLogin login, CancellationToken ct);
        Task<PendingLogin?> TakeAsync(string state, CancellationToken ct);
    }

    /// <summary>In-memory logins, single process only: behind a load balancer the callback can land elsewhere.</summary>
    public sealed class MemoryLoginStore : ILoginStore
    {
        readonly TimeSpan ttl;
        readonly ConcurrentDictionary<string, PendingLogin> pending = new ConcurrentDictionary<string, PendingLogin>();

        public MemoryLoginStore(TimeSpan? ttl = null) => this.ttl = ttl is { } t && t > TimeSpan.Zero ? t : SynthigyClient.LoginTtl;

        public Task PutAsync(string state, PendingLogin login, CancellationToken ct)
        {
            var cutoff = DateTimeOffset.UtcNow - ttl;
            foreach (var kv in pending.Where(kv => kv.Value.CreatedAt <= cutoff).ToList()) pending.TryRemove(kv.Key, out _);
            pending[state] = login;
            return Task.CompletedTask;
        }

        public Task<PendingLogin?> TakeAsync(string state, CancellationToken ct) =>
            Task.FromResult(pending.TryRemove(state, out var l) && l.CreatedAt > DateTimeOffset.UtcNow - ttl ? l : null);
    }

    public sealed class LoginStartOptions
    {
        /// <summary>The callback on your server, registered on this OAuth client.</summary>
        public string RedirectUri { get; set; } = "";

        public string ReturnTo { get; set; } = "/";
        public string Scope { get; set; } = "openid";

        /// <summary>The browser-facing engine URL, when it differs from Endpoint.</summary>
        public string? PublicEndpoint { get; set; }
    }

    public sealed class LoginUser
    {
        public string Xid { get; set; } = "";
        public string Sid { get; set; } = "";
        public string Name { get; set; } = "";
        public List<string> Scopes { get; set; } = new List<string>();
    }

    public sealed class LoginResult
    {
        public LoginUser User { get; set; } = new LoginUser();
        public JsonObject Tokens { get; set; } = new JsonObject();
        public string ReturnTo { get; set; } = "/";
    }

    public sealed partial class SynthigyClient
    {
        /// <summary>How long a login may take; longer than the engine's 8-minute login window.</summary>
        public static readonly TimeSpan LoginTtl = TimeSpan.FromMinutes(10);

        /// <summary>Starts a person's login (authorization code + PKCE) and answers the URL to send their browser to.</summary>
        public async Task<string> LoginStartAsync(LoginStartOptions o, CancellationToken ct = default)
        {
            var store = RequireLogin();
            if (string.IsNullOrEmpty(o.RedirectUri))
                throw new SynthigyException("LoginStartAsync needs RedirectUri: the URL on your server the engine sends the browser back to, registered on this OAuth client.",
                    "LOGIN_REQUIRES_CONFIDENTIAL_CLIENT");
            var state = RandomToken(24);
            var nonce = RandomToken(24);
            var verifier = RandomToken(32);
            string challenge;
            using (var sha = SHA256.Create()) challenge = Base64Url(sha.ComputeHash(Encoding.ASCII.GetBytes(verifier)));
            await store.PutAsync(state, new PendingLogin
            {
                CodeVerifier = verifier, Nonce = nonce, ReturnTo = string.IsNullOrEmpty(o.ReturnTo) ? "/" : o.ReturnTo, CreatedAt = DateTimeOffset.UtcNow,
            }, ct).ConfigureAwait(false);
            var q = new[]
            {
                ("response_type", "code"), ("client_id", clientId!), ("redirect_uri", o.RedirectUri),
                ("scope", string.IsNullOrEmpty(o.Scope) ? "openid" : o.Scope), ("state", state),
                ("code_challenge", challenge), ("code_challenge_method", "S256"), ("nonce", nonce),
            };
            var b = string.IsNullOrEmpty(o.PublicEndpoint) ? endpoint : o.PublicEndpoint!.TrimEnd('/');
            return b + "/oauth/authorize?" + string.Join("&", q.Select(p => p.Item1 + "=" + Uri.EscapeDataString(p.Item2)));
        }

        /// <summary>Exchanges the callback's code for tokens and the person behind them.</summary>
        public async Task<LoginResult> LoginCompleteAsync(string code, string state, string redirectUri, CancellationToken ct = default)
        {
            var store = RequireLogin();
            var pending = await TakePendingAsync(store, state, ct).ConfigureAwait(false)
                ?? throw new SynthigyException("unknown or expired login state: the store never saw it, it was already consumed, or it timed out. " +
                    "A callback landing on a different instance than the one that started the login does this.", "LOGIN_STATE_UNKNOWN");
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri,
                ["client_id"] = clientId!, ["client_secret"] = clientSecret!, ["code_verifier"] = pending.CodeVerifier,
            });
            var req = new HttpRequestMessage(HttpMethod.Post, endpoint + "/oauth/token") { Content = form };
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var deadline = timeout.HasValue ? new CancellationTokenSource(timeout.Value) : null;
            using var linked = deadline != null ? CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token) : null;
            HttpResponseMessage resp;
            try
            {
                resp = await http.SendAsync(req, linked?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw SynthigyException.Timeout(e);
            }
            catch (HttpRequestException e)
            {
                throw SynthigyException.Transport(e);
            }
            using (resp)
            {
                var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var status = (int)resp.StatusCode;
                if (status < 200 || status >= 300)
                    throw new SynthigyException($"authorization-code exchange failed ({status})", "LOGIN_EXCHANGE_FAILED")
                    {
                        Status = status, Details = System.Text.Json.JsonSerializer.SerializeToElement(raw),
                    };
                JsonObject? tokens = null;
                try { tokens = JsonNode.Parse(raw) as JsonObject; } catch (System.Text.Json.JsonException) { }
                if (tokens == null) throw new SynthigyException("token response is not JSON", "LOGIN_EXCHANGE_FAILED");
                var claims = JwtClaims(Event.Str(tokens, "id_token"))
                    ?? throw new SynthigyException("token response carried no readable id_token: request the openid scope, which is what names the user.", "LOGIN_EXCHANGE_FAILED");
                var xid = Event.Str(claims, "xid");
                if (xid == "")
                    throw new SynthigyException("id_token carries no xid claim: without it the user can't be identified, and calls would silently run as this service.", "LOGIN_EXCHANGE_FAILED");
                if (Event.Str(claims, "nonce") != pending.Nonce)
                    throw new SynthigyException("id_token nonce does not match the one this login started with", "LOGIN_NONCE_MISMATCH");
                var scope = Event.Str(tokens, "scope");
                if (scope == "") scope = Event.Str(claims, "scope");
                return new LoginResult
                {
                    User = new LoginUser { Xid = xid, Sid = Event.Str(JwtClaims(Event.Str(tokens, "access_token")) ?? new JsonObject(), "sid"), Name = Event.Str(claims, "sub"), Scopes = scope.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList() },
                    Tokens = tokens,
                    ReturnTo = pending.ReturnTo,
                };
            }
        }

        /// <summary>Discards a login whose callback came back with an error; answers where the visitor was headed, or null for an unknown state.</summary>
        public async Task<string?> LoginCancelAsync(string state, CancellationToken ct = default)
        {
            var store = loginStore ?? throw NoLoginStore();
            return (await TakePendingAsync(store, state, ct).ConfigureAwait(false))?.ReturnTo;
        }

        ILoginStore RequireLogin()
        {
            if (string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
                throw new SynthigyException("login needs ClientId + ClientSecret: the code exchange authenticates this process as a confidential client. " +
                    "A browser or native app is a public client and drives the same flow with a PKCE library of its own.", "LOGIN_REQUIRES_CONFIDENTIAL_CLIENT");
            return loginStore ?? throw NoLoginStore();
        }

        static SynthigyException NoLoginStore() => new SynthigyException(
            "no login store: set ClientOptions.LoginStore to an ILoginStore backed by whatever already holds your sessions. " +
            "For a single-process dev server, pass new MemoryLoginStore().", "NO_LOGIN_STORE");

        static async Task<PendingLogin?> TakePendingAsync(ILoginStore store, string state, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(state)) return null;
            var p = await store.TakeAsync(state, ct).ConfigureAwait(false);
            return p == null || DateTimeOffset.UtcNow - p.CreatedAt >= LoginTtl ? null : p;
        }

        internal static JsonObject? JwtClaims(string jwt)
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2) return null;
            try
            {
                var s = parts[1].Replace('-', '+').Replace('_', '/');
                s += new string('=', (4 - s.Length % 4) % 4);
                return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(s))) as JsonObject;
            }
            catch (Exception)
            {
                return null;
            }
        }

        static string RandomToken(int n)
        {
            var buf = new byte[n];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(buf);
            return Base64Url(buf);
        }

        internal static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
