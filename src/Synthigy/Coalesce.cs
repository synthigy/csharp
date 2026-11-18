using System.Collections.Generic;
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
                if (coalesce && isRecord && byRecord.TryGetValue(ev.Record, out var idx))
                {
                    var prev = queue[idx];
                    if (ev.Type == "record/delete") queue[idx] = ev;
                    else if (prev.Type != "record/delete")
                        queue[idx] = ev.With(m =>
                        {
                            if (prev.Before != null) m.Before = prev.Before;
                            m.Changed = prev.Changed == null ? ev.Changed
                                : ev.Changed == null ? prev.Changed
                                : prev.Changed.Concat(ev.Changed).Distinct().ToList();
                        });
                    else return;
                }
                else
                {
                    if (queue.Count >= size && !lossless)
                    {
                        queue.RemoveAt(0);
                        Reindex();
                    }
                    if (isRecord) byRecord[ev.Record] = queue.Count;
                    queue.Add(ev);
                }
            }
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
                    if (closed) yield break;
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
