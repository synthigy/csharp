using System;
using System.Net.Http;

namespace Synthigy
{
    /// <summary>How a client reaches and authenticates to the engine; empty fields fall back to the environment.</summary>
    public sealed class ClientOptions
    {
        /// <summary>The engine's base URL; defaults to SYNTHIGY_ENDPOINT.</summary>
        public string? Endpoint { get; set; }

        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        public string? Scope { get; set; }

        /// <summary>The audience every token is minted for; leave it empty for the platform audience.</summary>
        public string? Audience { get; set; }

        /// <summary>A static bearer token; an empty string means an intentional anonymous client.</summary>
        public string? Token { get; set; }

        /// <summary>The default response key case: "snake" (server default), "kebab" or "camel".</summary>
        public string? KeyFormat { get; set; }

        /// <summary>A deadline for each non-streaming request.</summary>
        public TimeSpan? Timeout { get; set; }

        /// <summary>The HTTP client to use; its own Timeout must be infinite for watches.</summary>
        public HttpClient? HttpClient { get; set; }

        /// <summary>Keeps the event stream open between watches, for long-lived services.</summary>
        public bool KeepAlive { get; set; }

        /// <summary>Holds in-flight browser logins for LoginStartAsync and LoginCompleteAsync.</summary>
        public ILoginStore? LoginStore { get; set; }
    }

    /// <summary>Per-call settings; options that don't apply to a call are ignored.</summary>
    public sealed class CallOptions
    {
        /// <summary>The session id whose user the call runs as.</summary>
        public string? ActingSession { get; set; }

        public string? KeyFormat { get; set; }

        /// <summary>The audience for TokenAsync.</summary>
        public string? Audience { get; set; }

        /// <summary>Makes sync and stack answer the written records instead of {count}.</summary>
        public bool Returning { get; set; }

        /// <summary>Keyed exec: throw the first failed slot instead of returning it as a value.</summary>
        public bool ThrowOnError { get; set; }

        /// <summary>The verb a bare XSQL body runs as: "search" (default), "get", "slice", "purge" or "claim".</summary>
        public string? WireOp { get; set; }

        /// <summary>The root entity of an XSQL query, which a live query needs to know.</summary>
        public string? Entity { get; set; }

        /// <summary>Live queries: the entity operations that re-run the query; default insert.</summary>
        public System.Collections.Generic.IList<string>? EntityOps { get; set; }

        /// <summary>Tree reads answer the flat rows instead of composing them.</summary>
        public bool Raw { get; set; }

        public string ChildrenKey { get; set; } = "_children";

        /// <summary>The root entity for schema-aware lint checks.</summary>
        public string? LintEntity { get; set; }

        public string? LintOp { get; set; }

        /// <summary>A copy with the wire verb, and the root entity when given, set; generated code calls this.</summary>
        public static CallOptions For(CallOptions? options, string wireOp, string? entity = null)
        {
            var copy = options == null ? new CallOptions() : (CallOptions)options.MemberwiseClone();
            copy.WireOp = wireOp;
            if (entity != null) copy.Entity = entity;
            return copy;
        }
    }
}

namespace Synthigy
{
    /// <summary>Settings for Watch.</summary>
    public sealed class WatchOptions
    {
        /// <summary>After a reconnect, replays the watched records' events missed meanwhile from history, before connection/resumed.</summary>
        public bool Backfill { get; set; }

        public int BackfillLimit { get; set; } = 1000;
    }
}
