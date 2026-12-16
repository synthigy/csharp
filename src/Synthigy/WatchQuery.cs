using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Synthigy
{
    public sealed partial class SynthigyClient
    {
        internal static TimeSpan RefreshCoalesce = TimeSpan.FromMilliseconds(50);

        /// <summary>A live search result: query/added, query/changed and query/removed events as the rows change.</summary>
        public Task<QueryWatch> WatchQueryAsync(string entity, Args? args = null, Selection? selection = null, CallOptions? options = null, CancellationToken ct = default) =>
            QueryWatch.OpenAsync(this, entity, t => SearchAsync(entity, args, selection, options, t), options?.ActingSession, options?.EntityOps, ct);

        /// <summary>A live XSQL result; CallOptions.Entity names the root entity.</summary>
        public Task<QueryWatch> WatchQueryXsqlAsync(string xsql, IDictionary<string, object?>? parameters = null, CallOptions? options = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(options?.Entity))
                throw new SynthigyException("WatchQueryXsqlAsync requires CallOptions.Entity (the root entity)", "INVALID_INTEREST");
            return QueryWatch.OpenAsync(this, options!.Entity!, t => QueryRecordsAsync(xsql, parameters, options, t), options!.ActingSession, options.EntityOps, ct);
        }

        /// <summary>A live SQL template result, re-run when the named entities (or the given records) change.</summary>
        public async Task<SqlTemplateWatch> WatchSqlTemplateAsync(string template, object? parameters, IEnumerable<string> entities, IEnumerable<string>? records = null, CallOptions? options = null, CancellationToken ct = default)
        {
            var names = entities.ToList();
            if (names.Count == 0)
                throw new SynthigyException("WatchSqlTemplateAsync requires entities: the entity names the SQL reads from", "INVALID_INTEREST");
            var value = await SqlTemplateAsync(template, parameters, options, ct).ConfigureAwait(false);
            var w = Watch(new WatchInterest { Entities = names, Records = records?.ToList() ?? new List<string>(), ActingSession = options?.ActingSession });
            var stw = new SqlTemplateWatch(w, value, t => SqlTemplateAsync(template, parameters, options, t));
            try
            {
                await w.Subscribed.WaitAsyncCompat(ct).ConfigureAwait(false);
            }
            catch
            {
                stw.Dispose();
                throw;
            }
            await stw.RefreshAsync(null).ConfigureAwait(false);
            stw.Start();
            return stw;
        }
    }

    /// <summary>The shared refresh loop of the live query watches: triggers debounce, then the query re-runs.</summary>
    public abstract class LiveWatch : IDisposable
    {
        internal readonly WatchHandle Handle;
        internal readonly CoalesceBuffer Buffer = new CoalesceBuffer("lossless", int.MaxValue);
        internal readonly CancellationTokenSource Life = new CancellationTokenSource();
        readonly Channel<WatchEvent> trigger = Channel.CreateBounded<WatchEvent>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        int disposed;
        volatile bool ended;
        static readonly WatchEvent Refetch = new WatchEvent();

        internal LiveWatch(WatchHandle handle) => Handle = handle;

        /// <summary>True once the query was disposed or its watch ended; a closed query never reads again.</summary>
        public bool IsClosed => ended || Volatile.Read(ref disposed) == 1;

        internal void Schedule() => trigger.Writer.TryWrite(Refetch);

        void End()
        {
            ended = true;
            Life.Cancel();
            Handle.Dispose();
            Buffer.CloseAfterDrain();
        }

        /// <summary>The change events and sentinels; ends when the watch is disposed.</summary>
        public IAsyncEnumerable<WatchEvent> Events(CancellationToken ct = default) => Buffer.ReadAllAsync(ct);

        internal void Start()
        {
            _ = Task.Run(DrainAsync);
            _ = Task.Run(RefreshLoopAsync);
        }

        internal abstract Task RefreshAsync(WatchEvent? trigger);

        async Task DrainAsync()
        {
            try
            {
                await foreach (var ev in Handle.Events(Life.Token).ConfigureAwait(false))
                {
                    if (ev.Type.StartsWith("record/") || ev.Type.StartsWith("relation/") || ev.Type.StartsWith("entity/"))
                        trigger.Writer.TryWrite(ev);
                    else
                    {
                        Buffer.Push(ev);
                        if (ev.Type == "connection/resumed" || ev.Type == "records/unreadable") trigger.Writer.TryWrite(ev);
                        if (ev.Type == "session/ended") break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            End();
        }

        async Task RefreshLoopAsync()
        {
            var ct = Life.Token;
            try
            {
                while (await trigger.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    if (!trigger.Reader.TryRead(out var ev)) continue;
                    var until = DateTime.UtcNow + SynthigyClient.RefreshCoalesce;
                    while (true)
                    {
                        var left = until - DateTime.UtcNow;
                        if (left <= TimeSpan.Zero) break;
                        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        wait.CancelAfter(left);
                        try
                        {
                            if (await trigger.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false) && trigger.Reader.TryRead(out var later)) ev = later;
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            break;
                        }
                    }
                    await RefreshAsync(ev == Refetch ? null : ev).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        internal static WatchEvent Provenance(WatchEvent ev, WatchEvent? trigger)
        {
            if (trigger == null) return ev;
            ev.Ts = trigger.Ts;
            ev.Txid = trigger.Txid;
            ev.Actor = trigger.Actor;
            ev.Request = trigger.Request;
            return ev;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 1) return;
            Life.Cancel();
            Handle.Dispose();
            Buffer.Close();
        }
    }

    /// <summary>A live result set for a search or XSQL query.</summary>
    public sealed class QueryWatch : LiveWatch
    {
        readonly Func<CancellationToken, Task<List<JsonObject>>> run;
        readonly List<string> relationXids;
        readonly object gate = new object();
        Dictionary<string, JsonObject> records = new Dictionary<string, JsonObject>();

        QueryWatch(WatchHandle handle, Func<CancellationToken, Task<List<JsonObject>>> run, List<string> relationXids, List<JsonObject> initial) : base(handle)
        {
            this.run = run;
            this.relationXids = relationXids;
            Initial = initial;
            records = Index(initial);
        }

        /// <summary>The rows of the first snapshot.</summary>
        public IReadOnlyList<JsonObject> Initial { get; }

        /// <summary>The live rows now.</summary>
        public List<JsonObject> List()
        {
            lock (gate) return records.Values.ToList();
        }

        public List<T> List<T>() => Json.Decode<List<T>>(new JsonArray(List().Select(r => (JsonNode)r.DeepClone()).ToArray())) ?? new List<T>();

        public List<T> InitialAs<T>() => Json.Decode<List<T>>(new JsonArray(Initial.Select(r => (JsonNode)r.DeepClone()).ToArray())) ?? new List<T>();

        internal static async Task<QueryWatch> OpenAsync(SynthigyClient client, string entity, Func<CancellationToken, Task<List<JsonObject>>> run, string? actingSession, IList<string>? entityOps, CancellationToken ct)
        {
            var mux = client.Multiplexer();
            await mux.Resolver.EnsureLoadedAsync(ct).ConfigureAwait(false);
            var relXids = mux.Resolver.RelationsOf(entity);
            var rows = await run(ct).ConfigureAwait(false);
            var interest = new WatchInterest
            {
                Records = AllXids(rows),
                RelationXids = relXids,
                Entities = actingSession == null ? new List<string> { entity } : new List<string>(),
                EntityOps = actingSession != null ? new List<string>()
                    : entityOps is { Count: > 0 } ? entityOps.ToList() : new List<string> { "insert" },
                ActingSession = actingSession,
            };
            var qw = new QueryWatch(client.Watch(interest), run, relXids, rows);
            try
            {
                await qw.Handle.Subscribed.WaitAsyncCompat(ct).ConfigureAwait(false);
            }
            catch
            {
                qw.Dispose();
                throw;
            }
            await qw.RefreshAsync(null).ConfigureAwait(false);
            qw.Start();
            return qw;
        }

        internal override async Task RefreshAsync(WatchEvent? trigger)
        {
            List<JsonObject> rows;
            try
            {
                rows = await run(Life.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Buffer.Push(WatchEvent.Rejected(e));
                return;
            }
            var next = Index(rows);
            Dictionary<string, JsonObject> prev;
            lock (gate)
            {
                prev = records;
                records = next;
            }
            foreach (var kv in next)
            {
                if (!prev.TryGetValue(kv.Key, out var before))
                    Buffer.Push(Provenance(new WatchEvent { Type = "query/added", Record = kv.Key, After = kv.Value }, trigger));
                else if (!JsonNode.DeepEquals(before, kv.Value))
                {
                    var keys = before.Select(p => p.Key).Union(kv.Value.Select(p => p.Key))
                        .Where(k => !JsonNode.DeepEquals(before[k], kv.Value[k])).ToList();
                    var b = new JsonObject();
                    var a = new JsonObject();
                    foreach (var k in keys)
                    {
                        b[k] = before[k]?.DeepClone();
                        a[k] = kv.Value[k]?.DeepClone();
                    }
                    Buffer.Push(Provenance(new WatchEvent { Type = "query/changed", Record = kv.Key, Before = b, After = a, Changed = keys }, trigger));
                }
            }
            foreach (var id in prev.Keys.Where(id => !next.ContainsKey(id)))
                Buffer.Push(Provenance(new WatchEvent { Type = "query/removed", Record = id }, trigger));
            var nextRecords = AllXids(rows);
            var grew = !new HashSet<string>(Handle.Interest.Records).IsSupersetOf(nextRecords);
            Handle.SetInterestInternal(new WatchInterest { Records = nextRecords, RelationXids = relationXids, Entities = Handle.Interest.Entities, EntityOps = Handle.Interest.EntityOps, ActingSession = Handle.Interest.ActingSession },
                grew ? Schedule : null);
        }

        static Dictionary<string, JsonObject> Index(List<JsonObject> rows)
        {
            var d = new Dictionary<string, JsonObject>();
            foreach (var r in rows)
            {
                var id = Event.Str(r, "xid");
                if (id == "") id = Event.Str(r, "euuid");
                if (id != "") d[id] = r;
            }
            return d;
        }

        internal static List<string> AllXids(IEnumerable<JsonObject> rows)
        {
            var set = new SortedSet<string>(StringComparer.Ordinal);
            void Visit(JsonNode? n)
            {
                if (n is JsonObject o)
                {
                    if (o["xid"] is JsonValue v && v.TryGetValue<string>(out var s)) set.Add(s);
                    foreach (var kv in o) if (kv.Key != "xid") Visit(kv.Value);
                }
                else if (n is JsonArray a)
                {
                    foreach (var e in a) Visit(e);
                }
            }
            foreach (var r in rows) Visit(r);
            return set.ToList();
        }
    }

    /// <summary>A live SQL template result; result/changed fires when the rows change.</summary>
    public sealed class SqlTemplateWatch : LiveWatch
    {
        readonly Func<CancellationToken, Task<List<JsonObject>>> run;
        readonly object gate = new object();
        List<JsonObject> value;

        internal SqlTemplateWatch(WatchHandle handle, List<JsonObject> value, Func<CancellationToken, Task<List<JsonObject>>> run) : base(handle)
        {
            this.value = value;
            this.run = run;
        }

        public List<JsonObject> Value()
        {
            lock (gate) return value.ToList();
        }

        public List<T> Value<T>() => Json.Decode<List<T>>(new JsonArray(Value().Select(r => (JsonNode)r.DeepClone()).ToArray())) ?? new List<T>();

        public JsonObject? First() => Value().FirstOrDefault();

        public T? First<T>() => Value<T>().FirstOrDefault();

        internal override async Task RefreshAsync(WatchEvent? trigger)
        {
            List<JsonObject> after;
            try
            {
                after = await run(Life.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                Buffer.Push(WatchEvent.Rejected(e));
                return;
            }
            List<JsonObject> before;
            lock (gate)
            {
                before = value;
                value = after;
            }
            var b = new JsonArray(before.Select(r => (JsonNode)r.DeepClone()).ToArray());
            var a = new JsonArray(after.Select(r => (JsonNode)r.DeepClone()).ToArray());
            if (!JsonNode.DeepEquals(b, a))
                Buffer.Push(Provenance(new WatchEvent { Type = "result/changed", Raw = new JsonObject { ["before"] = b, ["after"] = a } }, trigger));
        }
    }

    internal static class TaskCompat
    {
        internal static async Task WaitAsyncCompat(this Task task, CancellationToken ct)
        {
            if (task.IsCompleted || !ct.CanBeCanceled)
            {
                await task.ConfigureAwait(false);
                return;
            }
            var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => cancelled.TrySetCanceled(ct)))
                await (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false)).ConfigureAwait(false);
        }
    }
}
