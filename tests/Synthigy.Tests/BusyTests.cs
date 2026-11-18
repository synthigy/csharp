using System;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.Tests
{
    public class BusyTests : IDisposable
    {
        const string Busy = "{\"error\":{\"message\":\"busy\",\"code\":\"SERVER_BUSY\",\"retryable\":true}}";
        const string Ok = "{\"results\":[{\"ok\":true,\"data\":[]}]}";
        readonly Func<TimeSpan?, TimeSpan> saved = SynthigyClient.BusyDelay;

        public BusyTests() => SynthigyClient.BusyDelay = _ => TimeSpan.Zero;

        public void Dispose() => SynthigyClient.BusyDelay = saved;

        [Fact]
        public async Task ABusyRequestIsResentUntilItGetsIn()
        {
            var stub = new Stub().Reply(503, Busy).Reply(503, Busy).Reply(200, Ok);
            await stub.Client().SearchAsync("movie");
            Assert.Equal(3, stub.Requests.Count);
        }

        [Fact]
        public async Task ABusyServerGivesUpAfterThreeAttemptsWithARetryableRateLimit()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(503, Busy) };
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("movie"));
            Assert.Equal(("SERVER_BUSY", "rate_limit", true, 503), (e.Code, e.Category, e.Retryable, e.Status));
            Assert.Equal(3, stub.Requests.Count);
        }

        [Fact]
        public async Task OtherRefusalsAreNotResent()
        {
            var stub = new Stub { Fallback = _ => Stub.Response(503, "{\"error\":{\"message\":\"no\",\"code\":\"MODULE_NOT_LOADED\"}}") };
            await Assert.ThrowsAsync<SynthigyException>(() => stub.Client().SearchAsync("movie"));
            Assert.Single(stub.Requests);
        }

        [Fact]
        public async Task ACancelledCallStopsWaiting()
        {
            SynthigyClient.BusyDelay = _ => TimeSpan.FromHours(1);
            var stub = new Stub { Fallback = _ => Stub.Response(503, Busy) };
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stub.Client().SearchAsync("movie", ct: cts.Token));
            Assert.Single(stub.Requests);
        }

        [Fact]
        public async Task TheClientTimeoutBoundsTheWait()
        {
            SynthigyClient.BusyDelay = _ => TimeSpan.FromHours(1);
            var stub = new Stub { Fallback = _ => Stub.Response(503, Busy) };
            var e = await Assert.ThrowsAsync<SynthigyException>(() => stub.Client(timeout: TimeSpan.FromMilliseconds(200)).SearchAsync("movie"));
            Assert.Equal("SERVER_BUSY", e.Code);
            Assert.Single(stub.Requests);
        }

        [Fact]
        public async Task AResendOnlyGetsWhatIsLeftOfTheClientTimeout()
        {
            SynthigyClient.BusyDelay = _ => TimeSpan.FromMilliseconds(500);
            var client = new SynthigyClient(new ClientOptions
            {
                Endpoint = "http://engine.test/",
                Token = "t0",
                Timeout = TimeSpan.FromSeconds(1),
                HttpClient = new HttpClient(new BusyThenHang()),
            });
            var clock = Stopwatch.StartNew();
            var e = await Assert.ThrowsAsync<SynthigyException>(() => client.SearchAsync("movie"));
            Assert.Equal("TIMEOUT", e.Code);
            Assert.InRange(clock.Elapsed.TotalMilliseconds, 900, 1300);
        }

        sealed class BusyThenHang : HttpMessageHandler
        {
            int calls;

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                if (Interlocked.Increment(ref calls) == 1) return Stub.Response(503, Busy);
                await Task.Delay(Timeout.Infinite, ct);
                throw new InvalidOperationException("unreachable");
            }
        }

        [Fact]
        public void TheWaitFollowsRetryAfter()
        {
            SynthigyClient.BusyDelay = saved;
            for (var i = 0; i < 200; i++)
            {
                var two = SynthigyClient.BusyDelay(TimeSpan.FromSeconds(2));
                var none = SynthigyClient.BusyDelay(null);
                Assert.InRange(two.TotalSeconds, 1, 3);
                Assert.InRange(none.TotalSeconds, 0.5, 1.5);
                Assert.InRange(SynthigyClient.BusyDelay(TimeSpan.FromHours(1)).TotalSeconds, 5, 15);
            }
        }
    }
}
