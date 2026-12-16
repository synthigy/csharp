using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>Settings for the history reads; each read uses the ones it knows.</summary>
    public sealed class HistoryOptions
    {
        public object? Tenant { get; set; }
        public bool? IncludeDeleted { get; set; }
        public int? Limit { get; set; }

        /// <summary>The audit track, for example "entity".</summary>
        public string? Track { get; set; }

        /// <summary>Timeline grouping: ":request", ":actor" or ":scope".</summary>
        public string? GroupBy { get; set; }

        public object? From { get; set; }

        /// <summary>The upper bound; the engine needs one, so it defaults to now.</summary>
        public object? To { get; set; }

        /// <summary>SinceAsync answers what came strictly after this timestamp.</summary>
        public object? Cursor { get; set; }

        /// <summary>SinceAsync answers rows after this seq; pass the last row's seq to page (0 to start).</summary>
        public long? Seq { get; set; }
    }

    /// <summary>The temporal reads over the audit history (POST /history).</summary>
    public sealed class HistoryApi
    {
        readonly SynthigyClient c;
        internal HistoryApi(SynthigyClient c) => this.c = c;

        /// <summary>A record's attributes as they were at a timestamp.</summary>
        public Task<JsonNode?> GetAtAsync(string recordXid, string at, HistoryOptions? o = null, CancellationToken ct = default)
        {
            var opts = new Dictionary<string, object?> { ["record-xid"] = recordXid, ["at"] = at };
            if (o?.Tenant != null) opts["tenant"] = o.Tenant;
            if (o?.IncludeDeleted != null) opts["include-deleted?"] = o.IncludeDeleted;
            return PostAsync("get-at", opts, ct);
        }

        /// <summary>The events of one record, or of every record when recordXid is null.</summary>
        public Task<JsonNode?> EventsAsync(string? recordXid = null, HistoryOptions? o = null, CancellationToken ct = default)
        {
            var opts = new Dictionary<string, object?> { ["between"] = Between(o) };
            if (!string.IsNullOrEmpty(recordXid)) opts["record-xid"] = recordXid;
            Common(opts, o, track: true);
            return PostAsync("events", opts, ct);
        }

        public Task<JsonNode?> DiffAsync(string recordXid, string fromTs, string toTs, HistoryOptions? o = null, CancellationToken ct = default)
        {
            var opts = new Dictionary<string, object?> { ["record-xid"] = recordXid, ["from-ts"] = fromTs, ["to-ts"] = toTs };
            if (o?.Tenant != null) opts["tenant"] = o.Tenant;
            return PostAsync("diff", opts, ct);
        }

        /// <summary>Events grouped by request, actor or scope.</summary>
        public Task<JsonNode?> TimelineAsync(HistoryOptions? o = null, CancellationToken ct = default)
        {
            var opts = new Dictionary<string, object?> { ["between"] = Between(o) };
            if (!string.IsNullOrEmpty(o?.GroupBy)) opts["group-by"] = o!.GroupBy;
            Common(opts, o, track: false);
            return PostAsync("timeline", opts, ct);
        }

        /// <summary>Events strictly after Cursor, oldest first.</summary>
        public Task<JsonNode?> SinceAsync(HistoryOptions? o = null, CancellationToken ct = default)
        {
            var opts = new Dictionary<string, object?>();
            if (o?.Cursor != null) opts["cursor"] = o.Cursor;
            if (o?.Seq != null) opts["seq"] = o.Seq;
            Common(opts, o, track: true);
            return PostAsync("since", opts, ct);
        }

        static void Common(Dictionary<string, object?> opts, HistoryOptions? o, bool track)
        {
            if (o?.Tenant != null) opts["tenant"] = o.Tenant;
            if (o?.Limit != null) opts["limit"] = o.Limit;
            if (track && !string.IsNullOrEmpty(o?.Track)) opts["track"] = o!.Track;
        }

        static object?[] Between(HistoryOptions? o) =>
            new[] { o?.From, o?.To ?? DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) };

        async Task<JsonNode?> PostAsync(string op, Dictionary<string, object?> opts, CancellationToken ct)
        {
            var json = Json.Serialize(new Dictionary<string, object?> { ["op"] = op, ["opts"] = opts });
            using var resp = await c.SendAsync(() => SynthigyClient.JsonPost(c.Endpoint + "/history", json), ct).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status == 404)
                throw new SynthigyException("History endpoint unavailable: no audit provider configured on the server", "HISTORY_UNAVAILABLE") { Status = 404 };
            if (status < 200 || status >= 300) throw SynthigyException.Http(raw, status, "History op '" + op + "' failed", SynthigyClient.RequestIdOf(resp));
            var result = Json.Parse(raw, "history result")?["result"];
            result?.Parent?.AsObject().Remove("result");
            return result;
        }
    }

    public sealed partial class SynthigyClient
    {
        public HistoryApi History => new HistoryApi(this);

        /// <summary>The whole-replay budget of a watch backfill when the client sets no timeout; the watch must never freeze longer than this.</summary>
        internal static TimeSpan BackfillPageMillis = TimeSpan.FromSeconds(30);

        /// <summary>The history rows of each record after from, asked per record, eight at a time; a failed or stuck read adds nothing. One budget covers the WHOLE replay — when it expires no further batches are asked and whatever landed is returned.</summary>
        internal async Task<List<JsonObject>> BackfillRowsAsync(IReadOnlyList<string> records, string from, int limit, CancellationToken ct)
        {
            var to = DateTime.UtcNow.AddHours(1).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var deadline = DateTime.UtcNow + (timeout ?? BackfillPageMillis);
            var rows = new List<JsonObject>();
            for (var i = 0; i < records.Count; i += 8)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var pages = records.Skip(i).Take(8).Select(async x =>
                {
                    try
                    {
                        return await History.EventsAsync(x, new HistoryOptions { From = from, To = to, Track = "entity", Limit = limit }, ct).ConfigureAwait(false);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        return null;
                    }
                }).ToList();
                await Task.WhenAny(Task.WhenAll(pages), Task.Delay(remaining, ct)).ConfigureAwait(false);
                foreach (var p in pages)
                    if (p.Status == TaskStatus.RanToCompletion && p.Result is JsonArray a) rows.AddRange(a.OfType<JsonObject>());
            }
            return rows;
        }

        /// <summary>Folds attribute-level history rows into one record event per record and op after from, oldest first.</summary>
        internal static List<WatchEvent> FoldHistory(IEnumerable<JsonObject> rows, ICollection<string> records, string from)
        {
            var sorted = rows.Reverse()
                .OrderBy(r => First(r, "ts"), StringComparer.Ordinal)
                .ThenBy(r => r["seq"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0)
                .ToList();
            var byKey = new Dictionary<string, WatchEvent>();
            var folded = new List<WatchEvent>();
            foreach (var r in sorted)
            {
                var xid = First(r, "record-xid", "recordXid");
                var ts = First(r, "ts");
                if (xid == "" || !records.Contains(xid) || string.CompareOrdinal(ts, from) <= 0) continue;
                var op = First(r, "op");
                var type = "record/" + (op == "change" ? "update" : op);
                var key = xid + "::" + type;
                if (!byKey.TryGetValue(key, out var ev))
                {
                    ev = new WatchEvent { Type = type, Record = xid, After = new JsonObject(), FromBackfill = true };
                    byKey[key] = ev;
                    folded.Add(ev);
                }
                ev.Ts = ts;
                ev.Txid = First(r, "txid");
                ev.Actor = First(r, "actor", "actor-xid", "actorXid");
                ev.Request = First(r, "request", "request-id", "requestId");
                ev.Scope = First(r, "scope", "scope-xid", "scopeXid");
                var attr = First(r, "attribute-xid", "attributeXid");
                if (attr != "" && attr != "__delete__") ev.After![attr] = r["value"]?.DeepClone();
            }
            folded = folded.OrderBy(e => e.Ts, StringComparer.Ordinal).ToList();
            foreach (var ev in folded)
                if (ev.Type == "record/delete") ev.After = null;
            return folded;
        }

        static string First(JsonObject r, params string[] keys)
        {
            foreach (var k in keys)
                if (r[k] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            return "";
        }
    }
}
