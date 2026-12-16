using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Synthigy
{
    /// <summary>One raw /data operation for ExecAsync; build it with Ops or by hand.</summary>
    public sealed class Operation : Dictionary<string, object?>
    {
    }

    /// <summary>One .xsql file for Ops.DescribeFiles.</summary>
    public sealed class DescribeFile
    {
        public string Path { get; set; } = "";
        public string Source { get; set; } = "";
    }

    /// <summary>Builders for the /data operations, for batching with ExecAsync.</summary>
    public static class Ops
    {
        public static Operation Search(string entity, Args? args, Selection? sel) => Read("search", entity, args, sel);
        public static Operation Get(string entity, Args? args, Selection? sel) => Read("get", entity, args, sel);
        public static Operation Slice(string entity, Args? args, Selection? sel) => Read("slice", entity, args, sel);
        public static Operation Purge(string entity, Args? args, Selection? sel) => Read("purge", entity, args, sel);
        public static Operation Claim(string entity, Args args, Selection? sel) => Read("claim", entity, args, sel);

        public static Operation Release(string entity, object data) =>
            new Operation { ["op"] = "release", ["entity"] = entity, ["data"] = data };

        /// <summary>A sync of one record or many; the engine answers {count} unless returning.</summary>
        public static Operation Sync(string entity, object data, bool returning = false) => Write("sync", entity, data, returning);

        /// <summary>A stack of one record or many; the engine answers {count} unless returning.</summary>
        public static Operation Stack(string entity, object data, bool returning = false) => Write("stack", entity, data, returning);

        public static Operation Delete(string entity, object data) =>
            new Operation { ["op"] = "delete", ["entity"] = entity, ["data"] = data };

        public static Operation SearchTree(string entity, string on, Args? args, Selection? sel)
        {
            var op = Read("search-tree", entity, args, sel);
            op["on"] = on;
            return op;
        }

        public static Operation GetTree(string entity, string root, string on, Selection? sel) =>
            new Operation { ["op"] = "get-tree", ["entity"] = entity, ["root"] = root, ["on"] = on, ["selections"] = Selection.Normalize(sel) };

        public static Operation SqlTemplate(string template, object? parameters = null) =>
            new Operation { ["op"] = "sql-template", ["template"] = template, ["params"] = parameters ?? new List<object?>() };

        /// <summary>An XSQL read; verb names the op a bare body runs as.</summary>
        public static Operation Query(string xsql, IDictionary<string, object?>? parameters = null, string? verb = null)
        {
            var op = new Operation { ["op"] = "xsql", ["xsql"] = XsqlDocument(xsql, string.IsNullOrEmpty(verb) ? "search" : verb!) };
            if (parameters != null) op["params"] = parameters;
            return op;
        }

        public static Operation DeployedModel() => new Operation { ["op"] = "deployed-model" };
        public static Operation RuntimeModel() => new Operation { ["op"] = "runtime-model" };
        public static Operation Whoami() => new Operation { ["op"] = "whoami" };

        /// <summary>Deploys a modeler export, passed verbatim; the engine decodes it.</summary>
        public static Operation Deploy(string exportContents) => new Operation { ["op"] = "deploy", ["data"] = exportContents };

        /// <summary>Destroys a dataset, every version, table and row.</summary>
        public static Operation Destroy(string datasetXid) =>
            new Operation { ["op"] = "delete", ["entity"] = "dataset", ["data"] = new Dictionary<string, object?> { ["xid"] = datasetXid } };

        /// <summary>Compiles one XSQL program into the codegen IR.</summary>
        public static Operation Describe(string source) => new Operation { ["op"] = "describe", ["source"] = source };

        /// <summary>Compiles several .xsql files into one IR, each parsed on its own.</summary>
        public static Operation DescribeFiles(IEnumerable<DescribeFile> files) =>
            new Operation
            {
                ["op"] = "describe",
                ["sources"] = files.Select(f => new Dictionary<string, object?> { ["path"] = f.Path, ["source"] = f.Source }).ToList(),
            };

        static Operation Read(string op, string entity, Args? args, Selection? sel) =>
            new Operation { ["op"] = op, ["entity"] = entity, ["args"] = args, ["selections"] = Selection.Normalize(sel) };

        static Operation Write(string op, string entity, object data, bool returning) =>
            new Operation { ["op"] = op, ["entity"] = entity, ["data"] = data, ["returning"] = returning };

        internal static string XsqlDocument(string source, string op) =>
            source.TrimStart(' ', '\t', '\r', '\n').StartsWith("@") ? source : "@" + op + " _q\n" + source;
    }

    /// <summary>One entry of a /data response: the data, or the op's error.</summary>
    /// <summary>What a keyed exec decodes with — implemented by TypedOp&lt;T&gt;.</summary>
    public interface ITypedOp
    {
        Operation Operation { get; }

        /// <summary>Decodes one result slot; a failed op decodes to its SynthigyException value.</summary>
        object? Decode(OpResult result);
    }

    /// <summary>A generated op as a value — the wire operation plus how its result slot decodes.</summary>
    public sealed class TypedOp<T> : ITypedOp
    {
        public Operation Operation { get; }

        /// <summary>How the slot decodes: "get", "slice", "raw", or any list-shaped verb.</summary>
        public string Unwrap { get; }

        private TypedOp(Operation operation, string unwrap)
        {
            Operation = operation;
            Unwrap = unwrap;
        }

        /// <summary>A list-shaped read (search, claim, purge, sql-template).</summary>
        public static TypedOp<List<T>> Of(Operation operation) => new(operation, "list");

        /// <summary>A `get` read — decodes to the record or null.</summary>
        public static TypedOp<T> One(Operation operation) => new(operation, "get");

        /// <summary>A `slice` read — decodes to relation → boolean, never null.</summary>
        public static TypedOp<Dictionary<string, bool>> Slice(Operation operation) => new(operation, "slice");

        /// <summary>A raw slot (writes, delete) — the data decodes as-is.</summary>
        public static TypedOp<JsonNode> Raw(Operation operation) => new(operation, "raw");

        public object? Decode(OpResult r)
        {
            if (!r.Ok) return r.Error;
            var d = r.Data;
            return Unwrap switch
            {
                "raw" => d,
                "slice" => d is null ? new Dictionary<string, bool>() : Json.Decode<Dictionary<string, bool>>(d),
                "get" => d is JsonObject ? Json.Decode<T>(d) : default,
                _ => Json.Decode<T>(d) ?? Activator.CreateInstance<T>(),
            };
        }
    }

    public sealed class OpResult
    {
        public bool Ok { get; internal set; }
        public JsonNode? Data { get; internal set; }
        public SynthigyException? Error { get; internal set; }
        public string? RequestId { get; internal set; }

        /// <summary>The data decoded as T; a failed op throws its error.</summary>
        public T? As<T>()
        {
            if (!Ok) throw Error!;
            return Json.Decode<T>(Data);
        }
    }

    /// <summary>What a bulk sync or stack answers: the count, and the records when returning.</summary>
    public sealed class WriteResult
    {
        public int Count { get; internal set; }
        public List<JsonObject> Records { get; internal set; } = new List<JsonObject>();
    }

    /// <summary>One lint result with offsets and 1-based positions.</summary>
    public sealed class Diagnostic
    {
        public string Severity { get; set; } = "";
        public string Message { get; set; } = "";
        public int From { get; set; }
        public int To { get; set; }
        public Pos? Start { get; set; }
        public Pos? End { get; set; }
    }

    /// <summary>The identity a call runs as; Client is null in-process.</summary>
    public sealed class WhoAmI
    {
        public string Xid { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Active { get; set; }
        public bool Superuser { get; set; }
        public List<string> Roles { get; set; } = new List<string>();
        public List<string> Groups { get; set; } = new List<string>();
        public WhoAmIClient? Client { get; set; }
    }

    /// <summary>The token's OAuth client; MayAct means it may act for a session's user.</summary>
    public sealed class WhoAmIClient
    {
        public string Id { get; set; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("may_act")]
        public bool MayAct { get; set; }
    }

    /// <summary>What a deploy answers; Dataset is the xid DestroyAsync takes.</summary>
    public sealed class DeployAck
    {
        public bool Deployed { get; set; }
        public string Version { get; set; } = "";
        public string Dataset { get; set; } = "";
    }
}
