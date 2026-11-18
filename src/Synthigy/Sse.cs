using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Synthigy
{
    public sealed partial class SynthigyClient
    {
        internal static TimeSpan InitialBackoff = TimeSpan.FromSeconds(1);
        static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

        internal sealed class Frame
        {
            internal string Event = "message";
            internal string Id = "";
            internal string Data = "";
        }

        /// <summary>One /data/events session; onFrame gets a synthetic "open" frame first and returns false to stop.</summary>
        internal async Task SessionAsync(string lastEventId, string streamId, Func<Frame, Task<bool>> onFrame, CancellationToken ct)
        {
            using var resp = await SendAsync(() =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, endpoint + "/data/events" + (streamId != "" ? "?stream=" + Uri.EscapeDataString(streamId) : ""));
                req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
                if (lastEventId != "") req.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
                return req;
            }, ct, streaming: true).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status < 200 || status >= 300)
            {
                var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                throw SynthigyException.Http(body, status, "SSE connect failed", RequestIdOf(resp));
            }
            if (!await onFrame(new Frame { Event = "open" }).ConfigureAwait(false)) return;

            using var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var stop = ct.Register(() => resp.Dispose());
            var frame = new Frame();
            var data = new List<string>();
            while (!ct.IsCancellationRequested)
            {
                string? line;
                try { line = await reader.ReadLineAsync().ConfigureAwait(false); }
                catch (Exception) when (ct.IsCancellationRequested) { return; }
                catch (IOException) { return; }
                catch (ObjectDisposedException) { return; }
                if (line == null) return;
                if (line.StartsWith("event:")) frame.Event = line.Substring(6).Trim();
                else if (line.StartsWith("data:")) data.Add(line.Substring(5).Trim());
                else if (line.StartsWith("id:")) frame.Id = line.Substring(3).Trim();
                else if (line == "")
                {
                    if (data.Count > 0)
                    {
                        frame.Data = string.Join("\n", data);
                        if (!await onFrame(frame).ConfigureAwait(false)) return;
                    }
                    frame = new Frame();
                    data.Clear();
                }
            }
        }

        internal static bool IsFatal(Exception e) =>
            e is SynthigyException se && (se.Code == "UNAUTHORIZED" || se.Code == "FORBIDDEN" || se.Status == 403);

        /// <summary>A fresh id for one event stream; the engine keeps that stream's subscription set apart.</summary>
        internal static string NewStreamId() => Guid.NewGuid().ToString("N");

        /// <summary>Change notifications from /data/events, reconnecting with backoff; each session starts with an "sse/open" event and ends with an "sse/close" event, both carrying its Stream id.</summary>
        public IAsyncEnumerable<Event> ListenAsync(CancellationToken ct = default) =>
            Produce<Event>(async (emit, token) =>
            {
                var delay = InitialBackoff;
                var lastEventId = "";
                while (!token.IsCancellationRequested)
                {
                    var stream = NewStreamId();
                    var opened = false;
                    try
                    {
                        await SessionAsync(lastEventId, stream, async f =>
                        {
                            if (f.Id != "") lastEventId = f.Id;
                            delay = InitialBackoff;
                            if (f.Event == "open")
                            {
                                opened = true;
                                return await emit(new Event { Type = "sse/open", Stream = stream }).ConfigureAwait(false);
                            }
                            var ev = Event.Parse(f.Data);
                            if (ev == null) return true;
                            ev.SseEvent = f.Event;
                            ev.SseId = f.Id;
                            return await emit(ev).ConfigureAwait(false);
                        }, token).ConfigureAwait(false);
                    }
                    catch (Exception e) when (!IsFatal(e) && !token.IsCancellationRequested)
                    {
                    }
                    if (opened && !token.IsCancellationRequested && !await emit(new Event { Type = "sse/close", Stream = stream }).ConfigureAwait(false)) return;
                    if (!await Sleep(delay, token).ConfigureAwait(false)) return;
                    delay = Next(delay);
                }
            }, ct);

        static TimeSpan Next(TimeSpan d) => d + d > MaxBackoff ? MaxBackoff : d + d;

        static async Task<bool> Sleep(TimeSpan d, CancellationToken ct)
        {
            try
            {
                await Task.Delay(d, ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>Runs a producer in the background and yields what it emits; its terminal error is rethrown to the reader.</summary>
        internal static async IAsyncEnumerable<T> Produce<T>(Func<Func<T, Task<bool>>, CancellationToken, Task> run, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var channel = Channel.CreateUnbounded<T>(new UnboundedChannelOptions { SingleReader = true });
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var producer = Task.Run(async () =>
            {
                try
                {
                    await run(async v => { await channel.Writer.WriteAsync(v, cts.Token).ConfigureAwait(false); return !cts.IsCancellationRequested; }, cts.Token).ConfigureAwait(false);
                    channel.Writer.TryComplete();
                }
                catch (OperationCanceledException)
                {
                    channel.Writer.TryComplete();
                }
                catch (Exception e)
                {
                    channel.Writer.TryComplete(e);
                }
            });
            try
            {
                while (true)
                {
                    bool more;
                    try { more = await channel.Reader.WaitToReadAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { yield break; }
                    if (!more) break;
                    while (channel.Reader.TryRead(out var v)) yield return v;
                }
            }
            finally
            {
                cts.Cancel();
                try { await producer.ConfigureAwait(false); } catch (Exception) { }
            }
        }
    }
}
