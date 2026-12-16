using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Synthigy
{
    /// <summary>Settings for the file calls; each call uses the ones it knows.</summary>
    public sealed class FileOptions
    {
        public string? ActingSession { get; set; }

        /// <summary>The media type a put stores; omitted, the engine guesses it from the name.</summary>
        public string? ContentType { get; set; }

        /// <summary>A put refuses with FILE_CHANGED unless the stored hash is still this one.</summary>
        public string? IfMatch { get; set; }

        /// <summary>A download answers NotModified, without bytes, while the stored hash is still this one.</summary>
        public string? IfNoneMatch { get; set; }

        /// <summary>Bytes From..To inclusive; a null To reads to the end, a null From with To n reads the last n bytes.</summary>
        public (long? From, long? To)? Range { get; set; }

        /// <summary>A kept version id to download instead of the current bytes.</summary>
        public long? Version { get; set; }

        /// <summary>ListAsync: one folder (path or xid); SearchAsync: below it.</summary>
        public string? Folder { get; set; }

        /// <summary>ListAsync: only files in no folder.</summary>
        public bool NoFolder { get; set; }

        /// <summary>ListAsync: names holding these words in order, any case.</summary>
        public string? Query { get; set; }

        public int? Limit { get; set; }
        public int? Offset { get; set; }

        /// <summary>The file opens in the browser instead of downloading.</summary>
        public bool Inline { get; set; }

        /// <summary>A link's lifetime in seconds: default 3600, at most 7 days.</summary>
        public int? LinkExpires { get; set; }

        public int? LinkMaxDownloads { get; set; }

        internal readonly Dictionary<string, object?> FolderSettings = new Dictionary<string, object?>();

        /// <summary>Files in the folder, and below it unless set there, load without a token.</summary>
        public FileOptions SetPublic(bool v) { FolderSettings["public"] = v; return this; }
        public FileOptions InheritPublic() { FolderSettings["public"] = null; return this; }

        /// <summary>The seconds browsers and CDNs may keep the folder's files.</summary>
        public FileOptions SetCache(int seconds) { FolderSettings["cache"] = seconds; return this; }
        public FileOptions InheritCache() { FolderSettings["cache"] = null; return this; }

        /// <summary>Switches download links on or off for the folder; File Admin only.</summary>
        public FileOptions SetCanLink(bool v) { FolderSettings["can_link"] = v; return this; }
        public FileOptions InheritCanLink() { FolderSettings["can_link"] = null; return this; }
    }

    public sealed class Named
    {
        public string Xid { get; set; } = "";
        public string? Name { get; set; }
        public string? Path { get; set; }
    }

    public sealed class FileInfo
    {
        public string Xid { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }

        /// <summary>The SHA-256 of the bytes, hex; also the download ETag.</summary>
        public string Hash { get; set; } = "";

        public string Status { get; set; } = "";
        public string ContentType { get; set; } = "";
        public string UploadedAt { get; set; } = "";
        public Named? UploadedBy { get; set; }
        public Named? Folder { get; set; }

        /// <summary>The file loads without a token: its folder, or one above, is public.</summary>
        public bool Public { get; set; }
    }

    public sealed class FileVersion
    {
        public long Id { get; set; }
        public string At { get; set; } = "";
        public string By { get; set; } = "";
        public string Hash { get; set; } = "";
        public long Size { get; set; }
        public string ContentType { get; set; } = "";
        public bool Current { get; set; }
    }

    /// <summary>A download in progress; dispose it when done.</summary>
    public sealed class FileDownload : IDisposable
    {
        readonly HttpResponseMessage? response;
        internal FileDownload(HttpResponseMessage? response, Stream body)
        {
            this.response = response;
            Body = body;
        }

        public Stream Body { get; }
        public string ContentType { get; internal set; } = "";

        /// <summary>The byte count of Body, or null when the engine did not say.</summary>
        public long? Length { get; internal set; }

        /// <summary>The ETag: the SHA-256 of the whole file.</summary>
        public string Hash { get; internal set; } = "";

        public bool Partial { get; internal set; }

        /// <summary>IfNoneMatch still matched; Body is empty.</summary>
        public bool NotModified { get; internal set; }

        public void Dispose()
        {
            Body.Dispose();
            response?.Dispose();
        }
    }

    public sealed class FolderSettings
    {
        public bool? Public { get; set; }
        public int? Cache { get; set; }
        public bool? CanLink { get; set; }
    }

    public sealed class Folder
    {
        public string Xid { get; set; } = "";
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";

        /// <summary>The parent folder's xid, empty for the root.</summary>
        public string? Parent { get; set; }

        public bool Writable { get; set; }
        public bool Public { get; set; }
        public int? Cache { get; set; }
        public bool CanLink { get; set; }

        /// <summary>What is set on this folder itself; null inherits.</summary>
        public FolderSettings Settings { get; set; } = new FolderSettings();
    }

    /// <summary>A download link: it loads the file without signing in.</summary>
    public sealed class FileLink
    {
        public string Xid { get; set; } = "";
        public string File { get; set; } = "";
        public string CreatedBy { get; set; } = "";
        public string ExpiresAt { get; set; } = "";
        public int? MaxDownloads { get; set; }
        public int Downloads { get; set; }
        public bool Inline { get; set; }

        /// <summary>Set only on the link LinkAsync just made; it cannot be read back.</summary>
        public string? Url { get; set; }
    }

    public sealed class Listing
    {
        public List<FileInfo> Files { get; set; } = new List<FileInfo>();
        public List<Folder> Folders { get; set; } = new List<Folder>();
    }

    /// <summary>One search result, a file or a folder; Path is empty for a file in no folder or one you cannot see.</summary>
    public sealed class SearchHit
    {
        public FileInfo? File { get; set; }
        public Folder? Folder { get; set; }
        public string Path { get; set; } = "";
    }

    public sealed class SearchResults
    {
        public List<SearchHit> Results { get; set; } = new List<SearchHit>();

        /// <summary>More results follow this page.</summary>
        public bool Truncated { get; set; }
    }

    public sealed class Grantees
    {
        public List<Named> Users { get; set; } = new List<Named>();
        public List<Named> Groups { get; set; } = new List<Named>();
    }

    public sealed class FolderAccess
    {
        public Grantees Read { get; set; } = new Grantees();
        public Grantees Write { get; set; } = new Grantees();
        public Grantees Delete { get; set; } = new Grantees();
    }

    /// <summary>What ServeAsync relays to a browser: status, headers and the bytes.</summary>
    public sealed class ServedFile : IDisposable
    {
        readonly HttpResponseMessage? response;
        internal ServedFile(HttpResponseMessage? response, int status, Dictionary<string, string> headers, Stream body)
        {
            this.response = response;
            Status = status;
            Headers = headers;
            Body = body;
        }

        public int Status { get; }
        public IReadOnlyDictionary<string, string> Headers { get; }
        public Stream Body { get; }

        public void Dispose()
        {
            Body.Dispose();
            response?.Dispose();
        }
    }

    /// <summary>Stores, reads and shares files; a file is named by its path ("/site/logo.png") or xid, a folder by its path ("/site/").</summary>
    public sealed class FilesApi
    {
        static readonly string[] ServedHeaders = { "Content-Type", "Content-Length", "Content-Range", "Accept-Ranges", "ETag",
            "Content-Disposition", "Cache-Control", "X-Content-Type-Options", "Content-Security-Policy" };

        readonly SynthigyClient c;
        internal FilesApi(SynthigyClient c) => this.c = c;

        static bool IsPath(string r) => r.StartsWith("/");
        static bool IsFolderPath(string r) => IsPath(r) && r.EndsWith("/");
        static string XidPath(string xid) => "/" + Uri.EscapeDataString(xid);

        static (string Path, string Query) FileAt(string r, string tail) =>
            IsPath(r) ? (tail, "path=" + Uri.EscapeDataString(r)) : (XidPath(r) + tail, "");

        static (string Path, string Query) FolderAt(string r, string tail) =>
            IsPath(r) ? ("/folders" + tail, "path=" + Uri.EscapeDataString(r)) : ("/folders" + XidPath(r) + tail, "");

        string At(string path, string query) => c.Endpoint + "/files" + path + (query == "" ? "" : "?" + query);

        static string Q(params (string Key, string? Value)[] pairs) =>
            string.Join("&", pairs.Where(p => p.Value != null).Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value!)));

        static string And(string a, string b) => a == "" ? b : b == "" ? a : a + "&" + b;

        /// <summary>Sends one /files request and maps a refusal; the caller disposes a returned response.</summary>
        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Func<HttpContent?> content, Dictionary<string, string>? headers,
            string? actingAs, CancellationToken ct, bool streaming, bool replayable = true)
        {
            var resp = await c.SendAsync(() =>
            {
                var req = new HttpRequestMessage(method, url) { Content = content() };
                foreach (var h in headers ?? new Dictionary<string, string>())
                    if (!req.Headers.TryAddWithoutValidation(h.Key, h.Value)) req.Content?.Headers.TryAddWithoutValidation(h.Key, h.Value);
                if (!string.IsNullOrEmpty(actingAs)) req.Headers.TryAddWithoutValidation("X-Acting-Session", actingAs);
                return req;
            }, ct, streaming, replayable).ConfigureAwait(false);
            var status = (int)resp.StatusCode;
            if (status < 300 || status == 304) return resp;
            using (resp)
            {
                var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                var rid = SynthigyClient.RequestIdOf(resp);
                var se = ServerError.Parse(raw);
                if ((se != null && se.Code == "NOT_FOUND") || (se == null && status == 404))
                    throw new SynthigyException("Files are not available on this server: is the files module running?", "FILES_UNAVAILABLE") { Status = status, RequestId = rid };
                if (se != null) throw SynthigyException.FromServer(se, status, rid);
                throw SynthigyException.Http(raw, status, "Files request failed", rid);
            }
        }

        async Task<T?> JsonAsync<T>(HttpMethod method, string path, string query, object? payload, FileOptions? o, CancellationToken ct)
        {
            var json = payload == null ? null : Json.Serialize(payload);
            using var resp = await SendAsync(method, At(path, query),
                () => json == null ? null : new StringContent(json, Encoding.UTF8, "application/json"), null, o?.ActingSession, ct, streaming: false).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return typeof(T) == typeof(object) || raw == "" ? default : Json.Decode<T>(Json.Parse(raw, "files response"));
        }

        async Task<FileInfo> WriteAsync(HttpMethod method, string path, string query, Stream? body, FileOptions? o, CancellationToken ct)
        {
            if (o?.ContentType != null && o.ContentType.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
                throw new SynthigyException("a form-encoded body is parsed as a form, not stored: send the bytes with their own type", "UNSUPPORTED_MEDIA_TYPE");
            var stream = body ?? new MemoryStream();
            var start = stream.CanSeek ? stream.Position : 0;
            var headers = new Dictionary<string, string>();
            if (!string.IsNullOrEmpty(o?.IfMatch)) headers["If-Match"] = "\"" + o!.IfMatch + "\"";
            using var resp = await SendAsync(method, At(path, query), () =>
            {
                if (stream.CanSeek) stream.Position = start;
                var content = new StreamContent(new KeepOpen(stream));
                if (stream.CanSeek) content.Headers.ContentLength = stream.Length - start;
                if (!string.IsNullOrEmpty(o?.ContentType)) content.Headers.TryAddWithoutValidation("Content-Type", o!.ContentType);
                return content;
            }, headers, o?.ActingSession, ct, streaming: true, replayable: stream.CanSeek).ConfigureAwait(false);
            var raw = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return Json.Decode<FileInfo>(Json.Parse(raw, "file")) ?? new FileInfo();
        }

        /// <summary>Stores the bytes: a path creates or replaces that file (its folder must exist), an xid replaces that file; a seekable body survives a token refresh.</summary>
        public Task<FileInfo> PutAsync(string target, Stream body, FileOptions? o = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(target)) throw new SynthigyException("put takes a path or an xid; PutNewAsync makes a file in no folder", "INVALID_PATH");
            var (path, query) = FileAt(target, "");
            return WriteAsync(HttpMethod.Put, path, query, body, o, ct);
        }

        /// <summary>Stores the bytes as a new file in no folder; a second call makes another file.</summary>
        public Task<FileInfo> PutNewAsync(string name, Stream body, FileOptions? o = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(name)) throw new SynthigyException("PutNewAsync needs a name", "NAME_REQUIRED");
            return WriteAsync(HttpMethod.Post, "", Q(("name", name)), body, o, ct);
        }

        /// <summary>Opens a file's bytes; bound by the cancellation token alone, not the client timeout.</summary>
        public async Task<FileDownload> DownloadAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var headers = new Dictionary<string, string>();
            if (o?.Range is { } r) headers["Range"] = "bytes=" + r.From + "-" + r.To;
            if (!string.IsNullOrEmpty(o?.IfNoneMatch)) headers["If-None-Match"] = "\"" + o!.IfNoneMatch + "\"";
            var (path, query) = FileAt(target, "");
            if (o?.Version is long v)
            {
                path = XidPath(await XidAtAsync(target, o, ct).ConfigureAwait(false)) + "/versions/" + v;
                query = "";
            }
            var resp = await SendAsync(HttpMethod.Get, At(path, query), () => null, headers, o?.ActingSession, ct, streaming: true).ConfigureAwait(false);
            var etag = resp.Headers.ETag?.Tag?.Trim('"') ?? "";
            if (resp.StatusCode == HttpStatusCode.NotModified)
            {
                resp.Dispose();
                return new FileDownload(null, new MemoryStream()) { NotModified = true, Length = 0, Hash = etag != "" ? etag : o?.IfNoneMatch ?? "" };
            }
            return new FileDownload(resp, await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                ContentType = resp.Content.Headers.ContentType?.ToString() ?? "",
                Length = resp.Content.Headers.ContentLength,
                Hash = etag,
                Partial = resp.StatusCode == HttpStatusCode.PartialContent,
            };
        }

        /// <summary>One zip of files and of everything inside folders, read as you; what you cannot read is listed in its _skipped.txt.</summary>
        public async Task<FileDownload> ZipAsync(IEnumerable<string>? files, IEnumerable<string>? folders, FileOptions? o = null, CancellationToken ct = default)
        {
            var json = Json.Serialize(new Dictionary<string, object?> { ["files"] = files?.ToList() ?? new List<string>(), ["folders"] = folders?.ToList() ?? new List<string>() });
            var resp = await SendAsync(HttpMethod.Post, At("/zip", ""), () => new StringContent(json, Encoding.UTF8, "application/json"), null, o?.ActingSession, ct, streaming: true).ConfigureAwait(false);
            return new FileDownload(resp, await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
            {
                ContentType = resp.Content.Headers.ContentType?.ToString() ?? "",
                Length = resp.Content.Headers.ContentLength,
            };
        }

        /// <summary>The file, or null when it is not there or you cannot see it.</summary>
        public async Task<FileInfo?> InfoAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var (path, query) = FileAt(target, "/info");
            try
            {
                return await JsonAsync<FileInfo>(HttpMethod.Get, path, query, null, o, ct).ConfigureAwait(false);
            }
            catch (SynthigyException e) when (e.Code == "FILE_NOT_FOUND" || e.Code == "FOLDER_NOT_FOUND")
            {
                return null;
            }
        }

        /// <summary>A folder's files and subfolders (Folder), the files in no folder (NoFolder), or every file you can see, newest first.</summary>
        public async Task<Listing> ListAsync(FileOptions? o = null, CancellationToken ct = default)
        {
            var query = Q(("q", Pick(o?.Query)), ("limit", o?.Limit?.ToString()), ("offset", o?.Offset?.ToString()),
                ("folderless", o?.NoFolder == true ? "true" : null), ("folder", o?.NoFolder == true ? null : Pick(o?.Folder)));
            var files = await JsonAsync<Listing>(HttpMethod.Get, "", query, null, o, ct).ConfigureAwait(false) ?? new Listing();
            var out_ = new Listing { Files = files.Files ?? new List<FileInfo>() };
            if (o?.NoFolder == true || string.IsNullOrEmpty(o?.Folder)) return out_;
            var folders = await JsonAsync<Listing>(HttpMethod.Get, "/folders", Q(("parent", o!.Folder)), null, o, ct).ConfigureAwait(false);
            var words = (o.Query ?? "").ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            out_.Folders = (folders?.Folders ?? new List<Folder>()).Where(d => HoldsInOrder(d.Name.ToLowerInvariant(), words)).ToList();
            return out_;
        }

        static bool HoldsInOrder(string s, string[] words)
        {
            foreach (var w in words)
            {
                var i = s.IndexOf(w, StringComparison.Ordinal);
                if (i < 0) return false;
                s = s.Substring(i + w.Length);
            }
            return true;
        }

        /// <summary>Folders and files whose paths hold the words of q in order, shortest path first.</summary>
        public async Task<SearchResults> SearchAsync(string q, FileOptions? o = null, CancellationToken ct = default)
        {
            var query = Q(("q", q), ("folder", Pick(o?.Folder)), ("limit", o?.Limit?.ToString()), ("offset", o?.Offset?.ToString()));
            var raw = await JsonAsync<JsonObject>(HttpMethod.Get, "/search", query, null, o, ct).ConfigureAwait(false) ?? new JsonObject();
            var hits = (raw["results"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Select(h => new SearchHit
            {
                Path = Event.Str(h, "path"),
                Folder = Event.Str(h, "type") == "folder" ? Json.Decode<Folder>(h) : null,
                File = Event.Str(h, "type") == "folder" ? null : Json.Decode<FileInfo>(h),
            }).ToList();
            return new SearchResults { Results = hits, Truncated = (raw["truncated"] as JsonValue)?.TryGetValue<bool>(out var t) == true && t };
        }

        /// <summary>Deletes a file, or an empty folder (a path ending in /); a file's bytes are kept for the grace period.</summary>
        public Task DeleteAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var (path, query) = IsFolderPath(target) ? FolderAt(target, "") : FileAt(target, "");
            return JsonAsync<object>(HttpMethod.Delete, path, query, null, o, ct);
        }

        /// <summary>Where a file loads from, without a request; without a token it loads only from a public folder.</summary>
        public string Url(string target, FileOptions? o = null)
        {
            var u = IsPath(target)
                ? c.Endpoint + "/files/path" + string.Join("/", target.Split('/').Select(Uri.EscapeDataString))
                : c.Endpoint + "/files" + XidPath(target);
            return o?.Inline == true ? u + "?disposition=inline" : u;
        }

        /// <summary>Renames or moves: a file to a new path, or into a folder when the path ends in /; a folder to its new path. One of the answers is set.</summary>
        public async Task<(FileInfo? File, Folder? Folder)> MoveAsync(string from, string to, FileOptions? o = null, CancellationToken ct = default)
        {
            if (!IsPath(to)) throw new SynthigyException("move takes the new path, for example /site/brand/logo.png", "INVALID_PATH");
            if (IsFolderPath(from))
            {
                var parts = to.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) throw new SynthigyException("a folder moves to a path like /archive/2026/", "INVALID_PATH");
                var parent = parts.Length > 1 ? "/" + string.Join("/", parts.Take(parts.Length - 1)) + "/" : "/";
                var (fp, fq) = FolderAt(from, "");
                var folder = await JsonAsync<Folder>(new HttpMethod("PATCH"), fp, fq, new Dictionary<string, object?> { ["name"] = parts.Last(), ["parent"] = parent }, o, ct).ConfigureAwait(false);
                return (null, folder);
            }
            var payload = new Dictionary<string, object?> { ["folder"] = to };
            if (!to.EndsWith("/"))
            {
                var cut = to.LastIndexOf('/');
                payload = new Dictionary<string, object?> { ["folder"] = to.Substring(0, cut + 1), ["name"] = to.Substring(cut + 1) };
            }
            var (p, q) = FileAt(from, "");
            return (await JsonAsync<FileInfo>(new HttpMethod("PATCH"), p, q, payload, o, ct).ConfigureAwait(false), null);
        }

        /// <summary>The folder at path, made with every missing folder above it; the Set/Inherit options change its settings.</summary>
        public async Task<Folder> FolderAsync(string path, FileOptions? o = null, CancellationToken ct = default) =>
            await JsonAsync<Folder>(HttpMethod.Put, "/folders", Q(("path", path)), o?.FolderSettings ?? new Dictionary<string, object?>(), o, ct).ConfigureAwait(false) ?? new Folder();

        /// <summary>Gives users and groups (xids) "read", "write" or "delete" on a folder.</summary>
        public Task ShareAsync(string folder, string access, IEnumerable<string>? users, IEnumerable<string>? groups, FileOptions? o = null, CancellationToken ct = default) =>
            ShareAsync(folder, "/share", access, users, groups, o, ct);

        public Task UnshareAsync(string folder, string access, IEnumerable<string>? users, IEnumerable<string>? groups, FileOptions? o = null, CancellationToken ct = default) =>
            ShareAsync(folder, "/unshare", access, users, groups, o, ct);

        Task ShareAsync(string folder, string tail, string access, IEnumerable<string>? users, IEnumerable<string>? groups, FileOptions? o, CancellationToken ct)
        {
            var (path, query) = FolderAt(folder, tail);
            return JsonAsync<object>(HttpMethod.Post, path, query, new Dictionary<string, object?>
            {
                ["access"] = access, ["users"] = users?.ToList() ?? new List<string>(), ["groups"] = groups?.ToList() ?? new List<string>(),
            }, o, ct);
        }

        /// <summary>Who holds read, write and delete on a folder.</summary>
        public async Task<FolderAccess> AccessAsync(string folder, FileOptions? o = null, CancellationToken ct = default)
        {
            var (path, query) = FolderAt(folder, "/access");
            return await JsonAsync<FolderAccess>(HttpMethod.Get, path, query, null, o, ct).ConfigureAwait(false) ?? new FolderAccess();
        }

        /// <summary>The kept versions of a file, newest first.</summary>
        public async Task<List<FileVersion>> VersionsAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var xid = await XidAtAsync(target, o, ct).ConfigureAwait(false);
            var raw = await JsonAsync<JsonObject>(HttpMethod.Get, XidPath(xid) + "/versions", "", null, o, ct).ConfigureAwait(false);
            return Json.Decode<List<FileVersion>>(raw?["versions"]) ?? new List<FileVersion>();
        }

        /// <summary>Makes a kept version current again; no bytes are copied.</summary>
        public async Task<FileInfo> RestoreAsync(string target, long id, FileOptions? o = null, CancellationToken ct = default)
        {
            var xid = await XidAtAsync(target, o, ct).ConfigureAwait(false);
            return await JsonAsync<FileInfo>(HttpMethod.Post, XidPath(xid) + "/versions/" + id + "/restore", "", null, o, ct).ConfigureAwait(false) ?? new FileInfo();
        }

        /// <summary>Makes a download link for a file in a folder where links are on; its Url is shown only now.</summary>
        public async Task<FileLink> LinkAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var xid = await XidAtAsync(target, o, ct).ConfigureAwait(false);
            var payload = new Dictionary<string, object?>();
            if (o?.LinkExpires != null) payload["expires"] = o.LinkExpires;
            if (o?.LinkMaxDownloads != null) payload["max_downloads"] = o.LinkMaxDownloads;
            if (o?.Inline == true) payload["inline"] = true;
            return await JsonAsync<FileLink>(HttpMethod.Post, XidPath(xid) + "/links", "", payload, o, ct).ConfigureAwait(false) ?? new FileLink();
        }

        /// <summary>The file's live links you can see: your own, or all of them for File Admin.</summary>
        public async Task<List<FileLink>> LinksAsync(string target, FileOptions? o = null, CancellationToken ct = default)
        {
            var xid = await XidAtAsync(target, o, ct).ConfigureAwait(false);
            var raw = await JsonAsync<JsonObject>(HttpMethod.Get, XidPath(xid) + "/links", "", null, o, ct).ConfigureAwait(false);
            return Json.Decode<List<FileLink>>(raw?["links"]) ?? new List<FileLink>();
        }

        /// <summary>Ends a link at once, on every engine.</summary>
        public Task UnlinkAsync(string link, FileOptions? o = null, CancellationToken ct = default) =>
            JsonAsync<object>(HttpMethod.Delete, "/links" + XidPath(link), "", null, o, ct);

        /// <summary>Answers a browser's request with a file: Range, If-None-Match and If-Range pass through, a refusal is the engine's own answer.</summary>
        public async Task<ServedFile> ServeAsync(string target, IReadOnlyDictionary<string, string> requestHeaders, bool head = false, FileOptions? o = null, CancellationToken ct = default)
        {
            var headers = new Dictionary<string, string>();
            foreach (var k in new[] { "Range", "If-None-Match", "If-Range" })
            {
                var v = requestHeaders.FirstOrDefault(h => string.Equals(h.Key, k, StringComparison.OrdinalIgnoreCase)).Value;
                if (!string.IsNullOrEmpty(v)) headers[k] = v;
            }
            var (path, query) = FileAt(target, "");
            if (o?.Inline == true) query = And(query, "disposition=inline");
            HttpResponseMessage resp;
            try
            {
                resp = await c.SendAsync(() =>
                {
                    var req = new HttpRequestMessage(head ? HttpMethod.Head : HttpMethod.Get, At(path, query));
                    foreach (var h in headers) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    if (!string.IsNullOrEmpty(o?.ActingSession)) req.Headers.TryAddWithoutValidation("X-Acting-Session", o!.ActingSession);
                    return req;
                }, ct, streaming: true).ConfigureAwait(false);
            }
            catch (SynthigyException e)
            {
                var status = e.Status != 0 ? e.Status : 502;
                return new ServedFile(null, status, new Dictionary<string, string> { ["Content-Type"] = "text/plain; charset=utf-8" },
                    new MemoryStream(Encoding.UTF8.GetBytes(((HttpStatusCode)status).ToString())));
            }
            var out_ = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var k in ServedHeaders)
            {
                if (resp.Headers.TryGetValues(k, out var hv) || resp.Content.Headers.TryGetValues(k, out hv)) out_[k] = string.Join(", ", hv);
            }
            var body = head ? new MemoryStream() : await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
            return new ServedFile(resp, (int)resp.StatusCode, out_, body);
        }

        async Task<string> XidAtAsync(string target, FileOptions? o, CancellationToken ct)
        {
            if (!IsPath(target)) return target;
            var fi = await InfoAsync(target, o, ct).ConfigureAwait(false);
            return fi?.Xid ?? throw new SynthigyException("No such file: " + target, "FILE_NOT_FOUND") { Status = 404 };
        }

        static string? Pick(string? s) => string.IsNullOrEmpty(s) ? null : s;

        sealed class KeepOpen : Stream
        {
            readonly Stream inner;
            public KeepOpen(Stream inner) => this.inner = inner;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => inner.Length;
            public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => inner.ReadAsync(buffer, offset, count, ct);
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    public sealed partial class SynthigyClient
    {
        public FilesApi Files => new FilesApi(this);
    }
}
