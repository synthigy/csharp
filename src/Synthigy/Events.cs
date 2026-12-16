using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Synthigy
{
    /// <summary>A change notification from /data/events; Raw is the whole envelope.</summary>
    public sealed class Event
    {
        public string Type { get; internal set; } = "";
        public string RecordXid { get; internal set; } = "";
        public JsonObject? Before { get; internal set; }
        public JsonObject? After { get; internal set; }

        /// <summary>A relation event's [subscribed xid, other xid].</summary>
        public List<string> Data { get; internal set; } = new List<string>();

        /// <summary>The operations an "entity/touched" poke folded; empty when the engine names none.</summary>
        public List<string> Operations { get; internal set; } = new List<string>();

        public string Actor { get; internal set; } = "";
        public string Txid { get; internal set; } = "";
        public string Request { get; internal set; } = "";
        public string Scope { get; internal set; } = "";
        public JsonNode? Tenant { get; internal set; }
        public string Ts { get; internal set; } = "";
        public JsonObject Raw { get; internal set; } = new JsonObject();

        /// <summary>The event stream's id, on an "sse/open" or "sse/close" event.</summary>
        public string Stream { get; internal set; } = "";

        internal string SseEvent = "";
        internal string SseId = "";

        internal static Event? Parse(string payload)
        {
            JsonObject? raw;
            try { raw = JsonNode.Parse(payload) as JsonObject; }
            catch (Exception) { return null; }
            if (raw == null) return null;
            return new Event
            {
                Type = Str(raw, "type"),
                RecordXid = Str(raw, "record-xid"),
                Before = raw["before"]?.DeepClone() as JsonObject,
                After = raw["after"]?.DeepClone() as JsonObject,
                Data = raw["data"] is JsonArray d ? d.Select(x => (x as JsonValue)?.TryGetValue<string>(out var s) == true ? s : "").ToList() : new List<string>(),
                Operations = raw["operations"] is JsonArray ops ? ops.Select(x => (x as JsonValue)?.TryGetValue<string>(out var s) == true ? s : "").Where(s => s != "").ToList() : new List<string>(),
                Actor = Str(raw, "actor"),
                Txid = Str(raw, "txid"),
                Request = Str(raw, "request"),
                Scope = Str(raw, "scope"),
                Tenant = raw["tenant"]?.DeepClone(),
                Ts = Str(raw, "ts"),
                Raw = raw,
            };
        }

        internal static string Str(JsonObject? o, string key) =>
            o != null && o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    }

    /// <summary>A shaped live event; sentinels (subscription/rejected, connection/resumed, schema/changed) carry only Type, and rejections Reason and Error.</summary>
    public sealed class WatchEvent
    {
        public string Type { get; internal set; } = "";
        public string Record { get; internal set; } = "";
        public string Ts { get; internal set; } = "";
        public string Txid { get; internal set; } = "";
        public string Actor { get; internal set; } = "";
        public string Request { get; internal set; } = "";
        public string Scope { get; internal set; } = "";
        public JsonNode? Tenant { get; internal set; }
        public JsonObject? Before { get; internal set; }
        public JsonObject? After { get; internal set; }
        public List<string>? Changed { get; internal set; }
        public List<string> Data { get; internal set; } = new List<string>();
        public string Entity { get; internal set; } = "";
        public string Relation { get; internal set; } = "";
        public string Reason { get; internal set; } = "";

        /// <summary>The session id on session/ended and records/unreadable sentinels.</summary>
        public string Sid { get; internal set; } = "";

        /// <summary>The engine's code on session/ended and records/unreadable sentinels.</summary>
        public string Code { get; internal set; } = "";

        /// <summary>The watched records the engine refused, on records/unreadable.</summary>
        public List<string> Records { get; internal set; } = new List<string>();

        /// <summary>What the refused call threw, a SynthigyException for an engine refusal.</summary>
        public Exception? Error { get; internal set; }

        public JsonObject? Raw { get; internal set; }

        /// <summary>True for a record event replayed from history after a reconnect.</summary>
        public bool FromBackfill { get; internal set; }

        /// <summary>On connection/resumed, how many live events the hold dropped past its cap.</summary>
        public int HeldDropped { get; internal set; }

        internal WatchEvent With(Action<WatchEvent> change)
        {
            var copy = (WatchEvent)MemberwiseClone();
            change(copy);
            return copy;
        }

        internal static WatchEvent Rejected(Exception e) =>
            new WatchEvent { Type = "subscription/rejected", Reason = e.Message, Error = e };

        internal static WatchEvent Shape(Event env)
        {
            var slash = env.Type.IndexOf('/');
            var track = env.Type.Substring(0, slash);
            var op = env.Type.Substring(slash + 1);
            if (env.Type == "entity/touched") return new WatchEvent { Type = env.Type, Entity = Event.Str(env.Raw, "entity"), Ts = env.Ts, Raw = env.Raw };
            if (env.Type == "relation/touched") return new WatchEvent { Type = env.Type, Relation = Event.Str(env.Raw, "relation"), Ts = env.Ts, Raw = env.Raw };
            var ev = new WatchEvent
            {
                Type = env.Type, Ts = env.Ts, Txid = env.Txid, Actor = env.Actor, Request = env.Request,
                Tenant = env.Tenant, Scope = env.Scope, Raw = env.Raw,
            };
            if (track == "record")
            {
                ev.Record = env.RecordXid;
                ev.Before = env.Before;
                ev.After = env.After;
                ev.Changed = ChangedKeys(env.Before, env.After, op);
            }
            else if (track == "relation")
            {
                ev.Data = env.Data;
            }
            return ev;
        }

        static List<string>? ChangedKeys(JsonObject? before, JsonObject? after, string op)
        {
            if (op == "insert") return after?.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (op == "delete") return before?.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (before == null || after == null) return null;
            return after.Where(kv => !JsonNode.DeepEquals(before[kv.Key], kv.Value)).Select(kv => kv.Key)
                .OrderBy(k => k, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>The records a subscription covers, optionally narrowed to some operations.</summary>
    internal sealed class Descriptor
    {
        public IReadOnlyCollection<string> Records { get; }
        public IReadOnlyCollection<string>? Operations { get; }
        public string? ActingSession { get; }

        public Descriptor(IEnumerable<string> records, IEnumerable<string>? operations = null, string? actingSession = null)
        {
            ActingSession = string.IsNullOrEmpty(actingSession) ? null : actingSession;
            Records = new SortedSet<string>(records, StringComparer.Ordinal);
            if (Records.Count == 0) throw new SynthigyException("records must be a non-empty array of xid strings", "EMPTY_RECORDS");
            Operations = operations == null ? null : new SortedSet<string>(operations, StringComparer.Ordinal);
        }

        internal string Key => Json.Serialize(new Dictionary<string, object?> { ["records"] = Records, ["operations"] = Operations, ["acting_sid"] = ActingSession });
    }

    /// <summary>What a watch wants: record xids, entity names, relation names ("Entity.label") or relation xids, optionally narrowed by op.</summary>
    public sealed class WatchInterest
    {
        public IReadOnlyList<string> Records { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Entities { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Relations { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> RelationXids { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> Ops { get; set; } = Array.Empty<string>();
        public IReadOnlyList<string> EntityOps { get; set; } = Array.Empty<string>();

        /// <summary>The session whose user's records Records names; the engine refuses the whole set with RECORD_NOT_READABLE when one is not readable.</summary>
        public string? ActingSession { get; set; }

        static readonly System.Text.RegularExpressions.Regex NameSeparators = new System.Text.RegularExpressions.Regex(@"[\s_\-.$\[\]{}#]+");
        static readonly System.Text.RegularExpressions.Regex RelationName = new System.Text.RegularExpressions.Regex(@"^(.*?)\s*(?:->|\.|\s-\s|-)\s*(.+)$");

        /// <summary>An entity name in the engine's form: lowercase, separators as underscores.</summary>
        internal static string EntityKey(string name) => NameSeparators.Replace(name, "_").ToLowerInvariant();

        /// <summary>"Entity.label" or "Entity -> label" in the engine's "entity.label" form.</summary>
        internal static string RelationKey(string name)
        {
            var m = RelationName.Match(name.Trim());
            if (!m.Success || m.Groups[1].Value == "") return name;
            return EntityKey(m.Groups[1].Value) + "." + EntityKey(m.Groups[2].Value);
        }

        internal WatchInterest Normalized()
        {
            var n = new WatchInterest
            {
                Records = Records.Distinct().ToList(),
                Entities = Entities.Select(EntityKey).Distinct().ToList(),
                Relations = Relations.Select(RelationKey).Distinct().ToList(),
                RelationXids = RelationXids.Distinct().ToList(),
                Ops = Ops.Distinct().ToList(),
                EntityOps = EntityOps.Distinct().ToList(),
                ActingSession = string.IsNullOrEmpty(ActingSession) ? null : ActingSession,
            };
            if (n.Records.Count == 0 && n.Entities.Count == 0 && n.Relations.Count == 0 && n.RelationXids.Count == 0 && n.ActingSession == null)
                throw new SynthigyException("watch requires at least one of: Records, Entities, Relations, RelationXids", "EMPTY_INTEREST");
            return n;
        }

        bool PokeOpMatch(List<string> got) =>
            EntityOps.Count == 0 || got.Count == 0
            || got.Any(g => EntityOps.Any(w => w == g || (w == "change" && (g == "insert" || g == "update"))));

        internal bool Matches(Event env)
        {
            switch (env.Type)
            {
                case "record/insert":
                case "record/update":
                case "record/delete":
                    return Has(Records, env.RecordXid) && OpMatch(env.Type);
                case "relation/link":
                case "relation/unlink":
                    return env.Data.Count >= 2 && Has(Records, env.Data[0]) && OpMatch(env.Type);
                case "entity/touched":
                    return Has(Entities, Event.Str(env.Raw, "entity")) && PokeOpMatch(env.Operations);
                case "relation/touched":
                    return Has(Relations, Event.Str(env.Raw, "relation"));
                default:
                    return false;
            }
        }

        internal bool OpMatch(string type) => Ops.Count == 0 || Ops.Contains(type.Substring(type.IndexOf('/') + 1));

        static bool Has(IReadOnlyList<string> list, string v) => v != "" && list.Contains(v);
    }
}
