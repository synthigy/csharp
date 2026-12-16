# Changelog

## 0.7.0

### Added
- `HistoryOptions.Seq` for `History.SinceAsync`: rows after a `seq`. Page history by passing the last row's `seq` (0 to start); the engine ends each
  page on a whole change, so no row is skipped or repeated. Needs an engine with `seq` on `since`.

### Breaking
- **Acting is session-only: `ActingAs` is now `ActingSession`, and its value is a session id.** The user is the
  session's, so no user id is passed. `/data` sends `acting_sid` and `/files` sends `X-Acting-Session`; a
  `WatchInterest` carries `ActingSession` (the engine checks the session and that it may read the records when the
  watch subscribes; events then carry no row values, so re-read them with the same `ActingSession`).
  `NOT_TRUSTED` is gone, and the client setting `trusted` no longer exists: any confidential client may act.
  New error codes, category `auth`: `SESSION_NOT_FOUND`, `SESSION_INACTIVE`, `SESSION_CLIENT_MISMATCH`,
  `RECORD_NOT_READABLE`, `USER_TOKEN_FORBIDDEN`, `TARGET_FORBIDDEN`. Needs engine 0.7.0+.
- **`WhoAmIClient.Trusted` is now `MayAct`.**
- **No `CreateSessionAsync`.** A session comes from the login (`LoginUser.Sid`); seeding one needs a SUPERUSER
  client, which belongs in a test or example harness, not the SDK.
- **`NETWORK_ERROR` is `Retryable` only when the request never left** (refused connection, DNS failure, unreachable
  host). A reset after the request was sent is not: the write may have run. The client's own `TIMEOUT` is no longer
  retryable either. The transport exception is the `InnerException`.
- **Watch entity and relation names are posted and matched in the engine's form** (lowercase, separators as `_`):
  `"Movie Rating"` is `movie_rating`, `"Movie -> Actors"` is `movie.actors`.

### Added
- **`CallOptions.EntityOps`** for `WatchQueryAsync` and `WatchQueryXsqlAsync` (default `insert`). `insert, update`
  also catches a row an update brings into the filter; every update on the entity then re-runs the query.
- **`IsClosed` on `QueryWatch` and `SqlTemplateWatch`.**
- **`UNKNOWN_GRANTEE`** (category `validation`): sharing a folder with a user or group that does not exist.
- **`LoginUser.Sid`**, the login session's id, read from the access token.
- **An acting watch may hold no records.** `WatchInterest.ActingSession` alone is a valid interest, so `WatchQueryAsync` under a session opens over an empty result.

### Fixed
- A backfill watch that reconnects again while a replay is still running now replays that second gap too: events from the new connection wait for its `connection/resumed`, and the second replay starts at the last event before the second drop. Before, a live event arriving just ahead of the second `connection/resumed` moved the replay start past the gap.
- An ended acting session can no longer have a finishing backfill slip events in after `session/ended`: the sentinel and the close now happen under one lock.
- **`connection/resumed` comes after the subscription is posted again**, and only to watches open before the
  reconnect; events from the new stream are held until then. It used to come first, so a write made the moment the
  consumer saw it could be lost. A reconnect no longer waits behind a POST stuck on the dropped stream.
- **One deploy announces `schema/changed` once, on every watch** (and every `WatchSchema`). The engine brackets a
  deploy with busy and idle notices and may send several deploy notices inside; each used to fire, and only schema
  watches heard it. A deploy in progress when the stream dropped is announced on reconnect.
- **A backfill replay carries the provenance and the latest value.** Replayed events read `actor`, `request` and
  `scope` from the wire keys, from the latest row, and several writes to one attribute in the gap replay as the last
  one, not the first.
- **Coalescing keeps a record's lifecycle.** An insert followed by updates stays an insert with the merged `After`;
  an event after a delete of the same xid queues after it instead of being dropped.
- **A full buffer drops only live events.** Sentinels and backfill replays no longer count against the buffer size or
  get evicted by it.
- **An entity or relation the engine refuses rejects only the watch that names it.** That watch gets
  `subscription/rejected` and ends (a live query ends with it); the other watches keep running.
- **A row that enters a live query's window is read once more** after the wider subscription is posted, so a write
  made right after it appeared is not missed.
- **A closed live query never reads again**, and a live query ends when its watch does.
- **`session/ended` is no longer lost during a backfill replay.** A session end that came in while a `WatchOptions { Backfill = true }` replay was running was held, then discarded when the end closed the watch, so the stream finished with no `session/ended` (sid and code). It is now delivered at once and is always the last event; a `connection/resumed` from the replay no longer follows it.
- **A held sentinel survives the replay cap.** While a `WatchOptions { Backfill = true }` replay runs, the live events it holds are capped at 1000 and the oldest plain event goes first; `session/ended`, `records/unreadable` and `connection/resumed` stay (they used to be dropped with the rest).
- **A live query narrows to nothing when its result empties.** `WatchQueryAsync` used to keep the old row xids watched after a refresh that returned no rows, so a row that was gone still triggered refetches; it now replaces the interest every refresh, as the JS, Python and Go SDKs do. Inserts are still seen through the entity track.
- **A live query watches its entity under the engine's name.** `WatchQueryAsync("MovieActor")` posted `movie_actor`; the engine's name is `movieactor`, so the entity track named another (or no) entity.
- **A `subscription/rejected` during a reconnect is no longer lost.** A fatal stream error, or a re-post refused by name, while live events were held for `connection/resumed` was held with them and never delivered.
- **`connection/resumed` carries `HeldDropped`**, the number of live events the hold dropped past its cap.
- **A backfill replay no longer delivers a change twice.** A held live event the `/history` replay already covered (same record and txid, or timestamp) is skipped.
- **A backfill replay reads up to an hour past the client clock**, so a client clock behind the engine's no longer cuts off the last changes.
- **A connect timeout (`SocketError.TimedOut`) is a retryable `NETWORK_ERROR`**: the request never left.

## 0.4.1

### Added
- **Record locks (engine 0.5.6+):** `ClaimAsync`, `RenewAsync` and `ReleaseAsync`, with `Ops.Claim` / `Ops.Release`. `@claim` documents generate typed functions; `@release` documents are skipped with a pointer to the client method.
- **Codegen:** `@slice` documents generate a method returning a relation-name-to-boolean map (empty when the engine sends null), also as a `@batch` member; `@purge` generates a list method. Generated claim and purge methods send their own verb.

## 0.4.0

### Breaking
- **`ObserveAsync` is gone; use `Watch`.** It opened its own event stream and posted its own subscription set,
  and the engine kept one set per client, so it overwrote the set every watch shared. For the same loop:
  `await foreach (var ev in client.Watch(new WatchInterest { Records = xids }).Events())`. Its backfill lives on
  as `WatchOptions.Backfill`; `ObserveOptions` and `Descriptor` are gone with it.
- **`SubscribeAsync`, `UnsubscribeAsync`, `SubscribeModelAsync`, `UnsubscribeModelAsync`, `SetSubscriptionsAsync`
  and `ClearSubscriptionsAsync` are internal.** Each replaced the client's whole subscription set behind the watch
  multiplexer's back. Declare interest with `Watch`; `SubscriptionsAsync` still shows what the engine holds.

### Added
- **Each event stream has its own subscription set** (engine 0.5.5+). Every connection gets a fresh stream id
  (`/data/events?stream=…`, also on the `sse/open` event as `Event.Stream`) and each subscription POST names it,
  so two processes on one client id no longer overwrite each other's watches. `SubscriptionsAsync` asks about the
  watch stream when one is open. An older engine ignores the id and keeps one set per client.
- **`Watch(interest, new WatchOptions { Backfill = true })`** replays the record events missed during a reconnect
  from `/history` (asked per watched record, attribute names resolved, marked `FromBackfill`), then emits
  `connection/resumed`.
- **A busy engine is retried for you.** `SERVER_BUSY` (HTTP 503 from an overloaded engine) is resent up to
  3 attempts in all, waiting `Retry-After` (at most 10 s) with ±50% jitter, never past the client's `Timeout`; the cancellation token stops the wait. The request never
  ran, so this is safe for writes too. When all 3 are refused you get the error: category `rate_limit`, retryable.
- First version: client credentials, static, environment and supervised (`synthigy exec`) tokens with a 401
  retry; search, get, sync, stack (one or many), slice, delete, purge, SQL templates, XSQL queries, tree
  reads, exec batches, schema, lint, compile, deployed and runtime model, whoami, deploy, destroy; typed
  reads into your classes (snake_case to PascalCase); `SynthigyException` with the engine's rule, doc,
  entity, attribute and relation; client-minted xids.
- Live updates: `ListenAsync`, `Watch` (one event stream and one subscription set per client, events coalesced per record, `Subscribed`, refusals as
  `subscription/rejected` with the error), `WatchSchema`, and live queries: `WatchQueryAsync`,
  `WatchQueryXsqlAsync`, `WatchSqlTemplateAsync` with typed `List<T>()` / `Value<T>()`.
- Files: put (path or xid, with If-Match), put new, download (range, If-None-Match, versions), zip, info,
  list, search, move, folders with public/cache/link settings, share and access, versions and restore,
  links, URLs, and `ServeAsync` for relaying a file to a browser; acting-as on every call.
- History (get-at, events, diff, timeline, since).
- Onboarding links (`OnboardAsync`, `OnboardCompleteAsync`) and browser login for a confidential client
  (`LoginStartAsync`, `LoginCompleteAsync`, `LoginCancelAsync`, `ILoginStore`, `MemoryLoginStore`).
- `synthigy-gen`, a dotnet tool (`Synthigy.Gen`): pulls the schema and describes the `.xsql` files, keeps the
  snapshots and their source hash, refreshes a stale IR, `--check` for CI, warns when the engine's model moved on,
  and prints a failed describe with its line, column, hint and manual section. Generates entity read and write
  types, typed query, get and SQL template methods, live-query methods for `@watch`, `@batch` methods, and the
  `Api` surface over a given client or the connected one.

### Fixed
- **Live queries re-run on `connection/resumed`.** `WatchQueryAsync`, `WatchQueryXsqlAsync` and
  `WatchSqlTemplateAsync` passed the sentinel on without refreshing, so a dropped connection left them stale until
  the next change.
- A backfilling watch holds the live events that arrive while it replays the gap and delivers them after the
  replayed ones and `connection/resumed` (also when the replay fails), so an older replayed event can't land after
  a newer live one.
- `Subscribed` no longer completes before the engine holds a subscription for the watch: not when a watch
  opened right after the previous one closed the event stream, and not when the union was unchanged while the
  client had no open stream (after `STREAM_NOT_FOUND`).
- `Subscribed` no longer completes while the client is reconnecting: the engine had already dropped the ended
  stream's subscriptions, so a watch opened then waits for the next stream's POST. `ListenAsync` now ends each
  session with an `sse/close` event carrying the ended stream's id (`Event.Stream`); other readers can ignore it.
- `Subscribed` no longer completes from a subscription POST that succeeded after its stream ended: the engine had
  dropped that stream's set, so the watch waits for the next stream's POST.
- A watch opened just as the last one closed keeps the event stream running instead of being left without one
  (its `Subscribed` never completed and it got no events).
- The watch subscription no longer shares the client's local set with the raw subscription calls, which the watch
  union cleared.
- A `SERVER_BUSY` resend only gets what is left of the client's `Timeout`, so the whole call stays within it instead of running to about twice as long.
