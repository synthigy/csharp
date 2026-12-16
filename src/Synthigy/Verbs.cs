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
        public async Task<List<JsonObject>> SearchAsync(string entity, Args? args = null, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            Records((await ExecOneAsync(Ops.Search(entity, args, selection), options, ct).ConfigureAwait(false)).Data);

        public async Task<List<T>> SearchAsync<T>(string entity, Args? args = null, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            List<T>((await ExecOneAsync(Ops.Search(entity, args, selection), options, ct).ConfigureAwait(false)).Data);

        /// <summary>One record by unique-key args (no implicit _eq), or null.</summary>
        public async Task<JsonObject?> GetAsync(string entity, Args args, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Get(entity, args, selection), options, ct).ConfigureAwait(false)).Data as JsonObject;

        public async Task<T?> GetAsync<T>(string entity, Args args, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            Json.Decode<T>((await ExecOneAsync(Ops.Get(entity, args, selection), options, ct).ConfigureAwait(false)).Data);

        /// <summary>Upserts one record, replacing its relations; answers {count} unless Returning.</summary>
        public async Task<JsonObject?> SyncAsync(string entity, object data, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Sync(entity, data, options?.Returning == true), options, ct).ConfigureAwait(false)).Data as JsonObject;

        /// <summary>Upserts one record, adding relations without removing any; answers {count} unless Returning.</summary>
        public async Task<JsonObject?> StackAsync(string entity, object data, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Stack(entity, data, options?.Returning == true), options, ct).ConfigureAwait(false)).Data as JsonObject;

        /// <summary>Syncs many records of one entity in one operation.</summary>
        public Task<WriteResult> SyncManyAsync(string entity, IEnumerable<object> records, CallOptions? options = null, CancellationToken ct = default) =>
            WriteManyAsync(Ops.Sync(entity, records.ToList(), options?.Returning == true), options, ct);

        public Task<WriteResult> StackManyAsync(string entity, IEnumerable<object> records, CallOptions? options = null, CancellationToken ct = default) =>
            WriteManyAsync(Ops.Stack(entity, records.ToList(), options?.Returning == true), options, ct);

        async Task<WriteResult> WriteManyAsync(Operation op, CallOptions? options, CancellationToken ct)
        {
            var r = await ExecOneAsync(op, options, ct).ConfigureAwait(false);
            if (options?.Returning == true)
            {
                var recs = Records(r.Data);
                return new WriteResult { Count = recs.Count, Records = recs };
            }
            var count = (r.Data?["count"] as JsonValue)?.TryGetValue<int>(out var n) == true ? n : 0;
            return new WriteResult { Count = count };
        }

        /// <summary>Removes the selected relations; answers relation name to success.</summary>
        public async Task<Dictionary<string, bool>> SliceAsync(string entity, Args? args, Selection selection, CallOptions? options = null, CancellationToken ct = default) =>
            Json.Decode<Dictionary<string, bool>>((await ExecOneAsync(Ops.Slice(entity, args, selection), options, ct).ConfigureAwait(false)).Data)
            ?? new Dictionary<string, bool>();

        public async Task<bool> DeleteAsync(string entity, object data, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Delete(entity, data), options, ct).ConfigureAwait(false)).Data is JsonValue v && v.TryGetValue<bool>(out var b) && b;

        /// <summary>Hard-deletes matching records and answers what was purged.</summary>
        public async Task<JsonNode?> PurgeAsync(string entity, Args? args = null, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Purge(entity, args, selection), options, ct).ConfigureAwait(false)).Data;

        /// <summary>Locks up to args["_limit"] free matching records to the caller; records it already holds match too and get a new lease.</summary>
        public async Task<List<JsonObject>> ClaimAsync(string entity, Args args, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            Records((await ExecOneAsync(Ops.Claim(entity, args, selection), options, ct).ConfigureAwait(false)).Data);

        public async Task<List<T>> ClaimAsync<T>(string entity, Args args, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            List<T>((await ExecOneAsync(Ops.Claim(entity, args, selection), options, ct).ConfigureAwait(false)).Data);

        /// <summary>Extends the lease on held records; a record missing from the answer is no longer held.</summary>
        public async Task<List<JsonObject>> RenewAsync(string entity, IReadOnlyCollection<string> xids, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            xids.Count == 0
                ? new List<JsonObject>()
                : await ClaimAsync(entity, new Args { ["xid"] = Filter.In(xids.ToArray<object?>()), ["_limit"] = xids.Count }, selection ?? Selection.Fields("xid"), options, ct).ConfigureAwait(false);

        /// <summary>Clears the caller's locks on records named by xids or a unique-key map; answers how many were released.</summary>
        public async Task<int> ReleaseAsync(string entity, object data, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Release(entity, data), options, ct).ConfigureAwait(false)).Data is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;

        /// <summary>Runs an ERD-aware SQL template with positional or named params.</summary>
        public async Task<List<JsonObject>> SqlTemplateAsync(string template, object? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            Records((await ExecOneAsync(Ops.SqlTemplate(template, parameters), options, ct).ConfigureAwait(false)).Data);

        public async Task<List<T>> SqlTemplateAsync<T>(string template, object? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            List<T>((await ExecOneAsync(Ops.SqlTemplate(template, parameters), options, ct).ConfigureAwait(false)).Data);

        /// <summary>Runs an XSQL query and answers the raw payload: an array for search, an object for get.</summary>
        public async Task<JsonNode?> QueryAsync(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.Query(xsql, parameters, options?.WireOp), options, ct).ConfigureAwait(false)).Data;

        public async Task<List<T>> QueryAsync<T>(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            List<T>(await QueryAsync(xsql, parameters, options, ct).ConfigureAwait(false));

        /// <summary>Runs an XSQL get (WireOp "get") and decodes the one record, or default.</summary>
        public async Task<T?> QueryOneAsync<T>(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            Json.Decode<T>(await QueryAsync(xsql, parameters, options, ct).ConfigureAwait(false));

        public async Task<List<JsonObject>> QueryRecordsAsync(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            Records(await QueryAsync(xsql, parameters, options, ct).ConfigureAwait(false));

        public async Task<JsonObject?> QueryRecordAsync(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default) =>
            await QueryAsync(xsql, parameters, options, ct).ConfigureAwait(false) as JsonObject;

        /// <summary>Matching records with their ancestors over `on`, composed into a forest unless Raw.</summary>
        public async Task<List<JsonObject>> SearchTreeAsync(string entity, string on, Args? args, Selection selection, CallOptions? options = null, CancellationToken ct = default)
        {
            var flat = Records((await ExecOneAsync(Ops.SearchTree(entity, on, args, selection), options, ct).ConfigureAwait(false)).Data);
            return options?.Raw == true ? flat : Tree.ComposeForest(flat, on, options?.ChildrenKey ?? "_children");
        }

        /// <summary>The root and its descendants over `on`, composed into one tree.</summary>
        public async Task<JsonObject?> GetTreeAsync(string entity, string root, string on, Selection selection, CallOptions? options = null, CancellationToken ct = default) =>
            Tree.Compose(await GetTreeFlatAsync(entity, root, on, selection, options, ct).ConfigureAwait(false), on, root, options?.ChildrenKey ?? "_children");

        public async Task<List<JsonObject>> GetTreeFlatAsync(string entity, string root, string on, Selection selection, CallOptions? options = null, CancellationToken ct = default) =>
            Records((await ExecOneAsync(Ops.GetTree(entity, root, on, selection), options, ct).ConfigureAwait(false)).Data);

        /// <summary>The model schema the caller may see, limited to the named entities when given.</summary>
        public async Task<JsonObject> SchemaAsync(IEnumerable<string>? entities = null, CancellationToken ct = default)
        {
            var url = endpoint + "/schema";
            var names = entities?.ToList();
            if (names != null && names.Count > 0) url += "?entities=" + Uri.EscapeDataString(string.Join(",", names));
            var raw = await RequestJsonAsync(() => new HttpRequestMessage(HttpMethod.Get, url), "Request", ct).ConfigureAwait(false);
            return Json.Parse(raw, "schema") as JsonObject ?? new JsonObject();
        }

        /// <summary>Checks an XSQL source against the schema the caller may see.</summary>
        public async Task<List<Diagnostic>> LintAsync(string source, CallOptions? options = null, CancellationToken ct = default)
        {
            var body = new Dictionary<string, object?> { ["source"] = source };
            if (Pick(options?.LintEntity) is string e) body["entity"] = e;
            if (Pick(options?.LintOp) is string op) body["op"] = op;
            var json = Json.Serialize(body);
            var raw = await RequestJsonAsync(() => JsonPost(endpoint + "/lint", json), "Lint request", ct).ConfigureAwait(false);
            return Json.Decode<List<Diagnostic>>(Json.Parse(raw, "lint result")?["diagnostics"]) ?? new List<Diagnostic>();
        }

        /// <summary>The wire operation the engine would run for an XSQL source; nothing runs.</summary>
        public async Task<JsonObject> CompileAsync(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default)
        {
            var json = Json.Serialize(new Dictionary<string, object?> { ["operations"] = new[] { Ops.Query(xsql, parameters, options?.WireOp) } });
            var raw = await RequestJsonAsync(() => JsonPost(endpoint + "/compile", json), "Compile request", ct).ConfigureAwait(false);
            if (Json.Parse(raw, "compile result")?["results"] is not JsonArray results || results.Count == 0)
                throw new SynthigyException("compile returned no results", "INTERNAL_ERROR");
            var r = results[0] as JsonObject;
            if ((r?["ok"] as JsonValue)?.TryGetValue<bool>(out var ok) != true || !ok)
                throw SynthigyException.FromServer(Json.Decode<ServerError>(r?["error"]), 200, null);
            var operation = r!["operation"] as JsonObject ?? new JsonObject();
            r.Remove("operation");
            return operation;
        }

        public async Task<JsonNode?> DeployedModelAsync(CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.DeployedModel(), options, ct).ConfigureAwait(false)).Data;

        /// <summary>The deployed model with identity, audit and reference attributes added.</summary>
        public async Task<JsonNode?> RuntimeModelAsync(CallOptions? options = null, CancellationToken ct = default) =>
            (await ExecOneAsync(Ops.RuntimeModel(), options, ct).ConfigureAwait(false)).Data;

        /// <summary>Who a call runs as; pass ActingSession to ask about a session's user.</summary>
        public async Task<WhoAmI> WhoamiAsync(CallOptions? options = null, CancellationToken ct = default) =>
            Json.Decode<WhoAmI>((await ExecOneAsync(Ops.Whoami(), options, ct).ConfigureAwait(false)).Data) ?? new WhoAmI();

        /// <summary>Deploys a dataset version from a modeler export, passed verbatim.</summary>
        public async Task<DeployAck> DeployAsync(string exportContents, CallOptions? options = null, CancellationToken ct = default) =>
            Json.Decode<DeployAck>((await ExecOneAsync(Ops.Deploy(exportContents), options, ct).ConfigureAwait(false)).Data) ?? new DeployAck();

        /// <summary>Destroys a dataset, every version, table and row.</summary>
        public async Task<bool> DestroyAsync(string datasetXid, CallOptions? options = null, CancellationToken ct = default)
        {
            await ExecOneAsync(Ops.Destroy(datasetXid), options, ct).ConfigureAwait(false);
            return true;
        }

        static List<JsonObject> Records(JsonNode? data)
        {
            if (data is JsonObject one) return new List<JsonObject> { (JsonObject)one.DeepClone() };
            if (data is not JsonArray arr) return new List<JsonObject>();
            var items = arr.OfType<JsonObject>().ToList();
            arr.Clear();
            return items;
        }

        static List<T> List<T>(JsonNode? data) => Json.Decode<List<T>>(data) ?? new List<T>();
    }
}
