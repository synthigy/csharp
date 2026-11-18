using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synthigy.Gen
{
    internal sealed class Ir
    {
        [JsonPropertyName("operations")] public List<IrOp> Operations { get; set; } = new List<IrOp>();
    }

    internal sealed class IrOp
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("op")] public string Op { get; set; } = "";
        [JsonPropertyName("entity")] public string Entity { get; set; } = "";
        [JsonPropertyName("namespace")] public string Namespace { get; set; } = "";
        [JsonPropertyName("params")] public List<IrParam> Params { get; set; } = new List<IrParam>();
        [JsonPropertyName("source")] public string Source { get; set; } = "";
        [JsonPropertyName("watch")] public JsonElement? Watch { get; set; }
        [JsonPropertyName("result")] public IrResult Result { get; set; } = new IrResult();
        [JsonPropertyName("batch")] public bool Batch { get; set; }
        [JsonPropertyName("members")] public List<string> Members { get; set; } = new List<string>();
    }

    internal sealed class IrParam
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("array")] public bool Array { get; set; }
        [JsonPropertyName("optional")] public bool Optional { get; set; }
    }

    internal sealed class IrResult
    {
        [JsonPropertyName("kind")] public string Kind { get; set; } = "";
        [JsonPropertyName("fields")] public List<IrField> Fields { get; set; } = new List<IrField>();
    }

    internal sealed class IrField
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("kind")] public string Kind { get; set; } = "";
        [JsonPropertyName("nullable")] public bool? Nullable { get; set; }
        [JsonPropertyName("optional")] public bool Optional { get; set; }
        [JsonPropertyName("cardinality")] public string Cardinality { get; set; } = "";
        [JsonPropertyName("fields")] public List<IrField> Fields { get; set; } = new List<IrField>();
    }

    internal sealed class Schema
    {
        [JsonPropertyName("entities")] public Dictionary<string, SchemaEntity> Entities { get; set; } = new Dictionary<string, SchemaEntity>();
    }

    internal sealed class SchemaEntity
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("skins")] public Dictionary<string, string>? Skins { get; set; }
        [JsonPropertyName("attributes")] public Dictionary<string, SchemaAttr> Attributes { get; set; } = new Dictionary<string, SchemaAttr>();
        [JsonPropertyName("relations")] public Dictionary<string, SchemaRelation> Relations { get; set; } = new Dictionary<string, SchemaRelation>();
    }

    internal sealed class SchemaAttr
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("skins")] public Dictionary<string, string>? Skins { get; set; }
        [JsonPropertyName("read-only")] public bool ReadOnly { get; set; }
    }

    internal sealed class SchemaRelation
    {
        [JsonPropertyName("to")] public string To { get; set; } = "";
        [JsonPropertyName("cardinality")] public string Cardinality { get; set; } = "";
        [JsonPropertyName("skins")] public Dictionary<string, string>? Skins { get; set; }
    }
}
