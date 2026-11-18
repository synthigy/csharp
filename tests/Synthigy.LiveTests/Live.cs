using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Xunit;

namespace Synthigy.LiveTests
{
    /// <summary>A test against a running engine; skipped unless every named variable is set.</summary>
    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute(params string[] vars)
        {
            var missing = vars.Where(v => string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v))).ToArray();
            if (missing.Length > 0) Skip = "set " + string.Join(", ", missing);
        }
    }

    static class Live
    {
        public static string Env(string key, string fallback = "") =>
            Environment.GetEnvironmentVariable(key) is { Length: > 0 } v ? v : fallback;

        public static string Endpoint => Env("SYNTHIGY_ENDPOINT");

        public static SynthigyClient Client(string? id = null, string? secret = null, string? endpoint = null, string? keyFormat = null) =>
            new SynthigyClient(new ClientOptions
            {
                Endpoint = endpoint ?? Endpoint,
                ClientId = id ?? Env("SYNTHIGY_CLIENT_ID"),
                ClientSecret = secret ?? Env("SYNTHIGY_CLIENT_SECRET"),
                KeyFormat = keyFormat,
                Timeout = TimeSpan.FromSeconds(30),
            });

        public static string Entity => Env("SYNTHIGY_TEST_ENTITY", "user");

        public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        public static double? Num(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

        public static async Task<SynthigyException> Refused(Func<Task> call)
        {
            var e = await Assert.ThrowsAsync<SynthigyException>(call);
            return e;
        }

        public static async Task Eventually(Func<bool> done, string what, int seconds = 10)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (!done())
            {
                if (DateTime.UtcNow > until) Assert.Fail(what);
                await Task.Delay(100);
            }
        }
    }
}
