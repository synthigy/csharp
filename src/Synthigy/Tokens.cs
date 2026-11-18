using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    internal interface ITokenSource
    {
        Task<string> GetTokenAsync(string audience, CancellationToken ct);
        void Clear();
    }

    internal sealed class TokenCache
    {
        readonly Dictionary<string, (string Token, DateTimeOffset ExpiresAt)> tokens = new Dictionary<string, (string, DateTimeOffset)>();

        internal string? Fresh(string audience) =>
            tokens.TryGetValue(audience, out var e) && DateTimeOffset.UtcNow < e.ExpiresAt.AddSeconds(-30) ? e.Token : null;

        internal void Put(string audience, string token, double expiresInSeconds) =>
            tokens[audience] = (token, DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds));

        internal void Clear() => tokens.Clear();
    }

    internal sealed class ClientCredentialsTokenSource : ITokenSource
    {
        static double Seconds(JsonNode? n) =>
            n is JsonValue v && (v.TryGetValue<double>(out var d) || (v.TryGetValue<string>(out var str) && double.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d))) ? d : 0;

        static readonly Dictionary<string, string> RefusalCodes = new Dictionary<string, string>
        {
            ["invalid_client"] = "INVALID_CLIENT",
            ["invalid_scope"] = "INVALID_SCOPE",
            ["invalid_target"] = "INVALID_AUDIENCE",
        };

        readonly string tokenUrl, clientId, clientSecret;
        readonly string? scope;
        readonly HttpClient http;
        readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
        readonly TokenCache cache = new TokenCache();

        internal ClientCredentialsTokenSource(string tokenUrl, string clientId, string clientSecret, string? scope, HttpClient http)
        {
            this.tokenUrl = tokenUrl;
            this.clientId = clientId;
            this.clientSecret = clientSecret;
            this.scope = scope;
            this.http = http;
        }

        public async Task<string> GetTokenAsync(string audience, CancellationToken ct)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cached = cache.Fresh(audience);
                if (cached != null) return cached;
                var form = new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                };
                if (!string.IsNullOrEmpty(scope)) form["scope"] = scope!;
                if (audience != "") form["audience"] = audience;
                HttpResponseMessage resp;
                try
                {
                    resp = await http.PostAsync(tokenUrl, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
                }
                catch (HttpRequestException e)
                {
                    throw new SynthigyException(e.Message, "NETWORK_ERROR");
                }
                using (resp)
                {
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var status = (int)resp.StatusCode;
                    if (status < 200 || status >= 300) throw Refusal(status, body);
                    var tr = Json.Parse(body, "token response");
                    var token = (tr?["access_token"] as JsonValue)?.TryGetValue<string>(out var t) == true ? t : "";
                    if (token == "") throw new SynthigyException("the token endpoint answered without an access_token", "UNAUTHORIZED") { Status = status };
                    var expiresIn = Seconds(tr?["expires_in"]);
                    cache.Put(audience, token, expiresIn == 0 ? 3600 : expiresIn);
                    return token;
                }
            }
            finally
            {
                gate.Release();
            }
        }

        public void Clear()
        {
            gate.Wait();
            try { cache.Clear(); } finally { gate.Release(); }
        }

        internal static SynthigyException Refusal(int status, string body)
        {
            JsonObject? oauth = null;
            try { oauth = JsonNode.Parse(body) as JsonObject; } catch (JsonException) { }
            var refusal = (oauth?["error"] as JsonValue)?.TryGetValue<string>(out var r) == true ? r : null;
            if (string.IsNullOrEmpty(refusal))
                return new SynthigyException($"Token request failed ({status}): {body}", "UNAUTHORIZED") { Status = status };
            var msg = $"Token request refused ({status}): {refusal}";
            if ((oauth?["error_description"] as JsonValue)?.TryGetValue<string>(out var desc) == true && desc != "")
                msg += " — " + desc;
            var code = RefusalCodes.TryGetValue(refusal!, out var c) ? c : "UNAUTHORIZED";
            var e = new SynthigyException(msg, code) { Status = status, Details = JsonSerializer.SerializeToElement(oauth) };
            if (code == "INVALID_CLIENT") e.Hint = "check the client id and secret, and that the client is active";
            return e;
        }
    }

    internal sealed class StaticTokenSource : ITokenSource
    {
        readonly string token;
        internal StaticTokenSource(string token) => this.token = token;
        public Task<string> GetTokenAsync(string audience, CancellationToken ct) => Task.FromResult(token);
        public void Clear() { }
    }

    /// <summary>The supervising parent's stdio: auth.token asks over JSON-RPC lines, one reader for the process.</summary>
    internal sealed class SupervisedIO
    {
        internal static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(5);

        static readonly Lazy<SupervisedIO> shared = new Lazy<SupervisedIO>(() => new SupervisedIO(Console.In, Console.Out));
        internal static SupervisedIO? Override;
        internal static SupervisedIO Shared => Override ?? shared.Value;

        readonly TextReader input;
        readonly TextWriter output;
        readonly object writeLock = new object();
        readonly object pendingLock = new object();
        readonly Dictionary<long, TaskCompletionSource<JsonObject?>> pending = new Dictionary<long, TaskCompletionSource<JsonObject?>>();
        readonly SemaphoreSlim cacheGate = new SemaphoreSlim(1, 1);
        readonly TokenCache cache = new TokenCache();
        long nextId;
        int readerStarted;

        internal SupervisedIO(TextReader input, TextWriter output)
        {
            this.input = input;
            this.output = output;
        }

        void EnsureReader()
        {
            if (Interlocked.Exchange(ref readerStarted, 1) == 0)
                new Thread(ReadLoop) { IsBackground = true, Name = "synthigy-supervised" }.Start();
        }

        void ReadLoop()
        {
            try
            {
                string? line;
                while ((line = input.ReadLine()) != null) HandleLine(line);
            }
            catch (Exception)
            {
            }
            List<TaskCompletionSource<JsonObject?>> waiters;
            lock (pendingLock)
            {
                waiters = new List<TaskCompletionSource<JsonObject?>>(pending.Values);
                pending.Clear();
            }
            foreach (var w in waiters) w.TrySetResult(null);
        }

        void HandleLine(string line)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{') return;
            JsonObject? frame;
            try { frame = JsonNode.Parse(trimmed) as JsonObject; }
            catch (Exception) { return; }
            if (frame == null || (frame["jsonrpc"] as JsonValue)?.TryGetValue<string>(out var v) != true || v != "2.0") return;
            if ((frame["id"] as JsonValue)?.TryGetValue<long>(out var id) != true) return;
            TaskCompletionSource<JsonObject?>? tcs;
            lock (pendingLock)
            {
                if (pending.TryGetValue(id, out tcs)) pending.Remove(id);
            }
            tcs?.TrySetResult(frame);
        }

        async Task<JsonObject?> AskAsync(string method, JsonObject parameters, TimeSpan timeout)
        {
            EnsureReader();
            var tcs = new TaskCompletionSource<JsonObject?>(TaskCreationOptions.RunContinuationsAsynchronously);
            long id;
            lock (pendingLock)
            {
                id = ++nextId;
                pending[id] = tcs;
            }
            var frame = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters };
            try
            {
                lock (writeLock)
                {
                    output.Write(frame.ToJsonString() + "\n");
                    output.Flush();
                }
            }
            catch (Exception)
            {
                lock (pendingLock) pending.Remove(id);
                return null;
            }
            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout)).ConfigureAwait(false);
            if (done == tcs.Task) return tcs.Task.Result;
            lock (pendingLock) pending.Remove(id);
            return null;
        }

        internal async Task<string> GetTokenAsync(string audience, CancellationToken ct)
        {
            await cacheGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var cached = cache.Fresh(audience);
                if (cached != null) return cached;
                var parameters = new JsonObject();
                if (audience != "") parameters["audience"] = audience;
                var frame = await AskAsync("auth.token", parameters, AskTimeout).ConfigureAwait(false);
                if (frame == null)
                    throw new SynthigyException(
                        "Timed out waiting for auth.token from the supervising parent. Check the parent process " +
                        "(synthigy exec/agent, or the robotics commander) is still connected.", "NO_TOKEN");
                if (frame["error"] is JsonObject err)
                {
                    var msg = (err["message"] as JsonValue)?.TryGetValue<string>(out var m) == true && m != "" ? m : "auth.token request denied";
                    throw new SynthigyException(msg, "NO_TOKEN");
                }
                var result = frame["result"] as JsonObject;
                var token = (result?["token"] as JsonValue)?.TryGetValue<string>(out var t) == true ? t : "";
                if (token == "") throw new SynthigyException("auth.token response carried no token", "NO_TOKEN");
                cache.Put(audience, token, ExpiresIn(result?["expires_in"]) ?? 300);
                return token;
            }
            finally
            {
                cacheGate.Release();
            }
        }

        internal void Clear()
        {
            cacheGate.Wait();
            try { cache.Clear(); } finally { cacheGate.Release(); }
        }

        static double? ExpiresIn(JsonNode? node)
        {
            if (node is not JsonValue v) return null;
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) &&
                double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p))
                return p;
            return null;
        }
    }

    internal sealed class SupervisedTokenSource : ITokenSource
    {
        readonly SupervisedIO io;
        internal SupervisedTokenSource(SupervisedIO io) => this.io = io;
        public Task<string> GetTokenAsync(string audience, CancellationToken ct) => io.GetTokenAsync(audience, ct);
        public void Clear() => io.Clear();
    }
}
