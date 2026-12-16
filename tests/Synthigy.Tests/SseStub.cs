using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy.Tests
{
    public sealed class EventPipe : Stream
    {
        readonly BlockingCollection<byte[]> chunks = new BlockingCollection<byte[]>();
        byte[] current = Array.Empty<byte>();
        int pos;

        public void Send(string text) => chunks.Add(Encoding.UTF8.GetBytes(text));
        public void Event(string json, string? id = null, string? name = null) =>
            Send((name != null ? "event: " + name + "\n" : "") + (id != null ? "id: " + id + "\n" : "") + "data: " + json + "\n\n");
        public void End() => chunks.CompleteAdding();

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (pos >= current.Length)
            {
                if (!chunks.TryTake(out var next, Timeout.Infinite)) return 0;
                current = next;
                pos = 0;
            }
            var n = Math.Min(count, current.Length - pos);
            Array.Copy(current, pos, buffer, offset, n);
            pos += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.Run(() => Read(buffer, offset, count), ct);

        protected override void Dispose(bool disposing)
        {
            chunks.CompleteAdding();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    public sealed class Engine : HttpMessageHandler
    {
        public readonly ConcurrentQueue<EventPipe> Streams = new ConcurrentQueue<EventPipe>();
        public readonly BlockingCollection<EventPipe> Opened = new BlockingCollection<EventPipe>();
        public readonly BlockingCollection<JsonObject> SubscriptionSets = new BlockingCollection<JsonObject>();
        public readonly List<string> LastEventIds = new List<string>();
        public readonly List<string> EventUrls = new List<string>();
        public readonly List<string> StatusUrls = new List<string>();
        public Func<JsonObject, HttpResponseMessage>? OnSubscriptionSet;
        public Func<JsonObject, CancellationToken, Task<HttpResponseMessage>>? OnSubscriptionSetAsync;
        public Func<JsonObject, string>? OnData;
        public Func<HttpResponseMessage>? OnEvents;
        public string Schema = "{\"entities\":{}}";
        public Func<JsonObject, string>? OnHistory;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            var body = r.Content == null ? "" : await r.Content.ReadAsStringAsync(ct);
            switch (path)
            {
                case "/data/events":
                    lock (LastEventIds)
                    {
                        LastEventIds.Add(r.Headers.TryGetValues("Last-Event-ID", out var v) ? string.Join(",", v) : "");
                        EventUrls.Add(r.RequestUri!.ToString());
                    }
                    if (OnEvents != null) return OnEvents();
                    var pipe = new EventPipe();
                    Opened.Add(pipe);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe) };
                case "/data/subscription/set":
                    var set = (JsonObject)JsonNode.Parse(body)!;
                    SubscriptionSets.Add(set);
                    if (OnSubscriptionSetAsync != null) return await OnSubscriptionSetAsync(set, ct);
                    return OnSubscriptionSet?.Invoke(set) ?? Stub.Response(200, "{\"ok\":true}");
                case "/data/subscription/status":
                    lock (StatusUrls) StatusUrls.Add(r.RequestUri!.ToString());
                    return Stub.Response(200, "{\"subscriptions\":[]}");
                case "/history":
                    await Task.Yield();
                    return Stub.Response(200, OnHistory!((JsonObject)JsonNode.Parse(body)!));
                case "/schema":
                    return Stub.Response(200, Schema);
                case "/data":
                    return Stub.Response(200, OnData!((JsonObject)JsonNode.Parse(body)!));
                default:
                    return Stub.Response(404, "");
            }
        }

        public SynthigyClient Client() => new SynthigyClient(new ClientOptions
        {
            Endpoint = "http://engine.test",
            Token = "t",
            HttpClient = new HttpClient(this) { Timeout = Timeout.InfiniteTimeSpan },
        });

        public EventPipe NextStream() => Opened.TryTake(out var p, 5000) ? p : throw new TimeoutException("no event stream opened");

        public string StreamOf(int connection)
        {
            lock (LastEventIds) return new Uri(EventUrls[connection]).Query.Substring("?stream=".Length);
        }

        public JsonObject NextSet() => SubscriptionSets.TryTake(out var s, 5000) ? s : throw new TimeoutException("no subscription set");
    }
}
