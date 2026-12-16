using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class CoalesceTests
    {
        static List<WatchEvent> Take(CoalesceBuffer buf, int n)
        {
            var e = buf.ReadAllAsync().GetAsyncEnumerator();
            var out_ = new List<WatchEvent>();
            for (var i = 0; i < n; i++)
            {
                Assert.True(e.MoveNextAsync().AsTask().Wait(TimeSpan.FromSeconds(5)), "no event");
                out_.Add(e.Current);
            }
            return out_;
        }

        static WatchEvent Update(string record, int before, params string[] changed) =>
            new WatchEvent { Type = "record/update", Record = record, Before = new JsonObject { ["v"] = before }, Changed = changed.ToList() };

        [Fact]
        public void UpdatesOnOneRecordMergeKeepingTheFirstBefore()
        {
            var b = new CoalesceBuffer("coalesce", 100);
            b.Push(Update("r", 1, "v"));
            b.Push(Update("r", 2, "w", "v"));
            var e = Take(b, 1)[0];
            Assert.Equal(1, e.Before!["v"]!.GetValue<int>());
            Assert.Equal(new[] { "v", "w" }, e.Changed);
        }

        [Fact]
        public void ADeleteSupersedesAndALaterUpdateQueuesAfterIt()
        {
            var b = new CoalesceBuffer("coalesce", 100);
            b.Push(Update("r", 1, "v"));
            b.Push(new WatchEvent { Type = "record/delete", Record = "r" });
            b.Push(Update("r", 2, "v"));
            b.Push(Update("s", 1));
            var got = Take(b, 3);
            Assert.Equal(new[] { "record/delete", "record/update", "record/update" }, got.Select(e => e.Type));
            Assert.Equal(new[] { "r", "r", "s" }, got.Select(e => e.Record));
        }

        [Fact]
        public void DistinctRecordsStayApartInOrder()
        {
            var b = new CoalesceBuffer("coalesce", 100);
            b.Push(Update("a", 1));
            b.Push(Update("b", 1));
            b.Push(Update("a", 2));
            Assert.Equal(new[] { "a", "b" }, Take(b, 2).Select(e => e.Record));
        }

        [Fact]
        public void NonRecordEventsNeverMerge()
        {
            var b = new CoalesceBuffer("coalesce", 100);
            b.Push(new WatchEvent { Type = "entity/touched", Entity = "movie" });
            b.Push(new WatchEvent { Type = "entity/touched", Entity = "movie" });
            Assert.Equal(2, Take(b, 2).Count);
        }

        [Fact]
        public void AFullBufferDropsTheOldest()
        {
            var b = new CoalesceBuffer("coalesce", 2);
            foreach (var r in new[] { "a", "b", "c" }) b.Push(Update(r, 1));
            Assert.Equal(new[] { "b", "c" }, Take(b, 2).Select(e => e.Record));
        }

        [Fact]
        public void ALosslessBufferNeitherDropsNorMerges()
        {
            var b = new CoalesceBuffer("lossless", 1);
            b.Push(Update("a", 1));
            b.Push(Update("a", 2));
            b.Push(Update("a", 3));
            Assert.Equal(new[] { 1, 2, 3 }, Take(b, 3).Select(e => e.Before!["v"]!.GetValue<int>()));
        }

        [Fact]
        public async Task CloseEndsTheReaderAndIsIdempotent()
        {
            var b = new CoalesceBuffer("coalesce", 10);
            var reader = Task.Run(async () => { var n = 0; await foreach (var _ in b.ReadAllAsync()) n++; return n; });
            b.Close();
            b.Close();
            b.Push(Update("a", 1));
            Assert.Equal(0, await reader.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }
}
