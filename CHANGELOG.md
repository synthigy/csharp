# Changelog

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
