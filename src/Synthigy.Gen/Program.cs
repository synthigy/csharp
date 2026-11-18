using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Synthigy.Gen
{
    internal sealed class Args
    {
        internal string? Endpoint = Environment.GetEnvironmentVariable("SYNTHIGY_ENDPOINT");
        internal string Xsql = "./xsql";
        internal string Out = "./Generated";
        internal string? Namespace;
        internal bool Pull;
        internal bool Check;

        internal static Args Parse(string[] argv)
        {
            var a = new Args();
            for (var i = 0; i < argv.Length; i++)
            {
                var flag = argv[i].TrimStart('-');
                string Value() => i + 1 < argv.Length ? argv[++i] : throw new GenException($"--{flag} needs a value");
                switch (flag)
                {
                    case "endpoint": a.Endpoint = Value(); break;
                    case "xsql": a.Xsql = Value(); break;
                    case "out": a.Out = Value(); break;
                    case "namespace": a.Namespace = Value(); break;
                    case "pull": a.Pull = true; break;
                    case "check": a.Check = true; break;
                    default: throw new GenException(Usage);
                }
            }
            return a;
        }

        internal const string Usage = "usage: synthigy-gen [--endpoint URL] [--xsql DIR] [--out DIR] [--namespace NAME] [--pull] [--check]";
    }

    internal static class Program
    {
        internal static async Task<int> Main(string[] argv)
        {
            try
            {
                return await RunAsync(Args.Parse(argv), Console.Out, Console.Error).ConfigureAwait(false);
            }
            catch (GenException e)
            {
                Console.Error.WriteLine(e.Message);
                return argv.Length > 0 && e.Message == Args.Usage ? 2 : 1;
            }
        }

        /// <summary>Checks, pulls when needed, and writes Generated.cs; answers the exit code.</summary>
        internal static async Task<int> RunAsync(Args a, TextWriter stdout, TextWriter stderr)
        {
            var schemaPath = Path.Combine(a.Xsql, "schema.json");
            var irPath = Path.Combine(a.Xsql, "ops.ir.json");
            var ns = a.Namespace ?? Generator.Identifier(Generator.Pascal(Path.GetFileName(Path.GetFullPath(a.Out).TrimEnd(Path.DirectorySeparatorChar))));

            var stale = false;
            var (drifted, savedHash) = SourcesDrifted(a.Xsql, irPath);
            if (drifted)
            {
                var msg = savedHash == "" ? irPath + " predates source hashing" : "sources drifted from " + irPath;
                if (a.Check)
                {
                    stderr.WriteLine($"{msg}: run synthigy-gen --pull --xsql {a.Xsql}");
                    return 1;
                }
                if (!a.Pull)
                {
                    stderr.WriteLine(msg + ": refreshing");
                    stale = true;
                }
            }
            else if (a.Check)
            {
                if (!File.Exists(irPath))
                {
                    stderr.WriteLine($"no {irPath}: run synthigy-gen --pull --xsql {a.Xsql}");
                    return 1;
                }
                stdout.WriteLine(irPath + " in sync with the .xsql sources");
                return 0;
            }

            var pulling = a.Pull || stale || !File.Exists(schemaPath) || !File.Exists(irPath);
            if (!pulling) await WarnStaleSchemaAsync(stderr, a.Endpoint, schemaPath, Handler).ConfigureAwait(false);
            if (pulling)
            {
                try
                {
                    stdout.WriteLine(await PullAsync(a.Endpoint, a.Xsql, schemaPath, irPath).ConfigureAwait(false));
                }
                catch (Exception e) when (e is SynthigyException || e is GenException || e is IOException)
                {
                    stderr.WriteLine("pull failed: " + e.Message);
                    stderr.WriteLine(stale
                        ? "  the .xsql changed since the last pull: run under `synthigy exec` or revert the edit"
                        : "  run under `synthigy exec` (endpoint + credentials)");
                    return 1;
                }
            }

            var ir = Read<Ir>(irPath);
            var schema = Read<Schema>(schemaPath);
            var warnings = new List<string>();
            var code = Generator.Generate(ns, ir, schema, warnings);
            foreach (var w in warnings) stderr.WriteLine(w);
            Directory.CreateDirectory(a.Out);
            var outPath = Path.Combine(a.Out, "Generated.cs");
            File.WriteAllText(outPath, code);
            var ops = ir.Operations.Count(o => !o.Batch);
            var batches = ir.Operations.Count - ops;
            stdout.WriteLine($"wrote {outPath} ({schema.Entities.Count} entities, {ops} ops{(batches > 0 ? $", {batches} batches" : "")})");
            return 0;
        }

        static T Read<T>(string path)
        {
            try
            {
                return JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? throw new GenException(path + ": empty");
            }
            catch (JsonException e)
            {
                throw new GenException(path + ": " + e.Message);
            }
        }

        /// <summary>Fetches the schema and describes every .xsql into the op IR, writing both snapshots beside the sources.</summary>
        internal static HttpMessageHandler? Handler;

        internal static async Task<string> PullAsync(string? endpoint, string xsqlDir, string schemaPath, string irPath)
        {
            var id = Environment.GetEnvironmentVariable("SYNTHIGY_CLIENT_ID");
            var options = new ClientOptions { Endpoint = endpoint, HttpClient = Handler == null ? null : new HttpClient(Handler) };
            if (!string.IsNullOrEmpty(id))
            {
                options.ClientId = id;
                options.ClientSecret = Environment.GetEnvironmentVariable("SYNTHIGY_CLIENT_SECRET");
            }
            using var c = new SynthigyClient(options);
            var schema = await c.SchemaAsync().ConfigureAwait(false);
            var src = ReadXsql(xsqlDir);
            var files = ReadXsqlFiles(xsqlDir);
            IReadOnlyList<OpResult> res;
            try
            {
                res = await c.ExecAsync(new[] { Ops.DescribeFiles(files) }).ConfigureAwait(false);
            }
            catch (SynthigyException e)
            {
                throw new GenException(DescribeFailure(c.Endpoint, e));
            }
            if (res.Count == 0) throw new GenException("describe returned no IR");
            if (!res[0].Ok) throw new GenException(DescribeFailure(c.Endpoint, res[0].Error!));
            var ir = res[0].Data as JsonObject ?? throw new GenException("describe returned no IR");
            ir["sourceHash"] = SourceHash(src);
            var indented = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(schemaPath, schema.ToJsonString(indented) + "\n");
            File.WriteAllText(irPath, ir.ToJsonString(indented) + "\n");
            var version = schema["version"] is JsonValue v && v.TryGetValue<string>(out var s) && s != "" ? " @" + s : "";
            var entities = (schema["entities"] as JsonObject)?.Count ?? 0;
            var ops = (ir["operations"] as JsonArray)?.OfType<JsonObject>().Count(o => !((o["batch"] as JsonValue)?.TryGetValue<bool>(out var b) == true && b)) ?? 0;
            return $"pulled {entities} entities{version}, {ops} ops -> {xsqlDir}";
        }

        /// <summary>A failed describe as printed: code and message, then the position, hint and manual section.</summary>
        internal static string DescribeFailure(string endpoint, SynthigyException e)
        {
            var sb = new StringBuilder($"describe failed: {e.Code}: {e.Message}");
            if (e.Line > 0)
            {
                sb.Append($"\n  at line {e.Line}");
                if (e.Col > 0) sb.Append($", col {e.Col}");
            }
            if (!string.IsNullOrEmpty(e.Hint)) sb.Append("\n  hint: " + e.Hint);
            if (!string.IsNullOrEmpty(e.Doc)) sb.Append($"\n  docs: {endpoint.TrimEnd('/')}/docs/{e.Doc}");
            return sb.ToString();
        }

        internal static string SourceHash(string src)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(src)).Select(b => b.ToString("x2")));
        }

        /// <summary>Whether the sources no longer hash to the IR's sourceHash, and the saved hash; unreadable inputs are not drift.</summary>
        internal static (bool, string) SourcesDrifted(string xsqlDir, string irPath)
        {
            string src;
            try { src = ReadXsql(xsqlDir); }
            catch (Exception) { return (false, ""); }
            if (!File.Exists(irPath)) return (false, "");
            try
            {
                var saved = (JsonNode.Parse(File.ReadAllText(irPath))?["sourceHash"] as JsonValue)?.TryGetValue<string>(out var h) == true ? h : "";
                return (saved != SourceHash(src), saved);
            }
            catch (JsonException)
            {
                return (false, "");
            }
        }

        static List<string> XsqlPaths(string dir)
        {
            if (!Directory.Exists(dir)) throw new GenException($"read {dir}: no such directory");
            var rels = Directory.EnumerateFiles(dir, "*.xsql", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(dir, p).Replace(Path.DirectorySeparatorChar, '/'))
                .OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (rels.Count == 0) throw new GenException("no .xsql files in " + dir);
            return rels;
        }

        static readonly Regex WorkspaceLine = new Regex(@"^@workspace\b");

        /// <summary>Every .xsql under dir, sorted by relative path, merged; only the first keeps its @workspace.</summary>
        internal static string ReadXsql(string dir) =>
            string.Join("\n\n", XsqlPaths(dir).Select((rel, i) =>
            {
                var src = File.ReadAllText(Path.Combine(dir, rel));
                return i == 0 ? src : string.Join("\n", src.Split('\n').Where(l => !WorkspaceLine.IsMatch(l)));
            }));

        internal static List<DescribeFile> ReadXsqlFiles(string dir) =>
            XsqlPaths(dir).Select(rel => new DescribeFile { Path = rel, Source = File.ReadAllText(Path.Combine(dir, rel)) }).ToList();

        /// <summary>One warning line when the schema snapshot is older than what the engine publishes; silent on any failure.</summary>
        internal static async Task WarnStaleSchemaAsync(TextWriter stderr, string? endpoint, string schemaPath, HttpMessageHandler? handler = null)
        {
            if (string.IsNullOrEmpty(endpoint) || !File.Exists(schemaPath)) return;
            try
            {
                var local = JsonNode.Parse(File.ReadAllText(schemaPath))?["datasets"] as JsonObject;
                if (local == null) return;
                using var http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
                http.Timeout = TimeSpan.FromSeconds(2);
                var resp = await http.GetAsync(endpoint!.TrimEnd('/') + "/.well-known/synthigy").ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;
                if (JsonNode.Parse(await resp.Content.ReadAsStringAsync().ConfigureAwait(false))?["datasets"] is not JsonObject remote) return;
                var changed = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var kv in remote)
                {
                    var at = (kv.Value as JsonValue)?.TryGetValue<string>(out var x) == true ? x : "";
                    var mine = (local[kv.Key]?["deployed-at"] as JsonValue)?.TryGetValue<string>(out var y) == true ? y : null;
                    if (mine == null || !SameInstant(mine, at)) changed.Add(kv.Key);
                }
                foreach (var kv in local) if (!remote.ContainsKey(kv.Key)) changed.Add(kv.Key);
                if (changed.Count == 0) return;
                stderr.WriteLine($"warning: {schemaPath} is stale against {endpoint} ({changed.Count} datasets changed since the pull): run synthigy-gen --pull");
            }
            catch (Exception)
            {
            }
        }

        static bool SameInstant(string a, string b) =>
            DateTimeOffset.TryParse(a, out var ta) && DateTimeOffset.TryParse(b, out var tb) ? ta == tb : a == b;
    }
}
