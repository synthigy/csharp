using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    public sealed partial class SynthigyClient
    {
        readonly object muxLock = new object();
        WatchMultiplexer? mux;

        internal WatchMultiplexer Multiplexer()
        {
            lock (muxLock) return mux ??= new WatchMultiplexer(this, keepAlive);
        }

        void CloseMultiplexer()
        {
            WatchMultiplexer? m;
            lock (muxLock) { m = mux; mux = null; }
            m?.Close();
        }

        /// <summary>A live subscription fused onto the client's one event stream; dispose it to stop.</summary>
        public WatchHandle Watch(WatchInterest interest, WatchOptions? options = null)
        {
            var w = new WatchHandle(Multiplexer(), interest.Normalized(), options);
            w.Mux.Register(w);
            return w;
        }

        /// <summary>A stream of schema/changed events, one per model deploy.</summary>
        public SchemaWatch WatchSchema()
        {
            var m = Multiplexer();
            var sw = new SchemaWatch(m);
            m.Register(sw);
            return sw;
        }
    }

    internal sealed class WatchMultiplexer
    {
        readonly SynthigyClient client;
        internal readonly SchemaResolver Resolver;
        readonly object gate = new object();
        readonly HashSet<WatchHandle> watches = new HashSet<WatchHandle>();
        readonly HashSet<SchemaWatch> schemaWatches = new HashSet<SchemaWatch>();
        readonly SemaphoreSlim flushSignal = new SemaphoreSlim(0, 1);
        bool keepAlive;
        bool sseEverOpened;
        string? lastUnion;
        string? streamId;
        CancellationTokenSource? running;

        internal WatchMultiplexer(SynthigyClient client, bool keepAlive)
        {
            this.client = client;
            this.keepAlive = keepAlive;
            Resolver = new SchemaResolver(client);
            _ = Resolver.EnsureLoadedAsync(CancellationToken.None);
            if (keepAlive) EnsureSse();
        }

        internal string? StreamId
        {
            get { lock (gate) return streamId; }
        }

        internal void Register(WatchHandle w)
        {
            bool opened;
            lock (gate)
            {
                watches.Add(w);
                opened = sseEverOpened;
            }
            EnsureSse();
            if (opened) ScheduleFlush();
        }

        internal void Unregister(WatchHandle w)
        {
            lock (gate)
                if (!watches.Remove(w)) return;
            if (!CloseIfIdle()) ScheduleFlush();
        }

        internal void Register(SchemaWatch sw)
        {
            lock (gate) schemaWatches.Add(sw);
            EnsureSse();
        }

        internal void Unregister(SchemaWatch sw)
        {
            lock (gate) schemaWatches.Remove(sw);
        }

        internal void Close()
        {
            List<WatchHandle> open;
            lock (gate)
            {
                keepAlive = false;
                open = watches.ToList();
            }
            foreach (var w in open) w.Dispose();
            CloseSse();
        }

        void EnsureSse()
        {
            CancellationTokenSource cts;
            lock (gate)
            {
                if (running != null) return;
                running = cts = new CancellationTokenSource();
            }
            _ = Task.Run(() => FlushLoopAsync(cts.Token));
            _ = Task.Run(() => SseLoopAsync(cts.Token));
        }

        internal bool CloseIfIdle() => CloseSse(idleOnly: true);

        bool CloseSse(bool idleOnly = false)
        {
            CancellationTokenSource? cts;
            lock (gate)
            {
                if (idleOnly && (keepAlive || watches.Count > 0)) return false;
                cts = running;
                running = null;
                lastUnion = null;
                streamId = null;
                sseEverOpened = false;
            }
            cts?.Cancel();
            return true;
        }

        internal void SessionEnded(string stream)
        {
            lock (gate)
                if (streamId == stream)
                {
                    streamId = null;
                    lastUnion = null;
                }
        }

        internal void ScheduleFlush()
        {
            try { flushSignal.Release(); } catch (SemaphoreFullException) { }
        }

        async Task FlushLoopAsync(CancellationToken ct)
        {
            try
            {
                while (true)
                {
                    await flushSignal.WaitAsync(ct).ConfigureAwait(false);
                    await FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        async Task FlushAsync(CancellationToken ct)
        {
            List<WatchHandle> current;
            lock (gate) current = watches.ToList();
            var covered = true;
            try
            {
                var interests = current.Select(w => w.Interest).ToList();
                var recordInterests = interests.Where(i => i.Records.Count > 0).ToList();
                var ops = recordInterests.Any(i => i.Ops.Count == 0)
                    ? new List<string>()
                    : recordInterests.SelectMany(i => i.Ops).Distinct().OrderBy(o => o, StringComparer.Ordinal).ToList();
                var union = new WatchInterest
                {
                    Records = interests.SelectMany(i => i.Records).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
                    Entities = interests.SelectMany(i => i.Entities).Distinct().ToList(),
                    Relations = interests.SelectMany(i => i.Relations).Distinct().ToList(),
                    Ops = ops,
                };
                var sig = Json.Serialize(new object[] { union.Records, union.Entities.OrderBy(x => x, StringComparer.Ordinal), union.Relations.OrderBy(x => x, StringComparer.Ordinal), union.Ops });
                string? stream;
                lock (gate)
                {
                    stream = streamId;
                    if (stream == null)
                    {
                        covered = false;
                        return;
                    }
                    if (sig == lastUnion) return;
                }
                try
                {
                    await client.SetUnionAsync(union, wantSchema: true, stream, ct).ConfigureAwait(false);
                    lock (gate)
                        if (streamId == stream) lastUnion = sig;
                        else covered = false;
                }
                catch (SynthigyException e) when (e.Code == "STREAM_NOT_FOUND")
                {
                    covered = false;
                    lock (gate)
                        if (streamId == stream) streamId = null;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    FanOut(WatchEvent.Rejected(e));
                }
            }
            finally
            {
                if (covered)
                    foreach (var w in current) w.MarkSubscribed();
            }
        }

        async Task SseLoopAsync(CancellationToken ct)
        {
            var first = true;
            try
            {
                await foreach (var ev in client.ListenAsync(ct).ConfigureAwait(false))
                {
                    lock (gate)
                        if (!Owns(ct)) break;
                    if (ev.Type == "sse/open")
                    {
                        lock (gate)
                        {
                            if (!Owns(ct)) break;
                            sseEverOpened = true;
                            lastUnion = null;
                            streamId = ev.Stream;
                        }
                        if (!first) FanOut(new WatchEvent { Type = "connection/resumed" });
                        first = false;
                        ScheduleFlush();
                    }
                    else if (ev.Type == "sse/close") SessionEnded(ev.Stream);
                    else if (ev.Type == "runtime-model" || ev.SseEvent == "runtime-model")
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await Resolver.RefreshAsync(ct).ConfigureAwait(false);
                                FanOutSchema(new WatchEvent { Type = "schema/changed" });
                            }
                            catch (Exception)
                            {
                            }
                        });
                    }
                    else if (ev.Type.Contains("/"))
                    {
                        var shaped = WatchEvent.Shape(ev);
                        List<WatchHandle> current;
                        lock (gate) current = watches.ToList();
                        foreach (var w in current)
                            if (w.Interest.Matches(ev)) w.PushEvent(shaped);
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                CancellationTokenSource? mine = null;
                List<WatchHandle> waiting;
                lock (gate)
                {
                    if (Owns(ct))
                    {
                        mine = running;
                        running = null;
                        lastUnion = null;
                        streamId = null;
                        sseEverOpened = false;
                    }
                    waiting = watches.ToList();
                }
                if (mine == null) return;
                FanOut(WatchEvent.Rejected(e));
                foreach (var w in waiting) w.MarkSubscribed();
                mine.Cancel();
            }
        }

        bool Owns(CancellationToken ct) => running != null && running.Token == ct;

        void FanOut(WatchEvent sentinel)
        {
            List<WatchHandle> current;
            lock (gate) current = watches.ToList();
            foreach (var w in current) w.PushSentinel(sentinel);
        }

        internal async Task<List<WatchEvent>> BackfillAsync(IReadOnlyList<string> records, string from, int limit, CancellationToken ct)
        {
            var rows = await client.BackfillRowsAsync(records, from, limit, ct).ConfigureAwait(false);
            var events = SynthigyClient.FoldHistory(rows, new HashSet<string>(records, StringComparer.Ordinal), from);
            foreach (var ev in events)
                if (ev.After != null)
                {
                    var named = new JsonObject();
                    foreach (var kv in ev.After) named[Resolver.AttributeName(kv.Key)] = kv.Value?.DeepClone();
                    ev.After = named;
                }
            return events;
        }

        void FanOutSchema(WatchEvent ev)
        {
            List<SchemaWatch> current;
            lock (gate) current = schemaWatches.ToList();
            foreach (var sw in current) sw.Push(ev);
        }
    }

    /// <summary>A live subscription; every Events() call gets its own full copy of the stream.</summary>
    public sealed class WatchHandle : IDisposable
    {
        internal readonly WatchMultiplexer Mux;
        readonly object gate = new object();
        readonly HashSet<CoalesceBuffer> sinks = new HashSet<CoalesceBuffer>();
        readonly TaskCompletionSource<bool> subscribed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly CancellationTokenSource life = new CancellationTokenSource();
        readonly int backfillLimit;
        readonly bool backfill;
        CoalesceBuffer? first;
        WatchInterest interest;
        bool closed;
        string? lastTs;
        List<(WatchEvent Ev, bool Sentinel)>? held;

        internal WatchHandle(WatchMultiplexer mux, WatchInterest interest, WatchOptions? options = null)
        {
            Mux = mux;
            this.interest = interest;
            backfill = options?.Backfill == true;
            backfillLimit = options?.BackfillLimit ?? 1000;
            first = new CoalesceBuffer("coalesce", 100);
            sinks.Add(first);
        }

        /// <summary>Completes once the engine holds a subscription covering this watch, or the attempt failed.</summary>
        public Task Subscribed => subscribed.Task;

        internal void MarkSubscribed() => subscribed.TrySetResult(true);

        public WatchInterest Interest
        {
            get { lock (gate) return interest; }
        }

        /// <summary>The events, coalesced per record; ends when the watch is disposed.</summary>
        public IAsyncEnumerable<WatchEvent> Events(CancellationToken ct = default)
        {
            CoalesceBuffer buf;
            lock (gate)
            {
                if (first != null)
                {
                    buf = first;
                    first = null;
                }
                else
                {
                    buf = new CoalesceBuffer("coalesce", 100);
                    if (closed) buf.Close();
                    else sinks.Add(buf);
                }
            }
            return buf.ReadAllAsync(ct);
        }

        /// <summary>Widens the record interest.</summary>
        public void Add(params string[] xids) => Change(i => i.Records = i.Records.Union(xids).OrderBy(x => x, StringComparer.Ordinal).ToList());

        /// <summary>Narrows the record interest.</summary>
        public void Remove(params string[] xids) => Change(i => i.Records = i.Records.Except(xids).OrderBy(x => x, StringComparer.Ordinal).ToList());

        public void SetInterest(WatchInterest next)
        {
            var n = next.Normalized();
            lock (gate)
            {
                if (closed) return;
                interest = n;
            }
            Mux.ScheduleFlush();
        }

        void Change(Action<WatchInterest> change)
        {
            lock (gate)
            {
                if (closed) return;
                var copy = new WatchInterest
                {
                    Records = interest.Records, Entities = interest.Entities, Relations = interest.Relations,
                    RelationXids = interest.RelationXids, Ops = interest.Ops,
                };
                change(copy);
                interest = copy;
            }
            Mux.ScheduleFlush();
        }

        internal void PushEvent(WatchEvent ev)
        {
            lock (gate) DeliverEvent(ev);
        }

        internal void PushSentinel(WatchEvent sentinel)
        {
            lock (gate) DeliverSentinel(sentinel);
        }

        void DeliverEvent(WatchEvent ev)
        {
            if (closed) return;
            if (held != null && !ev.FromBackfill)
            {
                held.Add((ev, false));
                return;
            }
            if (ev.Ts != "" && (lastTs == null || string.CompareOrdinal(ev.Ts, lastTs) > 0)) lastTs = ev.Ts;
            foreach (var b in sinks) b.Push(ev);
        }

        void DeliverSentinel(WatchEvent sentinel)
        {
            if (closed) return;
            if (held != null)
            {
                held.Add((sentinel, true));
                return;
            }
            if (sentinel.Type == "connection/resumed" && backfill && lastTs != null && interest.Records.Count > 0)
            {
                held = new List<(WatchEvent, bool)>();
                var from = lastTs;
                var records = interest.Records;
                _ = Task.Run(() => ReplayGapAsync(sentinel, from, records));
                return;
            }
            foreach (var b in sinks) b.Push(sentinel);
        }

        async Task ReplayGapAsync(WatchEvent sentinel, string from, IReadOnlyList<string> records)
        {
            List<WatchEvent> missed;
            try
            {
                missed = await Mux.BackfillAsync(records, from, backfillLimit, life.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                missed = new List<WatchEvent>();
            }
            lock (gate)
            {
                foreach (var ev in missed)
                    if (interest.OpMatch(ev.Type)) DeliverEvent(ev);
                var pending = held ?? new List<(WatchEvent, bool)>();
                held = null;
                if (closed) return;
                foreach (var b in sinks) b.Push(sentinel);
                foreach (var (ev, isSentinel) in pending)
                    if (isSentinel) DeliverSentinel(ev);
                    else DeliverEvent(ev);
            }
        }

        public void Dispose()
        {
            List<CoalesceBuffer> current;
            lock (gate)
            {
                if (closed) return;
                closed = true;
                current = sinks.ToList();
            }
            life.Cancel();
            MarkSubscribed();
            foreach (var b in current) b.Close();
            Mux.Unregister(this);
        }
    }

    /// <summary>A stream of schema/changed events.</summary>
    public sealed class SchemaWatch : IDisposable
    {
        readonly WatchMultiplexer mux;
        readonly CoalesceBuffer buf = new CoalesceBuffer("lossless", 32);
        int closed;

        internal SchemaWatch(WatchMultiplexer mux) => this.mux = mux;

        public IAsyncEnumerable<WatchEvent> Events(CancellationToken ct = default) => buf.ReadAllAsync(ct);

        internal void Push(WatchEvent ev) => buf.Push(ev);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref closed, 1) == 1) return;
            buf.Close();
            mux.Unregister(this);
        }
    }

    /// <summary>The schema's xid maps: attribute xid to name, entity name to xid, an entity's relation xids.</summary>
    internal sealed class SchemaResolver
    {
        readonly SynthigyClient client;
        readonly object gate = new object();
        Dictionary<string, string> attrXidToName = new Dictionary<string, string>();
        Dictionary<string, string> nameToXid = new Dictionary<string, string>();
        Dictionary<string, List<string>> relationsByEntity = new Dictionary<string, List<string>>();
        bool loaded;

        internal SchemaResolver(SynthigyClient client) => this.client = client;

        internal async Task EnsureLoadedAsync(CancellationToken ct)
        {
            lock (gate) if (loaded) return;
            try { await RefreshAsync(ct).ConfigureAwait(false); } catch (Exception) { }
        }

        internal async Task RefreshAsync(CancellationToken ct)
        {
            var schema = await client.SchemaAsync(null, ct).ConfigureAwait(false);
            var attrs = new Dictionary<string, string>();
            var names = new Dictionary<string, string>();
            var rels = new Dictionary<string, List<string>>();
            if (schema["entities"] is JsonObject entities)
                foreach (var kv in entities)
                {
                    if (kv.Value is not JsonObject entity) continue;
                    var xid = Event.Str(entity, "xid");
                    if (xid != "") names[kv.Key] = xid;
                    if (entity["xids"] is not JsonObject xids) continue;
                    if (xids["attributes"] is JsonObject ax)
                        foreach (var a in ax)
                            if (a.Value is JsonValue v && v.TryGetValue<string>(out var s) && s != "") attrs[s] = a.Key;
                    if (xids["relations"] is JsonObject rx && xid != "")
                        rels[xid] = rx.Select(r => (r.Value as JsonValue)?.TryGetValue<string>(out var s) == true ? s : "")
                            .Where(s => s != "").Distinct().OrderBy(s => s, StringComparer.Ordinal).ToList();
                }
            lock (gate)
            {
                attrXidToName = attrs;
                nameToXid = names;
                relationsByEntity = rels;
                loaded = true;
            }
        }

        internal string AttributeName(string xid)
        {
            lock (gate) return attrXidToName.TryGetValue(xid, out var n) ? n : xid;
        }

        internal List<string> RelationsOf(string entityName)
        {
            lock (gate)
                return nameToXid.TryGetValue(Kebab(entityName), out var x) && relationsByEntity.TryGetValue(x, out var r) ? r.ToList() : new List<string>();
        }

        internal static string Kebab(string s)
        {
            var sb = new System.Text.StringBuilder();
            var prevLowerOrDigit = false;
            foreach (var ch in s)
            {
                if (ch >= 'A' && ch <= 'Z')
                {
                    if (prevLowerOrDigit) sb.Append('-');
                    sb.Append((char)(ch - 'A' + 'a'));
                    prevLowerOrDigit = false;
                }
                else if (ch == ' ' || ch == '_' || ch == '-')
                {
                    sb.Append('-');
                    prevLowerOrDigit = false;
                }
                else
                {
                    sb.Append(ch);
                    prevLowerOrDigit = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9');
                }
            }
            var r2 = sb.ToString();
            while (r2.Contains("--")) r2 = r2.Replace("--", "-");
            return r2.Trim('-');
        }
    }
}
