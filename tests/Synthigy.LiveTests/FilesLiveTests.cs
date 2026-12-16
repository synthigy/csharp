using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using static Synthigy.LiveTests.Live;

namespace Synthigy.LiveTests
{
    [Collection("live")]
    public class FilesLiveTests
    {
        static readonly HttpClient Browser = new HttpClient();

        static SynthigyClient For(string role, string? keyFormat = null) =>
            Client(Env("SYNTHIGY_FILES_TEST_" + role + "_ID"), Env("SYNTHIGY_FILES_TEST_" + role + "_SECRET"), Env("SYNTHIGY_FILES_TEST_ENDPOINT"), keyFormat);

        static async Task Refused(string step, Func<Task> call, string code, string category = "")
        {
            var e = await Assert.ThrowsAsync<SynthigyException>(call);
            Assert.True(e.Code == code, $"{step}: code {e.Code} ({e.Message}), want {code}");
            if (category != "") Assert.True(e.Category == category, $"{step}: category {e.Category}, want {category}");
        }

        static async Task<(byte[] Bytes, FileDownload D)> Read(FilesApi f, string target, FileOptions? o = null)
        {
            using var d = await f.DownloadAsync(target, o);
            using var ms = new MemoryStream();
            await d.Body.CopyToAsync(ms);
            return (ms.ToArray(), d);
        }

        static async Task<(string Body, HttpResponseMessage R)> Fetch(string url, string? range = null)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (range != null) req.Headers.TryAddWithoutValidation("Range", range);
            var r = await Browser.SendAsync(req);
            return (await r.Content.ReadAsStringAsync(), r);
        }

        static async Task<int> Status(string url)
        {
            using var r = await Browser.GetAsync(url);
            return (int)r.StatusCode;
        }

        static string? Header(HttpResponseMessage r, string name) =>
            r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? string.Join(", ", v) : null;

        static bool Has(Grantees g, string xid) => g.Users.Any(u => u.Xid == xid);

        static MemoryStream Bytes(byte[] b) => new MemoryStream(b);

        static MemoryStream Text(string s) => new MemoryStream(Encoding.UTF8.GetBytes(s));

        [LiveFact("SYNTHIGY_FILES_TEST_ENDPOINT", "SYNTHIGY_FILES_TEST_ADMIN_ID", "SYNTHIGY_FILES_TEST_USER_ID", "SYNTHIGY_FILES_TEST_READER_ID", "SYNTHIGY_FILES_TEST_BFF_ID")]
        public async Task FilesEndToEnd()
        {
            using var admin = For("ADMIN");
            using var user = For("USER");
            using var reader = For("READER");
            using var bff = For("BFF");
            FilesApi af = admin.Files, uf = user.Files, rf = reader.Files, bf = bff.Files;

            var run = "cs-" + Xid.New();
            var top = "/F-" + run + "/";
            var bin = new byte[] { 0x00, 0x01, 0xff, 0x7f, 0x80, 0x00, 0xfe, 0xff, 0x10, 0x20 };
            var next = new byte[] { 0xff, 0x00, 0xaa, 0x55, 0x00 };
            var badJson = new byte[] { 0xff, 0xfe, 0x7b, 0x7d };
            var fileXids = new List<string>();
            var folders = new List<string> { top };
            try
            {
                // 1. admin makes the top folder and shares it.
                Assert.Equal(top, (await af.FolderAsync(top)).Path);
                var userMe = await user.WhoamiAsync();
                var readerMe = await reader.WhoamiAsync();
                foreach (var a in new[] { "write", "read", "delete" })
                    await af.ShareAsync(top, a, new[] { userMe.Xid }, null);
                await af.ShareAsync(top, "read", new[] { readerMe.Xid }, null);
                var acl = await af.AccessAsync(top);
                Assert.True(Has(acl.Write, userMe.Xid) && Has(acl.Delete, userMe.Xid) && Has(acl.Read, readerMe.Xid) && !Has(acl.Write, readerMe.Xid));

                // 2. user puts, replaces and versions.
                var binPath = top + "bin-" + run + ".bin";
                var first = await uf.PutAsync(binPath, Bytes(bin));
                Assert.Equal(bin.Length, first.Size);
                fileXids.Add(first.Xid);
                Assert.Equal(bin, (await Read(uf, binPath)).Bytes);
                var second = await uf.PutAsync(binPath, Bytes(next));
                Assert.Equal(first.Xid, second.Xid);
                Assert.NotEqual(first.Hash, second.Hash);
                await Refused("stale if-match", () => uf.PutAsync(first.Xid, Bytes(bin), new FileOptions { IfMatch = new string('0', 64) }), "FILE_CHANGED", "conflict");
                await Refused("missing folder", () => uf.PutAsync(top + "nope/x.bin", Bytes(bin)), "FOLDER_NOT_FOUND", "not_found");
                await Refused("bad name", () => uf.PutAsync(top + "a\\b", Bytes(bin)), "INVALID_NAME", "validation");

                var vs = new List<FileVersion>();
                for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until; await Task.Delay(500))
                {
                    vs = await uf.VersionsAsync(binPath);
                    if (vs.Count >= 2) break;
                }
                Assert.Equal(2, vs.Count);
                Assert.True(vs[0].Current);
                Assert.Equal(first.Hash, vs[1].Hash);
                Assert.Equal(bin, (await Read(uf, first.Xid, new FileOptions { Version = vs[1].Id })).Bytes);
                Assert.Equal(first.Hash, (await uf.RestoreAsync(binPath, vs[1].Id)).Hash);
                Assert.Equal(bin, (await Read(uf, first.Xid)).Bytes);
                var ranged = await Read(uf, binPath, new FileOptions { Range = (2, 4) });
                Assert.Equal(bin.Skip(2).Take(3).ToArray(), ranged.Bytes);
                Assert.True(ranged.D.Partial);

                var js = await uf.PutAsync(top + "bad-" + run + ".json", Bytes(badJson), new FileOptions { ContentType = "application/json" });
                fileXids.Add(js.Xid);
                Assert.Equal(badJson, (await Read(uf, js.Xid)).Bytes);
                var fi = await uf.InfoAsync(binPath);
                Assert.Equal(first.Xid, fi!.Xid);
                Assert.Equal(top, fi.Folder?.Path);
                Assert.Null(await uf.InfoAsync(top + "missing.bin"));
                var ls = await uf.ListAsync(new FileOptions { Folder = top });
                Assert.Equal(2, ls.Files.Count);
                Assert.Empty(ls.Folders);
                ls = await uf.ListAsync(new FileOptions { Query = "bin-" + run });
                Assert.Equal(first.Xid, Assert.Single(ls.Files).Xid);

                var loose = await uf.PutNewAsync("loose-" + run + ".txt", Text("loose"));
                Assert.Null(loose.Folder);
                fileXids.Add(loose.Xid);
                var twin = await uf.PutNewAsync("loose-" + run + ".txt", Text("twin"));
                Assert.NotEqual(loose.Xid, twin.Xid);
                await uf.DeleteAsync(twin.Xid);
                ls = await uf.ListAsync(new FileOptions { NoFolder = true, Query = "loose-" + run });
                Assert.Equal(loose.Xid, Assert.Single(ls.Files).Xid);

                // 3. user folders and moves.
                await uf.FolderAsync(top + "sub/");
                folders.Add(top + "sub/");
                Assert.Equal(top + "sub2/", (await uf.MoveAsync(top + "sub/", top + "sub2/")).Folder?.Path);
                folders.Add(top + "sub2/");
                Assert.Equal(top + "sub2/", Assert.Single((await uf.ListAsync(new FileOptions { Folder = top })).Folders).Path);
                Assert.Equal(top + "sub2/", (await uf.MoveAsync(first.Xid, top + "sub2/")).File?.Folder?.Path);
                Assert.Equal(top, (await uf.MoveAsync(top + "sub2/bin-" + run + ".bin", top)).File?.Folder?.Path);
                await Refused("move to ROOT", () => uf.MoveAsync(top + "sub2/", "/sub2-" + run + "/"), "FORBIDDEN", "iam");
                await Refused("delete non-empty", () => uf.DeleteAsync(top), "FOLDER_NOT_EMPTY", "conflict");

                // 3b. search and list q.
                var hit = await uf.SearchAsync("F-" + run + " sub2");
                var h = Assert.Single(hit.Results);
                Assert.True(h.Folder != null && h.Path == top + "sub2/" && !hit.Truncated);
                h = Assert.Single((await uf.SearchAsync(run + " bin")).Results);
                Assert.True(h.File?.Xid == first.Xid && h.Path == binPath);
                Assert.Empty((await uf.SearchAsync(".bin F-" + run)).Results);
                var all = await uf.SearchAsync("F-" + run);
                Assert.True(all.Results.Count >= 4 && all.Results[0].Path == top);
                var paged = new List<SearchHit>();
                for (int offset = 0, more = 1; more == 1; offset += 2)
                {
                    var page = await uf.SearchAsync("F-" + run, new FileOptions { Limit = 2, Offset = offset });
                    paged.AddRange(page.Results);
                    more = page.Truncated ? 1 : 0;
                }
                Assert.Equal(all.Results.Count, paged.Count);
                Assert.Equal(top + "sub2/", Assert.Single((await uf.SearchAsync("sub2", new FileOptions { Folder = top })).Results).Path);
                Assert.Equal("", Assert.Single((await uf.SearchAsync("loose-" + run)).Results).Path);
                Assert.Empty((await rf.SearchAsync("loose-" + run)).Results);
                Assert.Empty((await uf.ListAsync(new FileOptions { Folder = top, Query = "%" })).Files);
                Assert.Single((await uf.ListAsync(new FileOptions { Folder = top, Query = "sub" })).Folders);
                await Refused("blank search", () => uf.SearchAsync("  "), "INVALID_QUERY", "validation");

                // 4. reader sees and downloads, may not write.
                var seen = (await rf.ListAsync(new FileOptions { Folder = "/" })).Folders.SingleOrDefault(d => d.Path == top);
                Assert.NotNull(seen);
                Assert.False(seen!.Writable);
                Assert.Equal(bin, (await Read(rf, first.Xid)).Bytes);
                Assert.Null(await rf.InfoAsync(loose.Xid));
                await Refused("reader put", () => rf.PutAsync(top + "r-" + run + ".bin", Bytes(bin)), "FORBIDDEN", "iam");
                await Refused("reader folder", () => rf.FolderAsync(top + "r-" + run + "/"), "FORBIDDEN", "iam");

                // 4b. a client acting through the user's and the reader's sessions.
                async Task<string> Person(string name, string role)
                {
                    var rows = await bff.SearchAsync("User Role", new Args { ["name"] = new Dictionary<string, object?> { ["_eq"] = role } }, Selection.Fields("xid"));
                    var p = await bff.SyncAsync("User", new Dictionary<string, object?>
                    {
                        ["name"] = name + "-" + run, ["active"] = true, ["type"] = "PERSON",
                        ["roles"] = new[] { new Dictionary<string, object?> { ["xid"] = rows[0]["xid"]!.GetValue<string>() } },
                    }, new CallOptions { Returning = true });
                    return p!["xid"]!.GetValue<string>();
                }
                var pUser = await Person("acting-user", "File User");
                var pReader = await Person("acting-reader", "File Reader");
                foreach (var a in new[] { "write", "read", "delete" }) await af.ShareAsync(top, a, new[] { pUser }, null);
                await af.ShareAsync(top, "read", new[] { pReader }, null);
                await Task.Delay(6000);
                var asReader = new FileOptions { ActingSession = await bff.SeedSessionAsync(pReader) };
                var asUser = new FileOptions { ActingSession = await bff.SeedSessionAsync(pUser) };
                Assert.NotNull(await bf.InfoAsync(loose.Xid));
                Assert.Null(await bf.InfoAsync(loose.Xid, asReader));
                Assert.Equal(bin, (await Read(bf, first.Xid, asReader)).Bytes);
                await Refused("bff put as reader", () => bf.PutAsync(top + "bff-r-" + run + ".bin", Bytes(bin), asReader), "FORBIDDEN", "iam");
                var own = await bf.PutAsync(top + "bff-u-" + run + ".bin", Bytes(bin), asUser);
                Assert.Equal(pUser, own.UploadedBy?.Xid);
                await bf.DeleteAsync(own.Xid, asUser);
                await Refused("another client's session", () => af.InfoAsync(first.Xid, asReader), "SESSION_CLIENT_MISMATCH");
                foreach (var x in new[] { pUser, pReader }) await bff.DeleteAsync("User", new Dictionary<string, object?> { ["xid"] = x });

                // 5. links for browsers.
                var notePath = top + "note-" + run + ".txt";
                var note = await uf.PutAsync(notePath, Text("hello"));
                fileXids.Add(note.Xid);
                Assert.Equal(401, await Status(uf.Url(note.Xid)));
                await Refused("user sets public", () => uf.FolderAsync(top, new FileOptions().SetPublic(true)), "ATTRIBUTE_FORBIDDEN", "iam");
                await uf.FolderAsync(top, new FileOptions().SetCache(120));
                var shown = await af.FolderAsync(top, new FileOptions().SetPublic(true));
                Assert.True(shown.Public && shown.Cache == 120 && shown.Settings.Public == true && shown.Settings.CanLink == null);
                foreach (var u in new[] { uf.Url(note.Xid), uf.Url(notePath) })
                {
                    var (body, r) = await Fetch(u);
                    Assert.Equal("hello", body);
                    Assert.Equal("public, max-age=120", Header(r, "Cache-Control"));
                }
                Assert.StartsWith("inline", Header((await Fetch(uf.Url(note.Xid, new FileOptions { Inline = true }))).R, "Content-Disposition"));
                var inner = await af.FolderAsync(top + "inner/");
                Assert.True(inner.Public && inner.Settings.Public == null);
                folders.Add(top + "inner/");
                var secret = await uf.PutAsync(top + "inner/secret-" + run + ".txt", Text("secret"));
                fileXids.Add(secret.Xid);
                Assert.Equal(200, await Status(uf.Url(secret.Xid)));
                await af.FolderAsync(top + "inner/", new FileOptions().SetPublic(false));
                Assert.Equal(401, await Status(uf.Url(secret.Xid)));
                await af.FolderAsync(top + "inner/", new FileOptions().InheritPublic());
                Assert.Equal(200, await Status(uf.Url(secret.Xid)));
                await uf.DeleteAsync(secret.Xid);
                await af.DeleteAsync(top + "inner/");

                using (var served = await uf.ServeAsync(notePath, new Dictionary<string, string> { ["Range"] = "bytes=0-1" }))
                {
                    Assert.Equal(206, served.Status);
                    Assert.Equal("he", await new StreamReader(served.Body).ReadToEndAsync());
                }
                using (var gone = await uf.ServeAsync(top + "gone-" + run + ".txt", new Dictionary<string, string>()))
                    Assert.Equal(404, gone.Status);

                // 5b. download links.
                var shut = await uf.PutAsync(top + "link-" + run + ".txt", Text("linked"));
                fileXids.Add(shut.Xid);
                await af.FolderAsync(top, new FileOptions().SetPublic(false));
                await Refused("links off", () => uf.LinkAsync(shut.Xid), "LINKS_DISABLED", "iam");
                await Refused("user sets can_link", () => uf.FolderAsync(top, new FileOptions().SetCanLink(true)), "ATTRIBUTE_FORBIDDEN", "iam");
                Assert.True((await af.FolderAsync(top, new FileOptions().SetCanLink(true))).CanLink);
                await Refused("reader link", () => rf.LinkAsync(shut.Xid), "FORBIDDEN", "iam");
                await Refused("expires 0", () => uf.LinkAsync(shut.Xid, new FileOptions { LinkExpires = 0 }), "INVALID_EXPIRES", "validation");

                var link = await uf.LinkAsync(shut.Xid, new FileOptions { LinkExpires = 600 });
                Assert.True(link.File == shut.Xid && link.CreatedBy == userMe.Xid && link.Downloads == 0 && !string.IsNullOrEmpty(link.Url));
                var (lb, lr) = await Fetch(link.Url!);
                Assert.Equal("linked", lb);
                Assert.Equal("no-referrer", Header(lr, "Referrer-Policy"));
                var once = await uf.LinkAsync(shut.Xid, new FileOptions { LinkMaxDownloads = 1, Inline = true });
                var (ob, or) = await Fetch(once.Url!, "bytes=1-2");
                Assert.Equal(200, (int)or.StatusCode);
                Assert.Equal("linked", ob);
                Assert.StartsWith("inline", Header(or, "Content-Disposition"));
                Assert.Equal(404, await Status(once.Url!));

                using (var camel = For("USER", "camel"))
                {
                    var cs = (await camel.Files.LinksAsync(shut.Xid)).SingleOrDefault(l => l.Xid == link.Xid);
                    Assert.True(cs != null && cs.CreatedBy == userMe.Xid && cs.MaxDownloads == null, "keyFormat camel links");
                    var ci = await camel.Files.InfoAsync(shut.Xid);
                    Assert.True(ci != null && ci.ContentType != "" && ci.ContentType == shut.ContentType, "keyFormat camel info");
                }

                var mine = await uf.LinksAsync(shut.Xid);
                Assert.Equal(1, mine.Single(l => l.Xid == link.Xid).Downloads);
                Assert.All(mine, l => Assert.True(string.IsNullOrEmpty(l.Url), "the url is shown once"));
                var admins = await af.LinkAsync(shut.Xid);
                Assert.DoesNotContain(await uf.LinksAsync(shut.Xid), l => l.Xid == admins.Xid);
                Assert.Contains(await af.LinksAsync(shut.Xid), l => l.Xid == link.Xid);
                await Refused("unlink other's", () => uf.UnlinkAsync(admins.Xid), "LINK_NOT_FOUND", "not_found");

                await af.FolderAsync(top, new FileOptions().SetCanLink(false));
                Assert.Equal(404, await Status(link.Url!));
                await af.FolderAsync(top, new FileOptions().SetCanLink(true));
                Assert.Equal(200, await Status(link.Url!));
                await uf.UnlinkAsync(link.Xid);
                Assert.Equal(404, await Status(link.Url!));
                await uf.DeleteAsync(shut.Xid);
                Assert.Equal(404, await Status(admins.Url!));
                await af.FolderAsync(top, new FileOptions().SetPublic(true).InheritCanLink());

                // 6. admin moves the subfolder to ROOT and deletes it.
                Assert.Equal("/sub2-" + run + "/", (await af.MoveAsync(top + "sub2/", "/sub2-" + run + "/")).Folder?.Path);
                await af.DeleteAsync("/sub2-" + run + "/");

                // 7. cleanup.
                foreach (var x in fileXids)
                {
                    try { await uf.DeleteAsync(x); } catch (SynthigyException) { }
                    Assert.Null(await uf.InfoAsync(x));
                }
                fileXids.Clear();
                await af.DeleteAsync(top);
                folders.Clear();
            }
            finally
            {
                foreach (var x in fileXids)
                    try { await af.DeleteAsync(x); } catch (SynthigyException) { }
                for (var i = folders.Count - 1; i >= 0; i--)
                    try { await af.DeleteAsync(folders[i]); } catch (SynthigyException) { }
            }
        }
    }
}
