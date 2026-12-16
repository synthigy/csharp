using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>Seeds an active OAuth session of the client for a user, for tests with no browser login; the client needs SUPERUSER.</summary>
    internal static class SeedSession
    {
        internal static async Task<string> SeedSessionAsync(this SynthigyClient c, string userXid, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(userXid)) throw new SynthigyException("SeedSessionAsync needs a user xid", "BAD_REQUEST");
            if (string.IsNullOrEmpty(c.ClientId)) throw new SynthigyException("SeedSessionAsync needs a client id", "BAD_REQUEST");
            var o = new CallOptions { KeyFormat = "snake" };
            var found = await c.SearchAsync("OAuth Client", new Args { ["id"] = new Dictionary<string, object?> { ["_eq"] = c.ClientId } }, Selection.Fields("xid"), o, ct).ConfigureAwait(false);
            if (found.Count == 0) throw new SynthigyException($"no OAuth Client \"{c.ClientId}\"", "CLIENT_NOT_FOUND");
            var bytes = new byte[24];
            using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var cookie = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var now = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
            await c.SyncAsync("OAuth Session", new Dictionary<string, object?>
            {
                ["id"] = cookie, ["active"] = true, ["started"] = now, ["authorized_at"] = now,
                ["context"] = new Dictionary<string, object?> { ["flow"] = "seeded" },
                ["user"] = new Dictionary<string, object?> { ["xid"] = userXid },
                ["client"] = new Dictionary<string, object?> { ["xid"] = Event.Str(found[0], "xid") },
            }, o, ct).ConfigureAwait(false);
            var read = await c.SearchAsync("OAuth Session", new Args { ["id"] = new Dictionary<string, object?> { ["_eq"] = cookie } }, Selection.Fields("xid"), o, ct).ConfigureAwait(false);
            if (read.Count == 0) throw new SynthigyException("the seeded session was not readable back", "BAD_REQUEST");
            return Event.Str(read[0], "xid");
        }
    }
}
