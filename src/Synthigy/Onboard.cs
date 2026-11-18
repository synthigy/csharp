using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>Settings for OnboardAsync.</summary>
    public sealed class OnboardOptions
    {
        /// <summary>Soft-recycles the account first: strips its identities, nulls its password, revokes its sessions; leaves active alone.</summary>
        public bool? Reset { get; set; }

        /// <summary>The claim methods the page offers, for example "password" or "google"; null offers all.</summary>
        public IReadOnlyList<string>? Methods { get; set; }

        /// <summary>The link's lifetime in seconds; the engine defaults to 24 hours.</summary>
        public int? TtlSeconds { get; set; }

        /// <summary>Where a browser claim redirects to; must be one of this client's registered redirections or a loopback URI.</summary>
        public string? ReturnUrl { get; set; }
    }

    public sealed class OnboardUser
    {
        [JsonPropertyName("xid")] public string Xid { get; set; } = "";
    }

    /// <summary>A one-time account-claim link for the caller to deliver, its expiry (epoch ms) and the account.</summary>
    public sealed class OnboardResult
    {
        [JsonPropertyName("onboard_url")] public string OnboardUrl { get; set; } = "";
        [JsonPropertyName("expires_at")] public long ExpiresAt { get; set; }
        [JsonPropertyName("user")] public OnboardUser User { get; set; } = new OnboardUser();
    }

    public sealed class OnboardCompleteResult
    {
        [JsonPropertyName("user")] public OnboardUser User { get; set; } = new OnboardUser();
        [JsonPropertyName("active")] public bool Active { get; set; }
    }

    public sealed partial class SynthigyClient
    {
        /// <summary>Mints a one-time claim link for an existing account this client administers.</summary>
        public async Task<OnboardResult> OnboardAsync(string xid, OnboardOptions? options = null, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["xid"] = xid };
            if (options?.Reset != null) body["reset"] = options.Reset;
            if (options?.Methods != null) body["methods"] = options.Methods;
            if (options?.TtlSeconds != null) body["ttl_seconds"] = options.TtlSeconds;
            if (options?.ReturnUrl != null) body["return_url"] = options.ReturnUrl;
            return Json.Decode<OnboardResult>(await OnboardPostAsync("/oauth/onboard", body, ct).ConfigureAwait(false)) ?? new OnboardResult();
        }

        /// <summary>Redeems a ticket without a browser, after the caller's own proofing; the same client that minted it must call.</summary>
        public async Task<OnboardCompleteResult> OnboardCompleteAsync(string ticket, CancellationToken ct = default) =>
            Json.Decode<OnboardCompleteResult>(await OnboardPostAsync("/oauth/onboard/complete", new Dictionary<string, object?> { ["ticket"] = ticket }, ct).ConfigureAwait(false))
            ?? new OnboardCompleteResult();

        async Task<JsonNode?> OnboardPostAsync(string path, Dictionary<string, object?> body, CancellationToken ct)
        {
            var json = Json.Serialize(body);
            using var resp = await SendAsync(() => JsonPost(endpoint + path, json), ct).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status >= 200 && status < 300) return Json.Parse(raw, "onboard result");
            JsonNode? parsed = null;
            try { parsed = JsonNode.Parse(raw); } catch (System.Text.Json.JsonException) { }
            if (parsed is JsonObject o && o["error"] is JsonValue v && v.TryGetValue<string>(out var code) && code != "")
                throw new SynthigyException("onboard failed: " + code.ToUpperInvariant(), code.ToUpperInvariant()) { Status = status };
            throw SynthigyException.Http(raw, status, "onboard request failed", RequestIdOf(resp));
        }
    }
}
