using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Synthigy.Gen;
using Xunit;

namespace Synthigy.Tests
{
    [Collection("env")]
    public class GenTests
    {
        const string SchemaJson = @"{""entities"":{
            ""music_album"":{""name"":""Music Album"",""attributes"":{""title"":{""type"":""string""},""plays"":{""type"":""int""},""price"":{""type"":""currency""},""created_by"":{""type"":""uuid""},""stamp"":{""type"":""timestamp"",""read-only"":true},""meta"":{""type"":""json""}},
              ""relations"":{""tracks"":{""to"":""music_track"",""cardinality"":""many""},""created_by"":{""to"":""user"",""cardinality"":""one""}}},
            ""music_track"":{""name"":""Music Track"",""attributes"":{""name"":{""type"":""string""},""music_track"":{""type"":""int""}},""relations"":{}},
            ""link"":{""name"":""Link"",""attributes"":{""url"":{""type"":""string""}},""relations"":{}},
            ""client"":{""name"":""Client"",""attributes"":{""2fa"":{""type"":""bool""}},""relations"":{}}}}";

        const string IrJson = @"{""operations"":[
          {""name"":""list"",""op"":""search"",""entity"":""music_album"",""source"":""music_album (plays > ?min:int)\n  title\n  plays"",
           ""params"":[{""name"":""min"",""type"":""int""},{""name"":""limit"",""type"":""int"",""optional"":true},{""name"":""tags"",""type"":""string"",""array"":true}],
           ""watch"":true,
           ""result"":{""kind"":""list"",""fields"":[{""key"":""title"",""type"":""string"",""nullable"":false},{""key"":""plays"",""type"":""int""},
             {""key"":""track_count"",""kind"":""op"",""type"":""int"",""nullable"":false},{""key"":""tracks"",""kind"":""relation"",""cardinality"":""many"",""fields"":[{""key"":""name"",""type"":""string""}]}]}},
          {""name"":""by_xid"",""op"":""get"",""entity"":""music_album"",""source"":""music_album (xid = ?xid:string)\n  title"",
           ""params"":[{""name"":""xid"",""type"":""string""}],""result"":{""kind"":""one"",""fields"":[{""key"":""title"",""type"":""string""}]}},
          {""name"":""stats"",""op"":""sql-template"",""namespace"":""dashboard"",""source"":""SELECT count(*) AS n FROM {music_album}"",
           ""watch"":[""music_album""],""result"":{""kind"":""list"",""fields"":[{""key"":""n"",""type"":""int"",""nullable"":false}]}},
          {""name"":""raw"",""op"":""sql-template"",""namespace"":""dashboard"",""source"":""SELECT 1"",""watch"":true,""result"":{""kind"":""list"",""fields"":[]}},
          {""name"":""rename"",""op"":""sync"",""entity"":""music_album"",""source"":""x""},
          {""name"":""home"",""batch"":true,""members"":[""list"",""dashboard/stats"",""by_xid""]}]}";

        [Fact]
        public void AQueryNamedLikeAnEntityStillCompiles()
        {
            var schema = SchemaJson.Replace(@"""link"":{", @"""music_album_list"":{""name"":""Music Album List"",""attributes"":{""note"":{""type"":""string""}},""relations"":{}},""link"":{");
            var asm = Compile(Gen(schema: schema).Code);
            Assert.NotNull(asm.GetType("Gen.MusicAlbumList")!.GetProperty("Note"));
            Assert.NotNull(asm.GetType("Gen.MusicAlbumListResult")!.GetProperty("Plays"));
        }

        static (string Code, List<string> Warnings) Gen(string ir = IrJson, string schema = SchemaJson)
        {
            var warnings = new List<string>();
            var code = Generator.Generate("Gen", JsonSerializer.Deserialize<Ir>(ir)!, JsonSerializer.Deserialize<Schema>(schema)!, warnings);
            return (code, warnings);
        }

        static Assembly Compile(string code)
        {
            var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Select(p => MetadataReference.CreateFromFile(p)).ToList();
            refs.Add(MetadataReference.CreateFromFile(typeof(SynthigyClient).Assembly.Location));
            var comp = CSharpCompilation.Create("Gen" + Guid.NewGuid().ToString("N"), new[] { CSharpSyntaxTree.ParseText(code) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
            using var ms = new MemoryStream();
            var r = comp.Emit(ms);
            var problems = r.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).Select(d => d.ToString()).ToList();
            Assert.True(r.Success && problems.Count == 0, string.Join("\n", problems) + "\n---\n" + code);
            return Assembly.Load(ms.ToArray());
        }

        static object Api(Assembly asm, SynthigyClient c) => Activator.CreateInstance(asm.GetType("Gen.Api")!, c)!;
        static object Ns(object api, string name) => api.GetType().GetProperty(name)!.GetValue(api)!;

        static object New(Assembly asm, string type, Dictionary<string, object?> props)
        {
            var o = Activator.CreateInstance(asm.GetType("Gen." + type)!)!;
            foreach (var kv in props) o.GetType().GetProperty(kv.Key)!.SetValue(o, kv.Value);
            return o;
        }

        static async Task<object?> Call(object target, string method, params object?[] args)
        {
            var m = target.GetType().GetMethod(method)!;
            var full = args.Concat(Enumerable.Repeat(Type.Missing, m.GetParameters().Length - args.Length)).ToArray();
            var task = (Task)m.Invoke(target, BindingFlags.OptionalParamBinding, null, full, null)!;
            await task;
            return task.GetType().GetProperty("Result")?.GetValue(task);
        }

        static object? Get(object o, string prop) => o.GetType().GetProperty(prop)!.GetValue(o);

        [Fact]
        public async Task OpBuildersRunThroughKeyedExecInKeyOrder()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":true,\"data\":{\"count\":1}},"
                + "{\"ok\":true,\"data\":[{\"title\":\"Blue\",\"plays\":7,\"track_count\":2,\"tracks\":[]}]}]}");
            var c = stub.Client();
            var music = Ns(Api(asm, c), "MusicAlbum");
            var write = New(asm, "MusicAlbumWrite", new() { ["Title"] = "Blue" });
            var syncBuilder = music.GetType().GetMethod("OpSync")!.Invoke(music, new object?[] { write, false })!;
            var listParams = New(asm, "MusicAlbumListParams", new() { ["Min"] = 0L });
            var listBuilder = music.GetType().GetMethod("OpList")!.Invoke(music, new object?[] { listParams })!;

            var result = await c.ExecAsync(new Dictionary<string, object?> { ["w"] = syncBuilder, ["l"] = listBuilder });

            var ops = (JsonArray)stub.Requests[0].Json!["operations"]!;
            Assert.Equal("sync", (string)ops[0]!["op"]!);
            Assert.Equal("xsql", (string)ops[1]!["op"]!);
            Assert.Equal("{\"count\":1}", ((JsonNode)result["w"]!).ToJsonString());
            var rows = (IList)result["l"]!;
            Assert.Equal("Blue", (string)Get(rows[0]!, "Title")!);
        }

        [Fact]
        public void TheGeneratedCodeCompilesWithoutWarnings() => Compile(Gen().Code);

        [Fact]
        public void EveryEntityGetsAReadAndAWriteTypeAndANamespace()
        {
            var asm = Compile(Gen().Code);
            foreach (var t in new[] { "MusicAlbum", "MusicAlbumWrite", "MusicAlbumNs", "MusicTrack", "LinkRecord", "LinkRecordWrite", "Client", "DashboardNs", "Link", "Api", "HomeBatch", "HomeBatchParams" })
                Assert.NotNull(asm.GetType("Gen." + t));
            var api = asm.GetType("Gen.Api")!;
            Assert.NotNull(api.GetProperty("ClientNs"));
            Assert.Equal(typeof(SynthigyClient), api.GetProperty("Client")!.PropertyType);
            Assert.NotNull(asm.GetType("Gen.MusicTrack")!.GetProperty("MusicTrackValue"));
            Assert.NotNull(asm.GetType("Gen.Client")!.GetProperty("N2fa"));
        }

        [Fact]
        public void TheWriteTypeTakesLinksForRelationsAndSkipsReadOnlyAttributes()
        {
            var w = Compile(Gen().Code).GetType("Gen.MusicAlbumWrite")!;
            Assert.Equal(typeof(List<>), w.GetProperty("Tracks")!.PropertyType.GetGenericTypeDefinition());
            Assert.Equal("Link", w.GetProperty("CreatedBy")!.PropertyType.GetGenericArguments()[0].Name);
            Assert.Null(w.GetProperty("Stamp"));
            Assert.Equal(typeof(decimal?), w.GetProperty("Price")!.PropertyType);
            Assert.Equal(typeof(JsonNode), w.GetProperty("Meta")!.PropertyType);
        }

        [Fact]
        public void ResultTypesFollowNullability()
        {
            var t = Compile(Gen().Code).GetType("Gen.MusicAlbumList")!;
            Assert.Equal(typeof(long), t.GetProperty("TrackCount")!.PropertyType);
            Assert.Equal(typeof(long?), t.GetProperty("Plays")!.PropertyType);
            Assert.Equal(typeof(string), t.GetProperty("Title")!.PropertyType);
            Assert.Equal("MusicAlbumListTracks", t.GetProperty("Tracks")!.PropertyType.GetGenericArguments()[0].Name);
        }

        [Fact]
        public async Task ASearchOpSendsItsDocumentAndParamsAndDecodesTyped()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, Stub.Ok("[{\"title\":\"Blue\",\"plays\":7,\"track_count\":2,\"tracks\":[{\"name\":\"a\"}]}]"));
            var p = New(asm, "MusicAlbumListParams", new() { ["Min"] = 5L, ["Tags"] = new List<string> { "x" } });
            var rows = (IList)(await Call(Ns(Api(asm, stub.Client()), "MusicAlbum"), "ListAsync", p, new CallOptions { ActingSession = "u1" }))!;
            var op = stub.Requests[0].Json!["operations"]![0]!;
            Assert.Equal("@search list\nmusic_album (plays > ?min:int)\n  title\n  plays", op["xsql"]!.GetValue<string>());
            Assert.Equal("{\"min\":5,\"tags\":[\"x\"]}", op["params"]!.ToJsonString());
            Assert.Equal("u1", stub.Requests[0].Json!["acting_sid"]!.GetValue<string>());
            Assert.Equal(("Blue", 2L), ((string)Get(rows[0]!, "Title")!, (long)Get(rows[0]!, "TrackCount")!));
            Assert.Equal("a", Get(((IList)Get(rows[0]!, "Tracks")!)[0]!, "Name"));
        }

        [Fact]
        public async Task AGetOpAnswersOneOrNull()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, Stub.Ok("{\"title\":\"Blue\"}")).Reply(200, Stub.Ok("null"));
            var ns = Ns(Api(asm, stub.Client()), "MusicAlbum");
            var p = New(asm, "MusicAlbumByXidParams", new() { ["Xid"] = "m1" });
            Assert.Equal("Blue", Get((await Call(ns, "ByXidAsync", p))!, "Title"));
            Assert.Null(await Call(ns, "ByXidAsync", p));
            Assert.StartsWith("@get by_xid\n", stub.Requests[0].Json!["operations"]![0]!["xsql"]!.GetValue<string>());
        }

        [Fact]
        public async Task AnSqlTemplateOpRunsOnItsNamespace()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, Stub.Ok("[{\"n\":3}]")).Reply(200, Stub.Ok("[{\"x\":1}]"));
            var ns = Ns(Api(asm, stub.Client()), "Dashboard");
            Assert.Equal(3L, Get(((IList)(await Call(ns, "StatsAsync"))!)[0]!, "N"));
            var raw = (IList)(await Call(ns, "RawAsync"))!;
            Assert.Equal(1, ((IDictionary<string, JsonNode?>)raw[0]!)["x"]!.GetValue<int>());
            Assert.Equal("{\"op\":\"sql-template\",\"template\":\"SELECT count(*) AS n FROM {music_album}\",\"params\":[]}", stub.Requests[0].Json!["operations"]![0]!.ToJsonString());
            Assert.Null(asm.GetType("Gen.DashboardNs")!.GetMethod("SyncAsync"));
        }

        [Fact]
        public async Task WritesSendOnlyWhatIsSetAndRelationsAsLinks()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub { Fallback = s => Stub.Response(200, Stub.Ok(s.Body.Contains("\"delete\"") ? "true" : "{\"count\":1}")) };
            var ns = Ns(Api(asm, stub.Client()), "MusicAlbum");
            var link = Activator.CreateInstance(asm.GetType("Gen.Link")!, "t1")!;
            var links = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(link.GetType()))!;
            links.Add(link);
            var data = New(asm, "MusicAlbumWrite", new() { ["Title"] = "Blue", ["Tracks"] = links });
            await Call(ns, "SyncAsync", data);
            await Call(ns, "StackAsync", data);
            var many = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(data.GetType()))!;
            many.Add(data);
            await Call(ns, "SyncManyAsync", many);
            Assert.True((bool)(await Call(ns, "DeleteAsync", "m1"))!);
            Assert.Equal("{\"op\":\"sync\",\"entity\":\"music_album\",\"data\":{\"title\":\"Blue\",\"tracks\":[{\"xid\":\"t1\"}]},\"returning\":false}", stub.Requests[0].Json!["operations"]![0]!.ToJsonString());
            Assert.Equal("stack", stub.Requests[1].Json!["operations"]![0]!["op"]!.GetValue<string>());
            Assert.Single(stub.Requests[2].Json!["operations"]![0]!["data"]!.AsArray());
            Assert.Equal("{\"op\":\"delete\",\"entity\":\"music_album\",\"data\":{\"xid\":\"m1\"}}", stub.Requests[3].Json!["operations"]![0]!.ToJsonString());
        }

        [Fact]
        public async Task ABatchSendsOneRequestAndKeepsEachMembersError()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, "{\"results\":[{\"ok\":true,\"data\":[{\"title\":\"Blue\",\"track_count\":1}]},{\"ok\":false,\"error\":{\"message\":\"no\",\"code\":\"ENTITY_FORBIDDEN\"}},{\"ok\":true,\"data\":{\"title\":\"One\"}}]}");
            var api = Api(asm, stub.Client());
            var p = New(asm, "HomeBatchParams", new() { ["Min"] = 1L, ["Xid"] = "m1" });
            var b = (await Call(api, "HomeAsync", p))!;
            Assert.Single(stub.Requests);
            Assert.Equal(3, stub.Requests[0].Json!["operations"]!.AsArray().Count);
            Assert.Single((IList)Get(b, "List")!);
            Assert.Equal("ENTITY_FORBIDDEN", ((SynthigyException)Get(b, "StatsError")!).Code);
            Assert.Empty((IList)Get(b, "Stats")!);
            Assert.Equal("One", Get(Get(b, "ByXid")!, "Title"));
            Assert.Null(Get(b, "ListError"));
        }

        [Fact]
        public void WatchMethodsExistForWatchedOpsOnly()
        {
            var asm = Compile(Gen().Code);
            Assert.Equal(typeof(Task<QueryWatch>), asm.GetType("Gen.MusicAlbumNs")!.GetMethod("WatchListAsync")!.ReturnType);
            Assert.Null(asm.GetType("Gen.MusicAlbumNs")!.GetMethod("WatchByXidAsync"));
            Assert.Equal(typeof(Task<SqlTemplateWatch>), asm.GetType("Gen.DashboardNs")!.GetMethod("WatchStatsAsync")!.ReturnType);
            Assert.Null(asm.GetType("Gen.DashboardNs")!.GetMethod("WatchRawAsync"));
        }

        [Fact]
        public async Task TheDefaultApiRunsOnTheConnectedClient()
        {
            var asm = Compile(Gen().Code);
            var stub = new Stub().Reply(200, Stub.Ok("[]"));
            SynthigyClient.Connect(new ClientOptions { Endpoint = "http://engine.test", Token = "t", HttpClient = new HttpClient(stub) });
            try
            {
                var api = asm.GetType("Gen.Api")!.GetProperty("Default")!.GetValue(null)!;
                await Call(Ns(api, "Dashboard"), "StatsAsync");
                Assert.Single(stub.Requests);
            }
            finally
            {
                SynthigyClient.Disconnect();
            }
        }

        [Fact]
        public void ClaimGeneratesAndReleaseIsSkipped()
        {
            var ir = IrJson.Replace(@"{""name"":""rename"",", @"{""name"":""grab"",""op"":""claim"",""entity"":""music_album"",""source"":""@claim grab\nmusic_album (limit 1)\n  title"",
           ""params"":[],""result"":{""kind"":""list"",""fields"":[{""key"":""title"",""type"":""string""}]}},
          {""name"":""free"",""op"":""release"",""entity"":""music_album"",""source"":""x""},
          {""name"":""rename"",");
            var (code, warnings) = Gen(ir);
            Assert.NotNull(Compile(code));
            Assert.Contains("GrabAsync(", code);
            Assert.Contains(warnings, w => w.Contains("skipped @release free") && w.Contains("ReleaseAsync"));
            Assert.DoesNotContain("Free", code);
        }

        [Fact]
        public void PurgeReturnsRowsAndSliceReturnsAMap()
        {
            var ir = IrJson.Replace(@"{""name"":""rename"",", @"{""name"":""wipe"",""op"":""purge"",""entity"":""music_album"",""source"":""music_album (plays < 1)\n  title"",
           ""params"":[],""result"":{""kind"":""list"",""fields"":[{""key"":""title"",""type"":""string""}]}},
          {""name"":""cut"",""op"":""slice"",""entity"":""music_album"",""source"":""music_album (plays < 1)\n  tracks"",
           ""params"":[],""result"":{""kind"":""list"",""fields"":[{""key"":""tracks"",""kind"":""relation"",""cardinality"":""many"",""fields"":[]}]}},
          {""name"":""chores"",""batch"":true,""members"":[""wipe"",""cut""]},
          {""name"":""rename"",");
            var (code, _) = Gen(ir);
            var asm = Compile(code);
            var ns = asm.GetType("Gen.MusicAlbumNs")!;
            Assert.Equal(typeof(Task<>).MakeGenericType(typeof(List<>).MakeGenericType(asm.GetType("Gen.MusicAlbumWipe")!)), ns.GetMethod("WipeAsync")!.ReturnType);
            Assert.Equal(typeof(Task<Dictionary<string, bool>>), ns.GetMethod("CutAsync")!.ReturnType);
            Assert.Null(asm.GetType("Gen.MusicAlbumCut"));
            Assert.Equal(typeof(Dictionary<string, bool>), asm.GetType("Gen.ChoresBatch")!.GetProperty("Cut")!.PropertyType);
        }

        [Fact]
        public void MutationOpsAreSkippedWithAWarning()
        {
            var (_, warnings) = Gen();
            Assert.Contains(warnings, w => w.Contains("skipped @sync rename") && w.Contains("MusicAlbum.SyncAsync"));
        }

        [Theory]
        [InlineData("{\"operations\":[{\"name\":\"x\",\"op\":\"\",\"entity\":\"music_album\"}]}", "missing the \"op\" kind")]
        [InlineData("{\"operations\":[{\"name\":\"x\",\"op\":\"aggregate\",\"entity\":\"music_album\"}]}", "unknown op kind")]
        [InlineData("{\"operations\":[{\"name\":\"x\",\"op\":\"sql-template\",\"source\":\"SELECT 1\"}]}", "needs @namespace")]
        [InlineData("{\"operations\":[{\"name\":\"b\",\"batch\":true,\"members\":[\"nope\"]}]}", "unknown/ungenerated op nope")]
        public void ABadIrIsRefusedWithTheReason(string ir, string reason) =>
            Assert.Contains(reason, Assert.Throws<GenException>(() => Gen(ir)).Message);

        [Fact]
        public void AnAmbiguousBatchMemberMustBeQualified()
        {
            const string ir = @"{""operations"":[
              {""name"":""list"",""op"":""search"",""entity"":""music_album"",""source"":""music_album\n  title"",""result"":{""fields"":[{""key"":""title"",""type"":""string""}]}},
              {""name"":""list"",""op"":""search"",""entity"":""music_track"",""source"":""music_track\n  name"",""result"":{""fields"":[{""key"":""name"",""type"":""string""}]}},
              {""name"":""b"",""batch"":true,""members"":[""list""]},
              {""name"":""ok"",""batch"":true,""members"":[""music_album/list"",""music_track/list""]}]}";
            Assert.Contains("ambiguous", Assert.Throws<GenException>(() => Gen(ir)).Message);
            var fixedIr = ir.Replace(@"{""name"":""b"",""batch"":true,""members"":[""list""]},", "");
            var asm = Compile(Gen(fixedIr).Code);
            Assert.NotNull(asm.GetType("Gen.OkBatch")!.GetProperty("MusicAlbumList"));
            Assert.NotNull(asm.GetType("Gen.OkBatch")!.GetProperty("MusicTrackList"));
        }

        [Fact]
        public void AModelWithNoOpsStillCompiles()
        {
            var asm = Compile(Gen("{\"operations\":[]}").Code);
            Assert.NotNull(asm.GetType("Gen.MusicAlbumNs")!.GetMethod("SyncAsync"));
        }

        [Fact]
        public void SourcesWithQuotesAndBackslashesSurviveTheLiteral()
        {
            const string ir = @"{""operations"":[{""name"":""q"",""op"":""sql-template"",""namespace"":""x"",""source"":""SELECT '\""a\\b\""' AS s"",""result"":{""fields"":[]}}]}";
            var asm = Compile(Gen(ir).Code);
            var src = (string)asm.GetType("Gen.XNs")!.GetField("QSource", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert.Equal("SELECT '\"a\\b\"' AS s", src);
        }

        [Theory]
        [InlineData("music_album", "MusicAlbum")]
        [InlineData("movie-rating", "MovieRating")]
        [InlineData("a b", "AB")]
        [InlineData("", "X")]
        public void PascalJoinsParts(string s, string p) => Assert.Equal(p, Generator.Pascal(s));

        [Theory]
        [InlineData("int", "long")]
        [InlineData("float", "double")]
        [InlineData("currency", "decimal")]
        [InlineData("boolean", "bool")]
        [InlineData("timestamp", "string")]
        [InlineData("json", "JsonNode")]
        [InlineData("mystery", "JsonNode")]
        public void TypesMap(string t, string cs) => Assert.Equal(cs, Generator.CsType(t));
    }

    [Collection("env")]
    public class GenCliTests
    {
        static string Dir()
        {
            var d = Path.Combine(Path.GetTempPath(), "gen-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(d, "xsql", "nested"));
            return d;
        }

        static async Task<(int Code, string Out, string Err)> Run(params string[] argv)
        {
            var o = new StringWriter();
            var e = new StringWriter();
            var code = await Program.RunAsync(Synthigy.Gen.Args.Parse(argv), o, e);
            return (code, o.ToString(), e.ToString());
        }

        [Fact]
        public void ReadXsqlRecursesSortedAndKeepsOnlyTheFirstWorkspace()
        {
            var d = Dir();
            File.WriteAllText(Path.Combine(d, "xsql", "b.xsql"), "@workspace w2\n@search b\nmovie\n  xid");
            File.WriteAllText(Path.Combine(d, "xsql", "a.xsql"), "@workspace w1\n@search a\nmovie\n  xid");
            File.WriteAllText(Path.Combine(d, "xsql", "nested", "c.xsql"), "@search c\nmovie\n  xid");
            File.WriteAllText(Path.Combine(d, "xsql", "notes.txt"), "ignored");
            Assert.Equal("@workspace w1\n@search a\nmovie\n  xid\n\n@search b\nmovie\n  xid\n\n@search c\nmovie\n  xid", Program.ReadXsql(Path.Combine(d, "xsql")));
            Assert.Equal(new[] { "a.xsql", "b.xsql", "nested/c.xsql" }, Program.ReadXsqlFiles(Path.Combine(d, "xsql")).Select(f => f.Path));
        }

        [Fact]
        public async Task CheckPassesInSyncAndFailsOnDrift()
        {
            var d = Dir();
            var x = Path.Combine(d, "xsql");
            File.WriteAllText(Path.Combine(x, "a.xsql"), "@search list\nmovie\n  xid\n");
            Assert.Equal(1, (await Run("--check", "--xsql", x)).Code);
            File.WriteAllText(Path.Combine(x, "ops.ir.json"), "{\"operations\":[]}");
            var noHash = await Run("--check", "--xsql", x);
            Assert.Equal(1, noHash.Code);
            Assert.Contains("predates source hashing", noHash.Err);
            File.WriteAllText(Path.Combine(x, "ops.ir.json"), "{\"operations\":[],\"sourceHash\":\"" + Program.SourceHash(Program.ReadXsql(x)) + "\"}");
            var ok = await Run("--check", "--xsql", x);
            Assert.Equal((0, true), (ok.Code, ok.Out.Contains("in sync")));
            File.AppendAllText(Path.Combine(x, "a.xsql"), "  name\n");
            var drift = await Run("--check", "--xsql", x);
            Assert.Equal((1, true), (drift.Code, drift.Err.Contains("sources drifted")));
        }

        [Fact]
        public async Task PullWritesBothSnapshotsWithTheSourceHashThenGenerates()
        {
            var d = Dir();
            var x = Path.Combine(d, "xsql");
            File.WriteAllText(Path.Combine(x, "a.xsql"), "@search list\nmovie\n  title\n");
            var stub = new Stub()
                .Reply(200, "{\"version\":\"1.2.0\",\"entities\":{\"movie\":{\"name\":\"Movie\",\"attributes\":{\"title\":{\"type\":\"string\"}},\"relations\":{}}}}")
                .Reply(200, Stub.Ok("{\"operations\":[{\"name\":\"list\",\"op\":\"search\",\"entity\":\"movie\",\"source\":\"movie\\n  title\",\"result\":{\"fields\":[{\"key\":\"title\",\"type\":\"string\"}]}}]}"));
            Program.Handler = stub;
            try
            {
                Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", "t");
                var r = await Run("--pull", "--endpoint", "http://engine.test", "--xsql", x, "--out", Path.Combine(d, "Gen"));
                Assert.Equal(0, r.Code);
                Assert.Contains("pulled 1 entities @1.2.0, 1 ops", r.Out);
                Assert.Contains("wrote", r.Out);
                Assert.Equal("{\"op\":\"describe\",\"sources\":[{\"path\":\"a.xsql\",\"source\":\"@search list\\nmovie\\n  title\\n\"}]}", stub.Requests[1].Json!["operations"]![0]!.ToJsonString());
                var ir = JsonNode.Parse(File.ReadAllText(Path.Combine(x, "ops.ir.json")))!;
                Assert.Equal(Program.SourceHash(Program.ReadXsql(x)), ir["sourceHash"]!.GetValue<string>());
                Assert.Contains("namespace Gen", File.ReadAllText(Path.Combine(d, "Gen", "Generated.cs")));
            }
            finally
            {
                Program.Handler = null;
                Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", null);
            }
        }

        [Fact]
        public async Task AFailedDescribeNamesWhereAndWhy()
        {
            var d = Dir();
            var x = Path.Combine(d, "xsql");
            File.WriteAllText(Path.Combine(x, "a.xsql"), "@search list\nmovie (\n");
            var stub = new Stub()
                .Reply(200, "{\"entities\":{}}")
                .Reply(200, "{\"results\":[{\"ok\":false,\"error\":{\"message\":\"unexpected end\",\"code\":\"XSQL_PARSE_ERROR\",\"line\":2,\"col\":8,\"hint\":\"close the paren\",\"doc\":\"errors/xsql_parse\"}}]}");
            Program.Handler = stub;
            Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", "t");
            try
            {
                var r = await Run("--pull", "--endpoint", "http://engine.test/", "--xsql", x);
                Assert.Equal(1, r.Code);
                Assert.Contains("pull failed: describe failed: XSQL_PARSE_ERROR: unexpected end\n  at line 2, col 8\n  hint: close the paren\n  docs: http://engine.test/docs/errors/xsql_parse", r.Err.Replace("\r", ""));
                Assert.False(File.Exists(Path.Combine(x, "ops.ir.json")));
            }
            finally
            {
                Program.Handler = null;
                Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", null);
            }
        }

        [Fact]
        public async Task ADriftedIrIsRefreshedAndAnUnreachableEngineSaysSo()
        {
            var d = Dir();
            var x = Path.Combine(d, "xsql");
            File.WriteAllText(Path.Combine(x, "a.xsql"), "@search list\nmovie\n  xid\n");
            File.WriteAllText(Path.Combine(x, "schema.json"), "{\"entities\":{}}");
            File.WriteAllText(Path.Combine(x, "ops.ir.json"), "{\"operations\":[],\"sourceHash\":\"old\"}");
            Program.Handler = new Stub { Fallback = _ => throw new HttpRequestException("connection refused") };
            Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", "t");
            try
            {
                var r = await Run("--endpoint", "http://engine.test", "--xsql", x);
                Assert.Equal(1, r.Code);
                Assert.Contains("refreshing", r.Err);
                Assert.Contains("the .xsql changed since the last pull", r.Err);
            }
            finally
            {
                Program.Handler = null;
                Environment.SetEnvironmentVariable("SYNTHIGY_TOKEN", null);
            }
        }

        [Fact]
        public async Task AnUpToDateSnapshotGeneratesOfflineAndWarnsWhenTheEngineMovedOn()
        {
            var d = Dir();
            var x = Path.Combine(d, "xsql");
            File.WriteAllText(Path.Combine(x, "a.xsql"), "@search list\nmovie\n  xid\n");
            File.WriteAllText(Path.Combine(x, "schema.json"), "{\"entities\":{},\"datasets\":{\"ds1\":{\"deployed-at\":\"2026-01-01T00:00:00Z\"}}}");
            File.WriteAllText(Path.Combine(x, "ops.ir.json"), "{\"operations\":[],\"sourceHash\":\"" + Program.SourceHash(Program.ReadXsql(x)) + "\"}");
            Program.Handler = new Stub { Fallback = s => Stub.Response(200, "{\"datasets\":{\"ds1\":\"2026-02-01T00:00:00Z\"}}") };
            try
            {
                var r = await Run("--endpoint", "http://engine.test", "--xsql", x, "--out", Path.Combine(d, "Out"));
                Assert.Equal(0, r.Code);
                Assert.Contains("is stale against http://engine.test (1 datasets changed", r.Err);
                Assert.Contains("namespace Out", File.ReadAllText(Path.Combine(d, "Out", "Generated.cs")));
                Program.Handler = new Stub { Fallback = s => Stub.Response(200, "{\"datasets\":{\"ds1\":\"2026-01-01T00:00:00.000Z\"}}") };
                Assert.DoesNotContain("stale", (await Run("--endpoint", "http://engine.test", "--xsql", x, "--out", Path.Combine(d, "Out"))).Err);
            }
            finally
            {
                Program.Handler = null;
            }
        }

        [Fact]
        public void AnUnknownFlagShowsTheUsage() =>
            Assert.Equal(Synthigy.Gen.Args.Usage, Assert.Throws<GenException>(() => Synthigy.Gen.Args.Parse(new[] { "--nope" })).Message);
    }
}
