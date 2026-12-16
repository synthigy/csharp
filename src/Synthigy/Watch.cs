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
        readonly List<Action> afterFlush = new List<Action>();
        CancellationTokenSource? post;
        bool modelBusy, modelPending, modelDirty, modelRefreshing;

        static readonly HashSet<string> RefusedNameCodes = new HashSet<string>
        {
            "UNKNOWN_ENTITY", "ENTITY_NOT_READABLE", "UNKNOWN_RELATION", "RELATION_NOT_READABLE", "INVALID_RELATION_NAME",
        };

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

        /// <summary>Flushes, then runs settled once that flush has posted (or failed).</summary>
        internal void ScheduleFlushThen(Action settled)
        {
            lock (gate) afterFlush.Add(settled);
            ScheduleFlush();
        }

        internal bool Registered(WatchHandle w)
        {
            lock (gate) return watches.Contains(w);
        }

        bool Current(string stream)
        {
            lock (gate) return streamId == stream;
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
            List<Action> settled;
            lock (gate)
            {
                settled = afterFlush.ToList();
                afterFlush.Clear();
            }
            try
            {
                await FlushUnionAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                foreach (var a in settled) a();
            }
        }

        async Task FlushUnionAsync(CancellationToken ct)
        {
            List<WatchHandle> current;
            lock (gate) current = watches.ToList();
            var covered = true;
            try
            {
                var interests = current.Select(w => w.Interest).ToList();
                var groups = interests.Where(i => i.Records.Count > 0)
                    .GroupBy(i => i.ActingSession ?? "")
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => new Descriptor(
                        g.SelectMany(i => i.Records),
                        g.Any(i => i.Ops.Count == 0) ? null : g.SelectMany(i => i.Ops),
                        g.Key))
                    .ToList();
                var union = new WatchInterest
                {
                    Entities = interests.SelectMany(i => i.Entities).Distinct().ToList(),
                    Relations = interests.SelectMany(i => i.Relations).Distinct().ToList(),
                };
                union.EntityOps = interests.Any(i => i.Entities.Count > 0 && i.EntityOps.Count == 0)
                    ? Array.Empty<string>()
                    : interests.SelectMany(i => i.EntityOps).Distinct().ToList();
                var sig = Json.Serialize(new object[] { groups.Select(g => g.Key).ToList(), union.Entities.OrderBy(x => x, StringComparer.Ordinal), union.EntityOps.OrderBy(x => x, StringComparer.Ordinal), union.Relations.OrderBy(x => x, StringComparer.Ordinal) });
                string? stream;
                using var sent = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (gate)
                {
                    stream = streamId;
                    if (stream == null)
                    {
                        covered = false;
                        return;
                    }
                    if (sig == lastUnion) return;
                    post = sent;
                }
                try
                {
                    var res = await client.SetUnionAsync(union, groups, wantSchema: true, stream, sent.Token).ConfigureAwait(false);
                    bool live;
                    lock (gate)
                    {
                        live = streamId == stream;
                        if (live) lastUnion = sig;
                        else covered = false;
                    }
                    if (live) ApplySessions(res);
                }
                catch (SynthigyException e) when (e.Code == "STREAM_NOT_FOUND")
                {
                    covered = false;
                    lock (gate)
                        if (streamId == stream) streamId = null;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    covered = false;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    if (Current(stream)) RejectUnion(e, e as SynthigyException);
                    else covered = false;
                }
                finally
                {
                    lock (gate) if (post == sent) post = null;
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
                        bool modelGap;
                        lock (gate)
                        {
                            if (!Owns(ct)) break;
                            if (post != null && streamId != ev.Stream) post.Cancel();
                            sseEverOpened = true;
                            lastUnion = null;
                            streamId = ev.Stream;
                            modelGap = modelBusy || modelPending;
                            modelBusy = false;
                        }
                        if (first)
                        {
                            first = false;
                            ScheduleFlush();
                            continue;
                        }
                        List<WatchHandle> resuming;
                        lock (gate) resuming = watches.ToList();
                        foreach (var w in resuming) w.BeginResume();
                        var stream = ev.Stream;
                        ScheduleFlushThen(() =>
                        {
                            if (Current(stream))
                                foreach (var w in resuming)
                                    if (Registered(w)) w.PushSentinel(new WatchEvent { Type = "connection/resumed" });
                            if (modelGap) ModelChanged();
                        });
                    }
                    else if (ev.Type == "sse/close") SessionEnded(ev.Stream);
                    else if (ev.Type == "session/ended") EndSession(Event.Str(ev.Raw, "sid"), "SESSION_ENDED");
                    else if (ev.Type == "runtime-model" || ev.SseEvent == "runtime-model")
                        ModelNotice(Event.Str(ev.Raw, "action"));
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
                foreach (var w in waiting) w.AbandonResume();
                FanOut(WatchEvent.Rejected(e));
                foreach (var w in waiting) w.MarkSubscribed();
                mine.Cancel();
            }
        }

        /// <summary>Announces schema/changed once per deploy: the engine brackets one with busy and idle and may send several deploy notices inside.</summary>
        internal void ModelNotice(string action)
        {
            var changed = false;
            lock (gate)
            {
                if (action == "busy") modelBusy = true;
                else if (action == "deploy")
                {
                    modelPending = true;
                    changed = !modelBusy;
                }
                else if (action == "idle")
                {
                    modelBusy = false;
                    changed = modelPending;
                }
            }
            if (changed) ModelChanged();
        }

        /// <summary>Refreshes the schema until no deploy is left unseen, then tells every watch.</summary>
        internal void ModelChanged()
        {
            lock (gate)
            {
                modelPending = false;
                modelDirty = true;
                if (modelRefreshing) return;
                modelRefreshing = true;
            }
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    lock (gate)
                    {
                        if (!modelDirty)
                        {
                            modelRefreshing = false;
                            break;
                        }
                        modelDirty = false;
                    }
                    try { await Resolver.RefreshAsync(CancellationToken.None).ConfigureAwait(false); }
                    catch (Exception) { }
                }
                FanOut(new WatchEvent { Type = "schema/changed" });
                FanOutSchema(new WatchEvent { Type = "schema/changed" });
            });
        }

        /// <summary>Rejects and ends only the watches a refusal names, else tells every watch.</summary>
        internal void RejectUnion(Exception err, SynthigyException? se)
        {
            List<WatchHandle> all;
            lock (gate) all = watches.ToList();
            var faulty = se != null && RefusedNameCodes.Contains(se.Code)
                ? all.Where(w => NamesRefused(w.Interest, se)).ToList()
                : new List<WatchHandle>();
            foreach (var w in faulty.Count > 0 ? faulty : all) w.PushSentinel(WatchEvent.Rejected(err));
            foreach (var w in faulty) w.End(true);
        }

        internal static bool NamesRefused(WatchInterest i, SynthigyException e)
        {
            var entity = e.Entity ?? "";
            var relation = e.Relation ?? "";
            if (relation == "" && entity != "" && i.Entities.Contains(entity)) return true;
            foreach (var r in i.Relations)
            {
                if (r != "" && r == relation) return true;
                var dot = r.IndexOf('.');
                var re = dot < 0 ? r : r.Substring(0, dot);
                var label = dot < 0 ? "" : r.Substring(dot + 1);
                if (re == entity && (relation == "" || label == relation)) return true;
            }
            return false;
        }

        internal void EndSession(string sid, string code)
        {
            List<WatchHandle> current;
            lock (gate) current = watches.ToList();
            foreach (var w in current)
            {
                if (w.Interest.ActingSession != sid) continue;
                w.End(true, new WatchEvent { Type = "session/ended", Sid = sid, Code = code });
            }
        }

        internal void ApplySessions(JsonObject res)
        {
            if (res["sessions"] is not JsonObject sessions) return;
            foreach (var kv in sessions.ToList())
            {
                var sid = kv.Key;
                if (kv.Value is not JsonObject v) continue;
                var code = Event.Str(v, "code");
                if (v["records"] is not JsonArray arr) { EndSession(sid, code); continue; }
                var gone = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in arr) gone.Add(r?.GetValue<string>() ?? "");
                List<WatchHandle> current;
                lock (gate) current = watches.ToList();
                foreach (var w in current)
                {
                    if (w.Interest.ActingSession != sid) continue;
                    var lost = w.DropRecords(gone);
                    if (lost.Count == 0) continue;
                    w.PushSentinel(new WatchEvent { Type = "records/unreadable", Sid = sid, Code = code, Records = lost });
                }
            }
        }

        bool Owns(CancellationToken ct) => running != null && running.Token == ct;

        void FanOut(WatchEvent sentinel)
        {
            List<WatchHandle> current;
            lock (gate) current = watches.ToList();
            foreach (var w in current) w.PushSentinel(sentinel);
        }

        internal async Task<(List<WatchEvent> Events, HashSet<string> Replayed)> BackfillAsync(IReadOnlyList<string> records, string from, int limit, CancellationToken ct)
        {
            var rows = await client.BackfillRowsAsync(records, from, limit, ct).ConfigureAwait(false);
            var replayed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in rows)
            {
                var xid = Event.Str(r, "record-xid") is var k && k != "" ? k : Event.Str(r, "recordXid");
                if (Event.Str(r, "txid") is var t && t != "") replayed.Add(xid + "::t:" + t);
                if (Event.Str(r, "ts") is var s && s != "") replayed.Add(xid + "::s:" + s);
            }
            var events = SynthigyClient.FoldHistory(rows, new HashSet<string>(records, StringComparer.Ordinal), from);
            foreach (var ev in events)
                if (ev.After != null)
                {
                    var named = new JsonObject();
                    foreach (var kv in ev.After) named[Resolver.AttributeName(kv.Key)] = kv.Value?.DeepClone();
                    ev.After = named;
                }
            return (events, replayed);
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
        /// <summary>How many events a slow replay may hold before the oldest are dropped; sentinels stay.</summary>
        internal static int HeldLimit = 1000;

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
        int heldDropped;
        bool resuming;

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
        [Obsolete("interest mutation is deprecated and will be removed in 0.8 — set the full interest at creation")]
        public void Add(params string[] xids) => Change(i => i.Records = i.Records.Union(xids).OrderBy(x => x, StringComparer.Ordinal).ToList());

        /// <summary>Narrows the record interest.</summary>
        [Obsolete("interest mutation is deprecated and will be removed in 0.8 — set the full interest at creation")]
        public void Remove(params string[] xids) => Change(i => i.Records = i.Records.Except(xids).OrderBy(x => x, StringComparer.Ordinal).ToList());

        [Obsolete("interest mutation is deprecated and will be removed in 0.8 — set the full interest at creation")]
        public void SetInterest(WatchInterest next) => SetInterestInternal(next);

        /// <summary>The internal replacement path — row tracking, no deprecation.</summary>
        internal void SetInterestInternal(WatchInterest next, Action? settled = null)
        {
            var n = next.Normalized();
            lock (gate)
            {
                if (closed) return;
                interest = n;
            }
            if (settled == null) Mux.ScheduleFlush();
            else Mux.ScheduleFlushThen(settled);
        }

        static readonly WatchEvent ResumeMark = new WatchEvent { Type = "connection/resuming" };

        /// <summary>Holds events from a reconnect until connection/resumed, which comes once the subscription is posted again.</summary>
        internal void BeginResume()
        {
            lock (gate)
            {
                if (closed || (held != null && resuming)) return;
                if (held != null) { held.Add((ResumeMark, true)); return; }
                resuming = true;
                held = new List<(WatchEvent, bool)>();
                heldDropped = 0;
            }
        }

        /// <summary>Releases a resume hold that no connection/resumed will end, as after a fatal stream error.</summary>
        internal void AbandonResume()
        {
            lock (gate)
            {
                if (!resuming) return;
                resuming = false;
                var pending = held!;
                held = null;
                foreach (var (ev, isSentinel) in pending)
                    if (isSentinel) DeliverSentinel(ev);
                    else DeliverEvent(ev);
            }
        }

        internal List<string> DropRecords(ISet<string> gone)
        {
            var lost = new List<string>();
            lock (gate)
            {
                if (closed) return lost;
                var kept = new List<string>();
                foreach (var r in interest.Records)
                    if (gone.Contains(r)) lost.Add(r); else kept.Add(r);
                if (lost.Count == 0) return lost;
                interest = new WatchInterest
                {
                    Records = kept, Entities = interest.Entities, Relations = interest.Relations,
                    RelationXids = interest.RelationXids, Ops = interest.Ops, EntityOps = interest.EntityOps,
                    ActingSession = interest.ActingSession,
                };
            }
            Mux.ScheduleFlush();
            return lost;
        }

        void Change(Action<WatchInterest> change)
        {
            lock (gate)
            {
                if (closed) return;
                var copy = new WatchInterest
                {
                    Records = interest.Records, Entities = interest.Entities, Relations = interest.Relations,
                    RelationXids = interest.RelationXids, Ops = interest.Ops, EntityOps = interest.EntityOps, ActingSession = interest.ActingSession,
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
            if (!string.IsNullOrEmpty(interest.ActingSession) && (ev.Before != null || ev.After != null || ev.Changed != null))
                ev = ev.With(e => { e.Before = null; e.After = null; e.Changed = null; });
            if (held != null && !ev.FromBackfill)
            {
                Hold(ev, false);
                return;
            }
            if (ev.Ts != "" && (lastTs == null || string.CompareOrdinal(ev.Ts, lastTs) > 0)) lastTs = ev.Ts;
            foreach (var b in sinks) b.Push(ev);
        }

        void Hold(WatchEvent ev, bool sentinel)
        {
            if (held!.Count >= HeldLimit)
            {
                var i = held.FindIndex(h => !h.Sentinel);
                if (i >= 0)
                {
                    held.RemoveAt(i);
                    heldDropped++;
                }
                else if (!sentinel)
                {
                    heldDropped++;
                    return;
                }
            }
            held.Add((ev, sentinel));
        }

        void DeliverSentinel(WatchEvent sentinel)
        {
            if (closed) return;
            if (sentinel.Type == "connection/resumed" && resuming)
            {
                resuming = false;
                var pending = held!;
                held = null;
                DeliverSentinel(sentinel);
                foreach (var (ev, isSentinel) in pending)
                    if (isSentinel) DeliverSentinel(ev);
                    else DeliverEvent(ev);
                return;
            }
            if (held != null && sentinel.Type != "session/ended")
            {
                Hold(sentinel, true);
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
            foreach (var b in sinks) b.Push(WithDropped(sentinel));
        }

        WatchEvent WithDropped(WatchEvent sentinel)
        {
            if (sentinel.Type != "connection/resumed" || heldDropped == 0) return sentinel;
            var n = heldDropped;
            heldDropped = 0;
            return sentinel.With(e => e.HeldDropped = n);
        }

        static bool WasReplayed(HashSet<string> replayed, WatchEvent ev) =>
            ev.Record != "" && ((ev.Txid != "" && replayed.Contains(ev.Record + "::t:" + ev.Txid)) || replayed.Contains(ev.Record + "::s:" + ev.Ts));

        async Task ReplayGapAsync(WatchEvent sentinel, string from, IReadOnlyList<string> records)
        {
            List<WatchEvent> missed;
            var replayed = new HashSet<string>();
            try
            {
                (missed, replayed) = await Mux.BackfillAsync(records, from, backfillLimit, life.Token).ConfigureAwait(false);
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
                sentinel = WithDropped(sentinel);
                foreach (var b in sinks) b.Push(sentinel);
                foreach (var (ev, isSentinel) in pending)
                    if (ReferenceEquals(ev, ResumeMark)) BeginResume();
                    else if (isSentinel) DeliverSentinel(ev);
                    else if (!WasReplayed(replayed, ev)) DeliverEvent(ev);
            }
        }

        public void Dispose() => End(false);

        internal void End(bool drain, WatchEvent? last = null)
        {
            List<CoalesceBuffer> current;
            lock (gate)
            {
                if (closed) return;
                if (drain && held != null)
                    foreach (var (ev, isSentinel) in held)
                        if (isSentinel && ev.Type != "connection/resumed" && !ReferenceEquals(ev, ResumeMark))
                            foreach (var b in sinks) b.Push(ev);
                if (last != null) DeliverSentinel(last);
                held = null;
                closed = true;
                current = sinks.ToList();
            }
            life.Cancel();
            MarkSubscribed();
            foreach (var b in current)
                if (drain) b.CloseAfterDrain(); else b.Close();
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
