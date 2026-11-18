using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy.Tests
{
    public sealed class Sent
    {
        public HttpMethod Method = HttpMethod.Get;
        public string Url = "";
        public string? Authorization;
        public string Body = "";
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public JsonObject? Json => string.IsNullOrEmpty(Body) || Body[0] != '{' ? null : JsonNode.Parse(Body) as JsonObject;
    }

    public sealed class Stub : HttpMessageHandler
    {
        public readonly List<Sent> Requests = new List<Sent>();
        readonly Queue<Func<Sent, HttpResponseMessage>> replies = new Queue<Func<Sent, HttpResponseMessage>>();
        public Func<Sent, HttpResponseMessage>? Fallback;

        public Stub Reply(int status, string body, string? requestId = null)
        {
            replies.Enqueue(_ => Response(status, body, requestId));
            return this;
        }

        public Stub Reply(Func<Sent, HttpResponseMessage> f)
        {
            replies.Enqueue(f);
            return this;
        }

        public static HttpResponseMessage Response(int status, string body, string? requestId = null)
        {
            var r = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (requestId != null) r.Headers.Add("X-Request-Id", requestId);
            return r;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sent = new Sent
            {
                Method = request.Method,
                Url = request.RequestUri!.ToString(),
                Authorization = request.Headers.Authorization?.ToString(),
                Body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct),
            };
            foreach (var h in request.Headers) sent.Headers[h.Key] = string.Join(",", h.Value);
            if (request.Content != null) foreach (var h in request.Content.Headers) sent.Headers[h.Key] = string.Join(",", h.Value);
            lock (Requests) Requests.Add(sent);
            if (replies.Count > 0) return replies.Dequeue()(sent);
            if (Fallback != null) return Fallback(sent);
            throw new InvalidOperationException("no reply queued for " + sent.Url);
        }

        public SynthigyClient Client(string? token = "t0", string? keyFormat = null, TimeSpan? timeout = null) =>
            new SynthigyClient(new ClientOptions
            {
                Endpoint = "http://engine.test/",
                Token = token,
                KeyFormat = keyFormat,
                Timeout = timeout,
                HttpClient = new HttpClient(this),
            });

        public static string Ok(string data) => "{\"results\":[{\"ok\":true,\"data\":" + data + "}]}";
    }
}
