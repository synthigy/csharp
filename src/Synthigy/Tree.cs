using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace Synthigy
{
    /// <summary>Composes flat tree-read rows into nested trees.</summary>
    public static class Tree
    {
        /// <summary>The tree rooted at rootId (the first row when empty), or null when the root is missing.</summary>
        public static JsonObject? Compose(IReadOnlyList<JsonObject> records, string on, string? rootId = null, string childrenKey = "_children")
        {
            if (records.Count == 0 || string.IsNullOrEmpty(on)) return null;
            Index(records, on, out var byId, out var kids);
            var root = string.IsNullOrEmpty(rootId) ? RecordId(records[0]) : rootId!;
            return byId.ContainsKey(root) ? Subtree(byId, kids, childrenKey, root, new HashSet<string>()) : null;
        }

        /// <summary>One tree per row whose parent is not in the set.</summary>
        public static List<JsonObject> ComposeForest(IReadOnlyList<JsonObject> records, string on, string childrenKey = "_children")
        {
            var out_ = new List<JsonObject>();
            if (records.Count == 0 || string.IsNullOrEmpty(on)) return out_;
            Index(records, on, out var byId, out var kids);
            foreach (var r in records)
            {
                var id = RecordId(r);
                if (id == "") continue;
                var pid = ParentId(r, on);
                if (pid == "" || pid == id || !byId.ContainsKey(pid))
                {
                    var t = Subtree(byId, kids, childrenKey, id, new HashSet<string>());
                    if (t != null) out_.Add(t);
                }
            }
            return out_;
        }

        static void Index(IReadOnlyList<JsonObject> records, string on, out Dictionary<string, JsonObject> byId, out Dictionary<string, List<string>> kids)
        {
            byId = new Dictionary<string, JsonObject>();
            kids = new Dictionary<string, List<string>>();
            foreach (var r in records)
            {
                var id = RecordId(r);
                if (id == "") continue;
                byId[id] = r;
                var pid = ParentId(r, on);
                if (pid != "" && pid != id)
                {
                    if (!kids.TryGetValue(pid, out var list)) kids[pid] = list = new List<string>();
                    list.Add(id);
                }
            }
        }

        static JsonObject? Subtree(Dictionary<string, JsonObject> byId, Dictionary<string, List<string>> kids, string childrenKey, string id, HashSet<string> visited)
        {
            if (!visited.Add(id)) return null;
            var out_ = (JsonObject)byId[id].DeepClone();
            var children = new JsonArray();
            if (kids.TryGetValue(id, out var ids))
                foreach (var cid in ids)
                {
                    var sub = Subtree(byId, kids, childrenKey, cid, visited);
                    if (sub != null) children.Add(sub);
                }
            out_[childrenKey] = children;
            visited.Remove(id);
            return out_;
        }

        static string RecordId(JsonObject? r)
        {
            if (r == null) return "";
            foreach (var k in new[] { "xid", "euuid", "_eid" })
                if (r.TryGetPropertyValue(k, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) && s != "")
                    return s;
            return "";
        }

        static string ParentId(JsonObject r, string on)
        {
            foreach (var k in new[] { on, on.Replace("-", "_"), on.Replace("_", "-") })
            {
                if (!r.TryGetPropertyValue(k, out var v)) continue;
                if (v is JsonObject o) return RecordId(o);
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) return s;
                return "";
            }
            return "";
        }
    }
}
