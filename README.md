# Synthigy .NET SDK

A client for Synthigy's `/data` endpoint. Targets .NET 8 and .NET Standard 2.0 (.NET Framework 4.6.2+).

```bash
dotnet add package Synthigy
```

## Quick start

```csharp
using Synthigy;

// Endpoint and identity come from `synthigy exec`.
var client = SynthigyClient.Connect();

var movies = await client.QueryAsync<Movie>(@"
movie (release_year > ?since:int, limit 10)
  xid
  title
  release_year", new Dictionary<string, object?> { ["since"] = 1990 },
    new CallOptions { ActingSession = sid });

public class Movie
{
    public string Xid { get; set; } = "";
    public string Title { get; set; } = "";
    public int ReleaseYear { get; set; }
}
```

Run it with `synthigy exec -- dotnet run`.

Record locks: `ClaimAsync` locks up to `_limit` free matching rows to the caller
and returns them, `RenewAsync` re-claims held rows by xid to extend the lease (a
row missing from the answer is no longer held), `ReleaseAsync` frees them. A lock
guards only the row's own columns: delete, purge and links ignore it.

`SynthigyClient.Connect` installs the process-wide client (`SynthigyClient.Default`); calling it again closes the
previous one. Construct `new SynthigyClient(options)` for tests or a second endpoint, or register one as a
singleton in dependency injection.

## Identity

With no options the client reads `SYNTHIGY_ENDPOINT`, then takes its token from the first of: `Token`,
`ClientId` + `ClientSecret` (client credentials), the supervising parent when `SYNTHIGY_SUPERVISED=1`
(`synthigy exec`), or `SYNTHIGY_TOKEN`. With none it throws `NO_TOKEN`, whose message names the fix.

Act for a user with `CallOptions.ActingSession` (a session id) on any call, from any confidential client; the engine checks the session, so no user id is passed. `LoginUser.Sid` is the login session. A watch carries it in `WatchInterest.ActingSession`. See [Acting for a user](https://github.com/synthigy/core/blob/main/docs/OAUTH.md#acting-for-a-user).

## Errors

Every failure is a `SynthigyException` with `Code`, `Category` (`auth`, `iam`, `validation`, `not_found`,
`conflict`, `rate_limit`, `network`, `internal`) and `Retryable`, plus what the engine sent: `Rule`, `Doc`
(read it at `GET /docs/<Doc>`), `Entity`, `Attribute`, `Relation`, `Hint`, `Line`/`Col`, `RequestId`. A transport failure
(`NETWORK_ERROR`) is retryable only when the request never left (refused connection, DNS, unreachable host): a reset
after send or the client's own timeout may have run the write.

## Code generation

Write your queries in `.xsql` files and get typed methods for them. The engine compiles the queries, so the types
always match what it returns.

```bash
dotnet tool install --global Synthigy.Gen
synthigy exec -- synthigy-gen --xsql ./xsql --out ./Generated
```

The first run (and `--pull`) fetches the schema and describes every `.xsql` under `--xsql` into `xsql/schema.json`
and `xsql/ops.ir.json`; commit those with the `.xsql`. Later runs generate offline, and refresh the IR when a
`.xsql` changed. `--check` is the CI gate: it fails when the sources no longer match the IR, without an engine.

`Generated/Generated.cs` holds a read and a write type per entity, a result type per query, and the `Api` surface:

```csharp
var api = new Api(client);              // or Api.Default after SynthigyClient.Connect()
var albums = await api.MusicAlbum.ListAsync(new MusicAlbumListParams { Min = 5 });
await api.MusicAlbum.SyncAsync(new MusicAlbumWrite { Title = "Blue", Tracks = new() { new Link(trackXid) } });
```

A query marked `@watch` also gets `Watch<Name>Async`; an `@batch` runs its members in one request and keeps each
member's error beside its result.

## Development

No host .NET needed: `scripts/dotnet.sh test tests/Synthigy.Tests` runs the SDK image in Docker.

The live suite (`tests/Synthigy.LiveTests`) runs against an engine you can write to; each test skips until
its variables are set. Put them in an env file and pass it through:

```bash
DOTNET_ENV_FILE=.scratch/live.env scripts/dotnet.sh test tests/Synthigy.LiveTests
```

| Tests | Variables |
|---|---|
| core, watch, codegen | `SYNTHIGY_ENDPOINT`, `SYNTHIGY_CLIENT_ID`, `SYNTHIGY_CLIENT_SECRET` (a SUPERUSER client linked to the Synthigy API; the `movie` model with a few rows) |
| onboarding | `SYNTHIGY_PROVISION_CLIENT_ID`, `SYNTHIGY_PROVISION_CLIENT_SECRET` (User Provisioner, its service user in an owner group) |
| login | `SYNTHIGY_TEST_LOGIN_CLIENT_ID`, `_SECRET`, `_USER`, `_PASSWORD`, `_REDIRECT` (an `authorization_code` client and a password user) |
| live XSQL acting through a session | `SYNTHIGY_RLS_TEST_ENDPOINT`, `_CLIENT_ID`, `_CLIENT_SECRET`, `_OTHER_ID`, `_OTHER_SECRET` (a second such client), `_ALICE`, `_BOB` (project-management@0.2.2 with projects Hiring Plan, owned by alice, and Mobile App, owned by bob with alice a member, seeded from the example seed.json) |
| files | `SYNTHIGY_FILES_TEST_ENDPOINT`, `SYNTHIGY_FILES_TEST_{ADMIN,USER,READER,BFF}_{ID,SECRET}` (File Admin, File User, File Reader, and a SUPERUSER client linked to the Synthigy API) |
