using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    public sealed partial class SynthigyClient
    {
        internal sealed class SubscriptionMirror
        {
            internal Dictionary<string, Descriptor> Data = new Dictionary<string, Descriptor>();
            internal SortedSet<string> Entities = new SortedSet<string>(StringComparer.Ordinal);
            internal SortedSet<string> EntityOps = new SortedSet<string>(StringComparer.Ordinal);
            internal SortedSet<string> Relations = new SortedSet<string>(StringComparer.Ordinal);
            internal SortedSet<string> Models = new SortedSet<string>(StringComparer.Ordinal);

            internal void Clear()
            {
                Data = new Dictionary<string, Descriptor>();
                Entities.Clear();
                EntityOps.Clear();
                Relations.Clear();
                Models.Clear();
            }

            internal Dictionary<string, object?> Body(string? stream = null)
            {
                var items = new List<object?>();
                foreach (var k in Data.Keys.OrderBy(k => k, StringComparer.Ordinal))
                {
                    var item = new Dictionary<string, object?> { ["type"] = "data", ["records"] = Data[k].Records };
                    if (Data[k].Operations != null) item["operations"] = Data[k].Operations;
                    if (Data[k].ActingSession != null) item["acting_sid"] = Data[k].ActingSession;
                    items.Add(item);
                }
                if (Entities.Count > 0)
                {
                    var item = new Dictionary<string, object?> { ["type"] = "entity", ["entities"] = Entities.ToList() };
                    if (EntityOps.Count > 0) item["operations"] = EntityOps.ToList();
                    items.Add(item);
                }
                if (Relations.Count > 0) items.Add(new Dictionary<string, object?> { ["type"] = "relation", ["relations"] = Relations.ToList() });
                foreach (var t in Models) items.Add(new Dictionary<string, object?> { ["type"] = t });
                var body = new Dictionary<string, object?> { ["subscriptions"] = items };
                if (!string.IsNullOrEmpty(stream)) body["stream"] = stream;
                return body;
            }
        }

        readonly SubscriptionMirror subs = new SubscriptionMirror();

        /// <summary>Sends the whole local subscription set; the engine replaces its copy.</summary>
        internal async Task FlushSubscriptionsAsync(CancellationToken ct)
        {
            string json;
            lock (subs) json = Json.Serialize(subs.Body());
            await PostSubscriptionsAsync(json, ct).ConfigureAwait(false);
        }

        Task<string> PostSubscriptionsAsync(string json, CancellationToken ct) =>
            RequestJsonAsync(() => JsonPost(endpoint + "/data/subscription/set", json), "Subscription set", ct);

        /// <summary>Adds a record subscription and answers its handle for UnsubscribeAsync.</summary>
        internal async Task<string> SubscribeAsync(Descriptor descriptor, string? key = null, CancellationToken ct = default)
        {
            var k = key ?? descriptor.Key;
            lock (subs) subs.Data[k] = descriptor;
            await FlushSubscriptionsAsync(ct).ConfigureAwait(false);
            return k;
        }

        internal async Task UnsubscribeAsync(string handle, CancellationToken ct = default)
        {
            bool existed;
            lock (subs) existed = subs.Data.Remove(handle);
            if (existed) await FlushSubscriptionsAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Subscribes to model deploys: the runtime model, or the deployed model when raw.</summary>
        internal Task SubscribeModelAsync(bool raw = false, CancellationToken ct = default)
        {
            lock (subs) subs.Models.Add(raw ? "deployed-model" : "runtime-model");
            return FlushSubscriptionsAsync(ct);
        }

        internal async Task UnsubscribeModelAsync(bool raw = false, CancellationToken ct = default)
        {
            bool existed;
            lock (subs) existed = subs.Models.Remove(raw ? "deployed-model" : "runtime-model");
            if (existed) await FlushSubscriptionsAsync(ct).ConfigureAwait(false);
        }

        /// <summary>Replaces the whole subscription set with these record descriptors.</summary>
        internal Task SetSubscriptionsAsync(IEnumerable<Descriptor> descriptors, CancellationToken ct = default)
        {
            lock (subs)
            {
                subs.Clear();
                foreach (var d in descriptors) subs.Data[d.Key] = d;
            }
            return FlushSubscriptionsAsync(ct);
        }

        internal Task ClearSubscriptionsAsync(CancellationToken ct = default)
        {
            lock (subs) subs.Clear();
            return FlushSubscriptionsAsync(ct);
        }

        /// <summary>The engine's view of the subscriptions of this client's watch stream, or of the client when none is open.</summary>
        public async Task<JsonObject> SubscriptionsAsync(CancellationToken ct = default)
        {
            WatchMultiplexer? m;
            lock (muxLock) m = mux;
            var stream = m?.StreamId;
            var url = endpoint + "/data/subscription/status" + (string.IsNullOrEmpty(stream) ? "" : "?stream=" + Uri.EscapeDataString(stream));
            var raw = await RequestJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), "Request", ct).ConfigureAwait(false);
            return Json.Parse(raw, "subscription status") as JsonObject ?? new JsonObject();
        }

        /// <summary>Sends the watch union as the given stream's whole set.</summary>
        internal async Task<JsonObject> SetUnionAsync(WatchInterest union, IEnumerable<Descriptor> groups, bool wantSchema, string stream, CancellationToken ct)
        {
            var set = new SubscriptionMirror();
            foreach (var d in groups)
                set.Data[d.Key] = d;
            foreach (var e in union.Entities) set.Entities.Add(e);
            foreach (var o in union.EntityOps) set.EntityOps.Add(o);
            foreach (var r in union.Relations) set.Relations.Add(r);
            if (wantSchema) set.Models.Add("runtime-model");
            var raw = await PostSubscriptionsAsync(Json.Serialize(set.Body(stream)), ct).ConfigureAwait(false);
            return Json.Parse(raw, "subscription set") as JsonObject ?? new JsonObject();
        }
    }
}
