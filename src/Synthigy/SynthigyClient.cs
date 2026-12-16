using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>A client for the engine's /data endpoint, safe for concurrent use.</summary>
    public sealed partial class SynthigyClient : IDisposable
    {
        /// <summary>The platform API every token is bound to by default.</summary>
        public const string PlatformAudience = "https://synthigy.com";

        public const string Version = "0.4.0";

        static SynthigyClient? current;

        readonly string endpoint;
        readonly string? defaultKeyFormat;
        readonly string defaultAudience;
        readonly TimeSpan? timeout;
        readonly HttpClient http;
        readonly bool ownsHttp;
        readonly ITokenSource tokens;
        readonly bool keepAlive;
        readonly string? clientId;
        internal string? ClientId => clientId;
        readonly string? clientSecret;
        readonly ILoginStore? loginStore;

        public SynthigyClient(ClientOptions? options = null)
        {
            var o = options ?? new ClientOptions();
            var ep = Pick(o.Endpoint, Environment.GetEnvironmentVariable("SYNTHIGY_ENDPOINT"));
            if (ep == null)
                throw new SynthigyException("no endpoint: set ClientOptions.Endpoint, or SYNTHIGY_ENDPOINT (run under `synthigy exec`)", "NO_ENDPOINT");
            endpoint = ep.TrimEnd('/');
            defaultAudience = Pick(o.Audience, Environment.GetEnvironmentVariable("SYNTHIGY_AUDIENCE")) ?? PlatformAudience;
            defaultKeyFormat = o.KeyFormat;
            timeout = o.Timeout;
            ownsHttp = o.HttpClient == null;
            http = o.HttpClient ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            keepAlive = o.KeepAlive;
            clientId = o.ClientId;
            clientSecret = o.ClientSecret;
            loginStore = o.LoginStore;

            if (o.Token != null)
                tokens = new StaticTokenSource(o.Token);
            else if (!string.IsNullOrEmpty(o.ClientId) && !string.IsNullOrEmpty(o.ClientSecret))
                tokens = new ClientCredentialsTokenSource(endpoint + "/oauth/token", o.ClientId!, o.ClientSecret!, o.Scope, http);
            else if (Environment.GetEnvironmentVariable("SYNTHIGY_SUPERVISED") == "1")
                tokens = new SupervisedTokenSource(SupervisedIO.Shared);
            else if (Pick(Environment.GetEnvironmentVariable("SYNTHIGY_TOKEN")) is string envToken)
                tokens = new StaticTokenSource(envToken);
            else
                throw NoToken();
            if (keepAlive) Multiplexer();
        }

        public string Endpoint => endpoint;

        /// <summary>Installs the process-wide client, closing the one before it.</summary>
        public static SynthigyClient Connect(ClientOptions? options = null)
        {
            var next = new SynthigyClient(options);
            Interlocked.Exchange(ref current, next)?.Dispose();
            return next;
        }

        /// <summary>Closes the process-wide client.</summary>
        public static void Disconnect() => Interlocked.Exchange(ref current, null)?.Dispose();

        /// <summary>The process-wide client Connect installed.</summary>
        public static SynthigyClient Default =>
            Volatile.Read(ref current) ?? throw new SynthigyException("not connected: call SynthigyClient.Connect first", "NOT_CONNECTED");

        public void Dispose()
        {
            CloseMultiplexer();
            if (ownsHttp) http.Dispose();
        }

        /// <summary>An access token for CallOptions.Audience, or the client's audience.</summary>
        public Task<string> TokenAsync(CallOptions? options = null, CancellationToken ct = default) =>
            tokens.GetTokenAsync(Pick(options?.Audience) ?? defaultAudience, ct);

        /// <summary>Runs raw operations in one request; per-op failures stay on each OpResult.</summary>
        public async Task<IReadOnlyList<OpResult>> ExecAsync(IEnumerable<Operation> operations, CallOptions? options = null, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["operations"] = operations.ToList() };
            if (Pick(options?.ActingSession) is string actingAs) body["acting_sid"] = actingAs;
            if ((Pick(options?.KeyFormat) ?? Pick(defaultKeyFormat)) is string kf) body["key_format"] = kf;

            var (raw, rid) = await PostDataAsync(body, ct).ConfigureAwait(false);
            if (Json.Parse(raw, "response") is not JsonObject env)
                throw new SynthigyException("failed to decode response: not an object", "INTERNAL_ERROR");
            if (env["error"] is JsonObject topError)
                throw SynthigyException.FromServer(Json.Decode<ServerError>(topError), 0, rid);
            var results = new List<OpResult>();
            if (env["results"] is JsonArray arr)
            {
                var items = arr.ToList();
                arr.Clear();
                foreach (var item in items.OfType<JsonObject>())
                {
                    item.TryGetPropertyValue("data", out var data);
                    item.Remove("data");
                    var ok = (item["ok"] as JsonValue)?.TryGetValue<bool>(out var b) == true && b;
                    results.Add(new OpResult
                    {
                        Ok = ok,
                        Data = data,
                        RequestId = rid,
                        Error = ok ? null : SynthigyException.FromServer(Json.Decode<ServerError>(item["error"]), 0, rid),
                    });
                }
            }
            return results;
        }

        /// <summary>Keyed exec: {alias: TypedOp or Operation} in ONE request → {alias: decoded}. Insertion order is the write order; a failed TypedOp slot decodes to its SynthigyException VALUE; a raw Operation passes its OpResult through.</summary>
        public async Task<Dictionary<string, object?>> ExecAsync(IReadOnlyDictionary<string, object?> keyed, CallOptions? options = null, CancellationToken ct = default)
        {
            var ops = new List<Operation>();
            foreach (var v in keyed.Values) ops.Add(v is ITypedOp t ? t.Operation : (Operation)v!);
            var results = await ExecAsync(ops, options, ct).ConfigureAwait(false);
            var decoded = new Dictionary<string, object?>();
            var i = 0;
            foreach (var kv in keyed)
            {
                var slot = kv.Value is ITypedOp t ? t.Decode(results[i]) : results[i];
                if (options?.ThrowOnError == true && slot is SynthigyException ex) throw ex;
                decoded[kv.Key] = slot;
                i++;
            }
            return decoded;
        }

        /// <summary>Runs one op-builder value; throws its SynthigyException on failure.</summary>
        public async Task<T?> ExecOpAsync<T>(TypedOp<T> op, CallOptions? options = null, CancellationToken ct = default)
        {
            var results = await ExecAsync(new[] { op.Operation }, options, ct).ConfigureAwait(false);
            if (results.Count == 0) throw new SynthigyException("server returned no results", "INTERNAL_ERROR");
            var v = op.Decode(results[0]);
            if (v is SynthigyException ex) throw ex;
            return (T?)v;
        }

        internal async Task<OpResult> ExecOneAsync(Operation op, CallOptions? options, CancellationToken ct)
        {
            var results = await ExecAsync(new[] { op }, options, ct).ConfigureAwait(false);
            if (results.Count == 0) throw new SynthigyException("server returned no results", "INTERNAL_ERROR");
            if (!results[0].Ok) throw results[0].Error!;
            return results[0];
        }

        internal const int BusyAttempts = 3;

        internal const int BusyMaxSeconds = 10;

        static readonly Random Jitter = new Random();

        /// <summary>The wait before resending a SERVER_BUSY request: Retry-After (1 s when absent) with ±50% jitter.</summary>
        internal static Func<TimeSpan?, TimeSpan> BusyDelay = retryAfter =>
        {
            var seconds = retryAfter is { } d && d > TimeSpan.Zero ? Math.Min(d.TotalSeconds, BusyMaxSeconds) : 1;
            double r;
            lock (Jitter) r = Jitter.NextDouble();
            return TimeSpan.FromSeconds(seconds / 2 + r * seconds);
        };

        async Task<(string Body, string? RequestId)> PostDataAsync(object body, CancellationToken ct)
        {
            var json = Json.Serialize(body);
            var started = DateTime.UtcNow;
            for (var attempt = 1; ; attempt++)
            {
                var left = attempt > 1 && timeout.HasValue ? timeout.Value - (DateTime.UtcNow - started) : (TimeSpan?)null;
                using var resp = await SendAsync(() => JsonPost(endpoint + "/data", json), ct, limit: left).ConfigureAwait(false);
                var rid = RequestIdOf(resp);
                var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var status = (int)resp.StatusCode;
                if (status == 403)
                    throw SynthigyException.FromServer(ServerError.Parse(raw) ?? new ServerError { Message = "Forbidden", Code = "FORBIDDEN" }, 403, rid);
                if (status >= 200 && status < 300) return (raw, rid);
                var e = SynthigyException.Http(raw, status, "Request failed", rid);
                if (attempt >= BusyAttempts || e.Code != "SERVER_BUSY") throw e;
                var wait = BusyDelay(resp.Headers.RetryAfter?.Delta);
                if (timeout.HasValue && DateTime.UtcNow - started + wait >= timeout.Value) throw e;
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }

        internal async Task<string> RequestJsonAsync(Func<HttpRequestMessage> build, string what, CancellationToken ct)
        {
            using var resp = await SendAsync(build, ct).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status < 200 || status >= 300) throw SynthigyException.Http(raw, status, what + " failed", RequestIdOf(resp));
            return raw;
        }

        internal static HttpRequestMessage JsonPost(string url, string json) =>
            new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        /// <summary>Sends with a bearer token, retrying once on 401 with a fresh one; a second 401 throws UNAUTHORIZED.</summary>
        internal async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct, bool streaming = false, bool replayable = true, TimeSpan? limit = null)
        {
            var resp = await AttemptAsync(build, ct, streaming, limit).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && tokens is not StaticTokenSource && replayable)
            {
                resp.Dispose();
                tokens.Clear();
                resp = await AttemptAsync(build, ct, streaming, limit).ConfigureAwait(false);
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                var rid = RequestIdOf(resp);
                resp.Dispose();
                throw new SynthigyException("Unauthorized", "UNAUTHORIZED") { Status = 401, RequestId = rid };
            }
            return resp;
        }

        async Task<HttpResponseMessage> AttemptAsync(Func<HttpRequestMessage> build, CancellationToken ct, bool streaming, TimeSpan? limit)
        {
            var token = await tokens.GetTokenAsync(defaultAudience, ct).ConfigureAwait(false);
            var req = build();
            if (token != "") req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            if (!req.Headers.Contains("X-Request-Id")) req.Headers.TryAddWithoutValidation("X-Request-Id", NewRequestId());

            var budget = limit ?? timeout;
            using var deadline = !streaming && budget.HasValue ? new CancellationTokenSource(budget.Value > TimeSpan.Zero ? budget.Value : TimeSpan.Zero) : null;
            using var linked = deadline != null ? CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token) : null;
            try
            {
                var completion = streaming ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
                return await http.SendAsync(req, completion, linked?.Token ?? ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw SynthigyException.Timeout(e);
            }
            catch (HttpRequestException e)
            {
                throw SynthigyException.Transport(e);
            }
        }

        internal static string? RequestIdOf(HttpResponseMessage resp) =>
            resp.Headers.TryGetValues("X-Request-Id", out var v) ? v.FirstOrDefault() : null;

        static string NewRequestId()
        {
            var buf = new byte[12];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(buf);
            return Convert.ToBase64String(buf).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        static string? Pick(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

        internal static SynthigyException NoToken() => new SynthigyException(
            "no Synthigy token: set Token, or ClientId + ClientSecret, or set SYNTHIGY_TOKEN, or run under " +
            "`synthigy exec` (or a Synthigy agent) with SYNTHIGY_SUPERVISED=1 so a parent can supply one.", "NO_TOKEN");
    }
}
