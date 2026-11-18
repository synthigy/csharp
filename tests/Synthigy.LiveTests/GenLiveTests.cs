using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Synthigy.LiveTests.Live;

namespace Synthigy.LiveTests
{
    [Collection("live")]
    public class GenLiveTests
    {
        const string Xsql = "@search titles\nmovie (limit ?limit:int=5)\n  xid\n  title\n\n@get by_xid\nmovie (xid = ?xid:string)\n  xid\n  title\n";

        static Assembly Compile(string code)
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p)).ToList();
            refs.Add(MetadataReference.CreateFromFile(typeof(SynthigyClient).Assembly.Location));
            var comp = CSharpCompilation.Create("LiveGen" + Guid.NewGuid().ToString("N"), new[] { CSharpSyntaxTree.ParseText(code) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            using var ms = new MemoryStream();
            var r = comp.Emit(ms);
            var problems = r.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToList();
            Assert.True(problems.Count == 0, string.Join("\n", problems));
            return Assembly.Load(ms.ToArray());
        }

        static async Task<object?> Call(object target, string method, params object?[] args)
        {
            var m = target.GetType().GetMethod(method)!;
            var full = args.Concat(Enumerable.Repeat(Type.Missing, m.GetParameters().Length - args.Length)).ToArray();
            var task = (Task)m.Invoke(target, BindingFlags.OptionalParamBinding, null, full, null)!;
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }

        [LiveFact("SYNTHIGY_ENDPOINT", "SYNTHIGY_CLIENT_ID", "SYNTHIGY_CLIENT_SECRET")]
        public async Task PullGenerateAndCallTheEngine()
        {
            var dir = Path.Combine(Path.GetTempPath(), "synthigy-gen-live-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(Path.Combine(dir, "movies.xsql"), Xsql);
                var outDir = Path.Combine(dir, "gen");
                var err = new StringWriter();
                var code = await Gen.Program.RunAsync(Gen.Args.Parse(new[] { "--endpoint", Endpoint, "--xsql", dir, "--out", outDir, "--namespace", "Gen", "--pull" }), new StringWriter(), err);
                Assert.True(code == 0, err.ToString());
                Assert.True(File.Exists(Path.Combine(dir, "schema.json")));
                Assert.True(File.Exists(Path.Combine(dir, "ops.ir.json")));

                var check = await Gen.Program.RunAsync(Gen.Args.Parse(new[] { "--xsql", dir, "--out", outDir, "--check" }), new StringWriter(), err);
                Assert.Equal(0, check);

                var asm = Compile(File.ReadAllText(Path.Combine(outDir, "Generated.cs")));
                using var c = Client();
                var api = Activator.CreateInstance(asm.GetType("Gen.Api")!, c)!;
                var ns = api.GetType().GetProperty("Movie")!.GetValue(api)!;
                var rows = (IList)(await Call(ns, "TitlesAsync", Activator.CreateInstance(asm.GetType("Gen.MovieTitlesParams")!)))!;
                Assert.NotEmpty(rows);
                var first = rows[0]!;
                var xid = (string)first.GetType().GetProperty("Xid")!.GetValue(first)!;
                var title = first.GetType().GetProperty("Title")!.GetValue(first);
                var p = Activator.CreateInstance(asm.GetType("Gen.MovieByXidParams")!)!;
                p.GetType().GetProperty("Xid")!.SetValue(p, xid);
                var one = await Call(ns, "ByXidAsync", p);
                Assert.Equal(title, one!.GetType().GetProperty("Title")!.GetValue(one));
            }
            finally
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
