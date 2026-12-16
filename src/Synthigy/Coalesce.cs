using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>An ordered event queue for one reader; in coalesce mode pending events on one record merge.</summary>
    internal sealed class CoalesceBuffer
    {
        readonly object gate = new object();
        readonly List<WatchEvent> queue = new List<WatchEvent>();
        readonly Dictionary<string, int> byRecord = new Dictionary<string, int>();
        readonly SemaphoreSlim signal = new SemaphoreSlim(0);
        readonly bool coalesce;
        readonly bool lossless;
        readonly int size;
        bool closed;
        bool draining;

        internal CoalesceBuffer(string mode, int size)
        {
            coalesce = mode == "coalesce";
            lossless = mode == "lossless";
            this.size = size;
        }

        internal void Push(WatchEvent ev)
        {
            lock (gate)
            {
                if (closed) return;
                var isRecord = ev.Type.StartsWith("record/") && ev.Record != "";
                if (coalesce && isRecord && byRecord.TryGetValue(ev.Record, out var idx)
                    && !queue[idx].FromBackfill && !ev.FromBackfill && queue[idx].Type != "record/delete"
                    && (ev.Type == "record/delete" || ev.Type == "record/update"))
                {
                    var prev = queue[idx];
                    queue[idx] = ev.Type == "record/delete" ? ev : Merge(prev, ev);
                }
                else
                {
                    if (queue.Count >= size && !lossless) Evict(ev);
                    if (isRecord) byRecord[ev.Record] = queue.Count;
                    queue.Add(ev);
                }
            }
            signal.Release();
        }

        static WatchEvent Merge(WatchEvent prev, WatchEvent ev) => ev.With(m =>
        {
            m.Type = prev.Type;
            if (prev.After != null && ev.After != null)
            {
                var after = (JsonObject)prev.After.DeepClone();
                foreach (var kv in ev.After) after[kv.Key] = kv.Value?.DeepClone();
                m.After = after;
            }
            else if (ev.After == null) m.After = prev.After;
            if (prev.Type == "record/insert") m.Before = null;
            else if (prev.Before != null) m.Before = prev.Before;
            m.Changed = prev.Changed == null ? ev.Changed
                : ev.Changed == null ? prev.Changed
                : prev.Changed.Concat(ev.Changed).Distinct().ToList();
        });

        static readonly HashSet<string> Sentinels = new HashSet<string>
        {
            "connection/resumed", "subscription/rejected", "schema/changed", "session/ended", "records/unreadable",
        };

        /// <summary>Sentinels and backfill replays never count against the size bound.</summary>
        internal static bool IsKept(WatchEvent ev) => ev.FromBackfill || Sentinels.Contains(ev.Type);

        void Evict(WatchEvent ev)
        {
            if (IsKept(ev)) return;
            int live = 0, oldest = -1;
            for (var i = 0; i < queue.Count; i++)
            {
                if (IsKept(queue[i])) continue;
                if (oldest < 0) oldest = i;
                live++;
            }
            if (live < size) return;
            queue.RemoveAt(oldest);
            Reindex();
        }

        internal void CloseAfterDrain()
        {
            lock (gate) draining = true;
            signal.Release();
        }

        internal void Close()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
            }
            signal.Release();
        }

        internal async IAsyncEnumerable<WatchEvent> ReadAllAsync([EnumeratorCancellation] CancellationToken ct = default)
        {
            while (true)
            {
                WatchEvent? ev = null;
                lock (gate)
                {
                    if (closed || (draining && queue.Count == 0)) yield break;
                    if (queue.Count > 0)
                    {
                        ev = queue[0];
                        queue.RemoveAt(0);
                        Reindex();
                    }
                }
                if (ev != null) yield return ev;
                else await signal.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        void Reindex()
        {
            byRecord.Clear();
            for (var i = 0; i < queue.Count; i++)
                if (queue[i].Type.StartsWith("record/") && queue[i].Record != "") byRecord[queue[i].Record] = i;
        }
    }
}
