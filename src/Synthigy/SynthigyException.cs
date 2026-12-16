using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Synthigy
{
    /// <summary>A 1-based source position in an XSQL or SQL template source.</summary>
    public sealed class Pos
    {
        [JsonPropertyName("line")] public int Line { get; set; }
        [JsonPropertyName("col")] public int Col { get; set; }
    }

    /// <summary>The error every SDK call throws, transport and server alike.</summary>
    public sealed class SynthigyException : Exception
    {
        public string Code { get; }
        public string Category { get; }
        public bool Retryable { get; internal set; }
        public JsonElement? Details { get; internal set; }
        public string? Hint { get; internal set; }
        public IReadOnlyList<string>? Available { get; internal set; }
        public JsonElement? Path { get; internal set; }
        public string? Entity { get; internal set; }
        public string? Attribute { get; internal set; }
        public string? Relation { get; internal set; }
        public string? Operator { get; internal set; }
        public string? RequestId { get; internal set; }
        public int Status { get; internal set; }
        public int Line { get; internal set; }
        public int Col { get; internal set; }
        public Pos? Start { get; internal set; }
        public Pos? End { get; internal set; }
        public JsonElement? Diagnostics { get; internal set; }

        /// <summary>The rule that refused, for example "relation_data".</summary>
        public string? Rule { get; internal set; }

        /// <summary>The rule's manual section, readable at GET /docs/&lt;doc&gt;.</summary>
        public string? Doc { get; internal set; }

        public SynthigyException(string message, string code) : base(message)
        {
            Code = code;
            var known = ErrorCategories.Codes.TryGetValue(code, out var category);
            Category = known ? category! : "internal";
            Retryable = known && ErrorCategories.Retryable.Contains(Category);
        }

        SynthigyException(string message, string code, Exception inner) : base(message, inner)
        {
            Code = code;
            Category = ErrorCategories.Codes.TryGetValue(code, out var category) ? category : "internal";
        }

        /// <summary>A transport failure: NETWORK_ERROR is retryable only when the request never left (refused, DNS, unreachable).</summary>
        internal static SynthigyException Transport(Exception e)
        {
            var beforeSend = false;
            for (var t = e; t != null; t = t.InnerException)
                if (t is System.Net.Sockets.SocketException se && (se.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused
                        || se.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound || se.SocketErrorCode == System.Net.Sockets.SocketError.TryAgain
                        || se.SocketErrorCode == System.Net.Sockets.SocketError.NoData || se.SocketErrorCode == System.Net.Sockets.SocketError.HostUnreachable
                        || se.SocketErrorCode == System.Net.Sockets.SocketError.NetworkUnreachable || se.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut))
                    beforeSend = true;
            return new SynthigyException(e.Message, "NETWORK_ERROR", e) { Retryable = beforeSend };
        }

        /// <summary>The client's own deadline passed; the request may have run, so it is not retryable.</summary>
        internal static SynthigyException Timeout(Exception e) => new SynthigyException("request timed out", "TIMEOUT", e) { Retryable = false };

        public override string ToString() => $"synthigy: {Message} ({Code})";

        internal static SynthigyException FromServer(ServerError? se, int status, string? requestId)
        {
            se ??= new ServerError { Message = "Unknown error", Code = "INTERNAL_ERROR" };
            var e = new SynthigyException(se.Message ?? "", se.Code ?? "INTERNAL_ERROR")
            {
                Details = se.Details,
                Hint = se.Hint,
                Rule = se.Rule,
                Doc = se.Doc,
                Available = se.Available,
                Path = se.Path,
                Entity = se.Entity,
                Attribute = se.Attribute,
                Relation = se.Relation,
                Operator = se.Operator,
                Line = se.Line,
                Col = se.Col,
                Start = se.Start,
                End = se.End,
                Diagnostics = se.Diagnostics,
                RequestId = requestId,
                Status = status,
            };
            if (se.Retryable.HasValue) e.Retryable = se.Retryable.Value;
            return e;
        }

        internal static SynthigyException Http(string? body, int status, string fallbackMessage, string? requestId = null)
        {
            var se = ServerError.Parse(body);
            if (se != null) return FromServer(se, status, requestId);
            var e = new SynthigyException(fallbackMessage, "HTTP_ERROR") { Status = status, RequestId = requestId };
            if (!string.IsNullOrEmpty(body)) e.Details = JsonSerializer.SerializeToElement(body);
            return e;
        }
    }

    internal sealed class ServerError
    {
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("code")] public string? Code { get; set; }
        [JsonPropertyName("details")] public JsonElement? Details { get; set; }
        [JsonPropertyName("hint")] public string? Hint { get; set; }
        [JsonPropertyName("rule")] public string? Rule { get; set; }
        [JsonPropertyName("doc")] public string? Doc { get; set; }
        [JsonPropertyName("available")] public List<string>? Available { get; set; }
        [JsonPropertyName("path")] public JsonElement? Path { get; set; }
        [JsonPropertyName("entity")] public string? Entity { get; set; }
        [JsonPropertyName("attribute")] public string? Attribute { get; set; }
        [JsonPropertyName("relation")] public string? Relation { get; set; }
        [JsonPropertyName("operator")] public string? Operator { get; set; }
        [JsonPropertyName("line")] public int Line { get; set; }
        [JsonPropertyName("col")] public int Col { get; set; }
        [JsonPropertyName("start")] public Pos? Start { get; set; }
        [JsonPropertyName("end")] public Pos? End { get; set; }
        [JsonPropertyName("diagnostics")] public JsonElement? Diagnostics { get; set; }
        [JsonPropertyName("retryable")] public bool? Retryable { get; set; }

        internal static ServerError? Parse(string? body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            try
            {
                using var doc = JsonDocument.Parse(body!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                if (!doc.RootElement.TryGetProperty("error", out var err) || err.ValueKind != JsonValueKind.Object) return null;
                return err.Deserialize<ServerError>();
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    internal static class ErrorCategories
    {
        internal static readonly HashSet<string> Retryable = new HashSet<string> { "network", "rate_limit", "internal" };

        internal static readonly Dictionary<string, string> Codes = Build();

        static Dictionary<string, string> Build()
        {
            var d = new Dictionary<string, string>();
            void Add(string category, params string[] codes) { foreach (var c in codes) d[c] = category; }
            Add("auth", "UNAUTHORIZED", "CLIENT_NOT_FOUND", "CLIENT_INACTIVE", "PUBLIC_CLIENT_FORBIDDEN",
                "SESSION_NOT_FOUND", "SESSION_INACTIVE", "SESSION_CLIENT_MISMATCH", "RECORD_NOT_READABLE", "USER_TOKEN_FORBIDDEN", "TARGET_FORBIDDEN",
                "USER_NOT_FOUND", "USER_INACTIVE", "PROVISION_FORBIDDEN", "CLAIM_INVALID", "NO_LOGIN_STORE",
                "LOGIN_NONCE_MISMATCH", "LOGIN_EXCHANGE_FAILED", "INVALID_CLIENT", "INVALID_SCOPE", "INVALID_AUDIENCE",
                "NO_TOKEN");
            Add("validation", "NO_ENDPOINT", "IMMUTABLE_VERSION_ALTERED", "ENTITY_NAME_CONFLICT", "FIELD_KEY_CONFLICT",
                "SYSTEM_ENTITY_RLS", "RLS_GUARD_BROKEN", "VERSION_NAME_TAKEN");
            Add("iam", "FORBIDDEN", "FORBIDDEN_OP", "ENTITY_FORBIDDEN", "ENTITY_NOT_READABLE", "RELATION_NOT_READABLE",
                "RELATION_FORBIDDEN", "ATTRIBUTE_FORBIDDEN", "LINKS_DISABLED", "ROW_FORBIDDEN", "CREATE_FORBIDDEN",
                "DELETE_FORBIDDEN", "SLOT_OCCUPIED", "SYSTEM_DATASET_ENGINE_OWNED", "SYSTEM_ENTITY_ALTERED", "ENGINE_OWNED");
            Add("validation", "INVALID_BODY", "NO_OPERATIONS", "UNKNOWN_OP", "UNKNOWN_OPERATOR", "INVALID_JOIN",
                "MISSING_ON", "MISSING_ROOT", "UNKNOWN_TREE_RELATION", "MISSING_RECORDS", "EMPTY_RECORDS",
                "MISSING_ENTITIES", "EMPTY_ENTITIES", "MISSING_RELATIONS", "EMPTY_RELATIONS", "INVALID_RELATION_NAME",
                "INVALID_SUBSCRIPTION", "INVALID_OPERATIONS", "INVALID_INTEREST", "EMPTY_INTEREST", "UNSUPPORTED_TYPE",
                "XSQL_PARSE_ERROR", "TEMPLATE_BAD_CTE", "TEMPLATE_UNBALANCED_PARENS", "TEMPLATE_ERROR",
                "TEMPLATE_PARAM_ERROR", "QUERY_NOT_SELECT", "PARAM_MISSING", "PARAM_TYPE_MISMATCH", "NOT_CONNECTED",
                "XID_REQUIRED", "NAMESPACE_REQUIRED", "DUPLICATE_OPERATION", "BATCH_MEMBER_UNRESOLVED",
                "CLAIM_METHOD_NOT_ALLOWED", "PASSWORD_TOO_WEAK", "RETURN_URL_NOT_REGISTERED", "LOGIN_STATE_UNKNOWN",
                "LOGIN_REQUIRES_CONFIDENTIAL_CLIENT", "NAME_REQUIRED", "INVALID_NAME", "INVALID_ACCESS", "FILE_TOO_LARGE",
                "ZIP_TOO_LARGE", "UNSUPPORTED_MEDIA_TYPE", "RANGE_NOT_SATISFIABLE", "INVALID_PATH", "INVALID_SETTINGS",
                "INVALID_QUERY", "METHOD_NOT_ALLOWED", "INVALID_SLICE", "INVALID_EXPIRES");
            Add("not_found", "UNKNOWN_ENTITY", "UNKNOWN_RELATION", "UNKNOWN_TEMPLATE_RELATION", "HISTORY_UNAVAILABLE",
                "NOT_FOUND", "FILE_NOT_FOUND", "FOLDER_NOT_FOUND", "VERSION_EXPIRED", "LINK_NOT_FOUND",
                "FILES_UNAVAILABLE", "AUDIT_UNAVAILABLE");
            Add("internal", "FILES_MIGRATING", "INTERNAL_ERROR", "OPERATION_ERROR", "HTTP_ERROR");
            Add("conflict", "FK_VIOLATION", "MODEL_BUSY", "UNIQUE_VIOLATION", "CHECK_VIOLATION", "NOT_NULL_VIOLATION",
                "FILE_NAME_TAKEN", "FILE_CHANGED", "FILE_NOT_READY", "FOLDER_NAME_TAKEN", "FOLDER_NOT_EMPTY", "FOLDER_CYCLE");
            Add("validation", "BAD_ARGS_SHAPE", "BAD_DATA_SHAPE", "BAD_OP", "BAD_ORDER_BY_SHAPE", "BAD_REQUEST", "BETWEEN_UPPER_REQUIRED", "CLIENT_REQUIRED", "CURSOR_REQUIRED", "DELETE_BATCH_LIMIT", "DIFF_TIMESTAMPS_REQUIRED", "ERASE_UNSUPPORTED", "INVALID_FILTER", "INVALID_LOG_CONFIG", "INVALID_LOG_CONFIG_ACTION", "INVALID_LOG_FILTER", "INVALID_OPERATION", "INVALID_ORDER", "INVALID_SELECTION", "INVALID_SELECTIONS", "INVALID_TEMPLATE_IDENTIFIER", "INVALID_TIMESTAMP", "INVALID_VALUE", "MISSING_ENTITY", "MISSING_REFS", "NON_UNIQUE_MATCH", "OP_REQUIRED", "PARAM_OPTIONAL_IN_OR", "RECORD_XID_REQUIRED", "SCHEMA_MISSING_CARDINALITY", "TYPE_MISMATCH", "UNIQUE_KEY_REQUIRED");
            Add("not_found", "DOC_NOT_FOUND", "REF_NOT_FOUND", "SCHEMA_UNKNOWN_ATTRIBUTE", "SCHEMA_UNKNOWN_ENTITY", "SCHEMA_UNKNOWN_RELATION", "UNKNOWN_ATTRIBUTE", "UNKNOWN_ROLE");
            Add("conflict", "CONSTRAINT_VIOLATION", "DEPENDENT_OBJECTS", "GUARD_VIOLATION", "HOOK_REFUSED", "LOCKED", "SCHEMA_CONFLICT");
            Add("internal", "DB_UNAVAILABLE");
            Add("rate_limit", "TIMEOUT", "SERVER_BUSY");
            Add("network", "NETWORK_ERROR");
            Add("validation", "UNKNOWN_GRANTEE");
            return d;
        }
    }
}
