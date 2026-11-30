# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build / Run / Test

Solution file is `MusicDataApi.slnx` (the new XML solution format — use `dotnet` CLI, not `*.sln`).

```bash
rtk dotnet restore MusicDataApi.slnx
rtk dotnet build MusicDataApi.slnx -c Release
rtk dotnet run --project MusicDataApi/MusicData.Api.csproj
rtk dotnet test MusicData.Tests/MusicData.Tests.csproj
rtk dotnet test MusicData.Tests/MusicData.Tests.csproj --filter "FullyQualifiedName~GetArtistByNameTests"   # single class / test
```

Tests live in `MusicData.Tests` (xUnit 2 + NSubstitute + `WebApplicationFactory`), mirroring the layer folders (`Api/E2E`, `Application`, `Infrastructure`, `Shared`). The test project is excluded from the Debug solution build (`Build Project="false"` in the `.slnx`), so build/run it explicitly as above.

E2E tests use `MusicDataApiFactory` (`Api/E2E`): environment `Testing`, in-memory LiteDB (`:memory:`), fixed API key, every external service `Enabled=false`, and `IMusicAggregator` / `ILyricsAggregator` / `IMusicBrainzLookup` replaced with NSubstitute stubs. New E2E tests should go through this factory rather than hitting real providers.

Docker (the `docker-compose.dcproj` is the VS launch profile, real compose lives in the root):

```bash
docker compose up --build           # builds MusicDataApi/Dockerfile
```

The `MusicDataApi/MusicDataApi.http` file contains live request samples for every endpoint — use it to smoke-test instead of writing curl by hand. `docs/audit-2026-05-01.html` is the architecture audit that drove the P0–P2 refactors (commit messages reference its IDs, e.g. "P2-16").

## Target framework

All projects target **net11.0** with `Nullable` and `ImplicitUsings` enabled. Don't downgrade. Package versions are pinned to 11.x — keep them in sync across projects when adding references.

## Architecture

Clean-architecture layout, dependencies flow inward (Api → Application → Domain; Infrastructure → Application/Domain):

- **MusicData.Domain** — Plain POCO entities (`ArtistEntity`, `AlbumEntity`, `LyricsEntity`). No dependencies.
- **MusicData.Application** — Feature handlers (`Features/{Albums,Artists,Lyrics}/Get*.cs`), DTOs, repository/service interfaces, AutoMapper-free hand-written mappers in `Mappers/`.
- **MusicData.Infrastructure** — LiteDB repositories, external HTTP service clients, aggregators, rate limiting, key-based locking, API-key auth. Most types are `internal`; tests reach them via the Api/DI surface.
- **MusicDataApi** (`MusicData.Api.csproj`) — Minimal-API endpoints, `Program.cs` wiring.
- **MusicData.Shared** — Cross-cutting: `Telemetry.cs` (ActivitySource + Meter named `"MusicDataApi"`), `Levenshtein`, request/response contracts.

Each layer has a `ConfigureServices.cs` exposing extension methods on `IServiceCollection` (`AddFeatures`, `AddDataContext`, `AddServices`, `AddTelemetry`, `AddApiAuthentication`, `AddIpRateLimiting`). `Program.cs` is intentionally thin and just calls these.

### Feature handler pattern

Every use case is a sealed class implementing a one-method `IGet*` interface (e.g. `IGetArtistByName.HandleAsync`) and **deriving from `Features/Common/CachedReadHandler<TKey, TDto, TEntity>`**. Handlers are `AddScoped`-registered in `MusicData.Application/ConfigureServices.cs`. New use cases must follow this shape — don't introduce MediatR or a generic dispatcher. Reference: `Features/Artists/GetArtistByName.cs`.

### Cache-aside flow (implemented once, in `CachedReadHandler.HandleAsync`)

Subclasses only supply the hooks (`GetCachedEntity`, `FetchAsync`, `MapToDto`, `Persist`, `MakeLockKey`, optional `IsValid` / `OnNotFound`). The base class does:

1. `IsValid` check, then repository lookup — hit sets `dto.Origin = "Cache"`, `Telemetry.Requests` `result=cache`.
2. On miss, take a per-key lock (`IKeyedLocker`, key like `artist:byname:<lowercased>`), **re-check the cache** (double-checked locking to stop concurrent duplicate external fan-outs), then call the aggregator via `FetchAsync`.
3. Hit: `Persist` (repository `Add`), `result=external`. Miss: `OnNotFound`, `result=not_found`, return null.

Cached rows expire (`LiteDbRepository.TimeToLive`: 30 days; lyrics negative markers 1 day) and older `SchemaVersion` rows count as misses. A DTO with `IsPartial = true` (a secondary provider failed while merging) **is persisted, flagged `IsPartial` on the entity, with a short TTL** (`LiteDbRepository.PartialTimeToLive`, 1 hour) so the missing data is retried soon without disabling the cache. A negative-cache entity must override `IsNegativeHit` so it is answered as null, not mapped to a DTO.

**By-name keys vs canonical names:** artists/albums are stored under the MusicBrainz name and MBID (`MusicAggregator` overrides the merged `Name`/`MusicBrainzID` with MusicBrainz's, LastFm's spelling never wins). When the queried name differs ("Beatles" → "The Beatles"), the by-name handler's `Persist(key, dto)` adds the lower-cased queried name to the entity's `Aliases`; `GetByName` matches `Name` first, then `Aliases`, and the repository keeps existing aliases when a row is overwritten (`MergeExisting`). Aliases are client-driven, so `MusicData.Shared/NameAliases` normalizes them (trim, lower-case, collapsed whitespace), refuses anything over 255 chars and caps a row at the 20 most recent.

Persistence and cache lookup stay on the **handler**, not inside the aggregator. Don't push caching into the aggregator or the repository. Don't re-implement the flow in a handler — override the hooks.

### Aggregator pattern

`MusicAggregator` and `LyricsAggregator` both derive from `Infrastructure/Services/RateLimitedAggregator<TService>`. Its `RunAllSafeAsync` fans out concurrently to every registered `IMusicService` / `ILyricsService` (`Task.WhenAll`), waits on each service's token bucket first, swallows per-service exceptions (recorded as `result=error` on `musicdata.external_calls`) and returns the non-null results. The aggregators then merge field-by-field with `FirstNonEmpty` / `FirstGreaterThanZero`. The strategy is "first non-empty wins" — order of registration in `Infrastructure/ConfigureServices.cs::AddServices` is therefore a priority list.

External services are registered through the internal helper `AddExternalHttpClient<TInterface, TImpl, TSettings>(configuration, name, "Services:{Name}")` (`Services/HttpClientRegistration.cs`), which binds `IOptions<TSettings>`, sets `BaseAddress`, `Timeout`, gzip/deflate decompression, the `User-Agent: RoK/1.0 (rok@francois.ovh)` header and a 5-minute `PooledConnectionLifetime` (the typed clients live as long as the singleton aggregators that capture them, so the factory's handler rotation never applies and DNS changes would otherwise be missed). **If `Services:{Name}:Enabled` is false the service is not registered at all** — the aggregator's `IEnumerable<>` simply doesn't contain it, so implementations carry no per-call "enabled" check.

`AddExternalHttpClient(..., retriesOnBusy: n)` adds `RetryOnBusyHandler` (retries GET on 503/429, linear backoff of 1.5 s, longer if `Retry-After` asks, capped at 5 s per wait, all within the client timeout). Only MusicBrainz uses it (2 retries), because its search endpoint often answers 503 "busy".

**Provider contract:** an `IMusicService`/`ILyricsService` returns null **only** for a genuine not-found (HTTP 404, via `HttpResponseExtensions.IsNotFoundOrThrow`) and lets every other failure (non-404 status, timeout, exception) propagate. A provider with nothing to contribute (e.g. Fanart without any image) also returns null, never an empty DTO. `RateLimitedAggregator.RunAllSafeAsync` reports one `ServiceOutcome` per provider (result / not-found / failed). For **artists and albums, MusicBrainz is the source of identity** (`MusicAggregator.RequireIdentity`): if MusicBrainz failed the aggregator raises `ExternalServicesUnavailableException` (mapped to 503 + `Retry-After` by `ExternalServicesExceptionHandler`, never cached), if MusicBrainz answered not-found the result is null (404) whatever the others said, and if only secondary providers (LastFm, Fanart, CoverArt) failed the merged DTO is returned with `IsPartial` (cached briefly, see above). For **lyrics** there is no primary: at least one provider with lyrics gives a result (`IsPartial` if another failed), nothing-found-and-some-failed raises `ExternalServicesUnavailableException`. Never swallow errors into null inside a provider — it would be cached as "not found".

**Albums are fetched in two phases** (`MusicAggregator.GetAlbumByMusicBrainzIdAsync`, also used by the by-name path once the release is resolved): MusicBrainz first via `RunRequiredAsync`, then the other providers with the release-group id taken from the MusicBrainz release. `MusicBrainzArtistID` and `ReleaseGroupMusicBrainzID` come from that release (`inc=artist-credits+release-groups`); the artist MBID in `/v1/albums/byMbid/{artistMbid}/{albumMbid}` is validated but **never persisted** (it would poison the shared cache). Only the by-name path sets `MusicBrainzArtistID` to the queried artist, which our own search scoped the release to.

`MusicBrainzService` is special: it is exposed as the singleton `IMusicBrainzLookup` (resolved via `OfType<MusicBrainzService>().Single()` from the `IMusicService` list) and used by `MusicAggregator` to resolve names → MBIDs before fanning out. Those lookups run through `RateLimitedAggregator.RunRequiredAsync` (same MusicBrainz token bucket as the fan-out; a failure becomes `ExternalServicesUnavailableException` → 503) and return null only for a genuine "no match". Don't register a second MusicBrainz client; and note that disabling MusicBrainz makes that factory throw (the E2E factory stubs it for this reason).

### Rate limiting (two layers — don't confuse them)

- **Per-external-service token bucket** (`Infrastructure/RateLimiting/TokenBucketRateLimiter.cs`) — created in `RateLimitedAggregator` per service type. Limits come from the `ServiceRateLimits:ServiceLimits` config section (bound to `RateLimitOptions`), keyed by **lowercase type name** (e.g. `"musicbrainzservice"`). When adding a new external service, **also add a key to `appsettings.json`** or it silently falls back to the trivial `(1 per 1ms)` bucket.
- **Per-IP request limiter** (`AspNetCore.RateLimiting`, fixed window) — applied to every endpoint via `.RequireRateLimiting("IpPolicy")`. Rate is `RateLimiting:RequestsPerMinute` from config (default 60). `UseIpRateLimiting()` **must stay before `UseAuthentication()`** so failed API-key attempts are throttled. The partition key is `Connection.RemoteIpAddress`; behind a reverse proxy list it in `ForwardedHeaders:KnownProxies` / `KnownNetworks` (`ForwardedHeadersSetup`) or every client shares the proxy's bucket.

### Authentication

Custom `ApiKeyAuthenticationHandler` reading the `X-Api-Key` header and SHA-256 + `CryptographicOperations.FixedTimeEquals` against `ApiKeySettings:Key` (and `ApiKeySettings:PreviousKey` when set, for a key rotation; both are always compared). Every endpoint group uses `.RequireAuthorization("ApiKeyPolicy")`. There is no JWT / OAuth — don't add it without an explicit ask.

**IP ban** (`Infrastructure/Security/IpBanList`, in-memory singleton, lost on restart by design): the app always sends a valid key, so `IpBan:Threshold` (3) missing/invalid keys within `IpBan:Window` (10 min) ban the address for `IpBan:Duration` (24 h); IPv6 is grouped by /64, IPv4-mapped addresses are normalized first. Failures are recorded in `ApiKeyAuthenticationHandler.HandleChallengeAsync`, **not** in `HandleAuthenticateAsync` (the default scheme authenticates every request, health probes and unknown routes included), and only for `ApiKeyRejectedException` — an unconfigured server key must never ban. Loopback, `IpBan:Exempt` and the `ForwardedHeaders` proxies/networks are never banned (banning the proxy would ban everyone). Pipeline order: `UseForwardedHeaders` → `UseIpBan` (empty 403, status-code pages disabled) → `UseIpRateLimiting` → `UseAuthentication`. Counters `musicdata.auth.failures` (`reason`) and `musicdata.ip_bans` never carry the IP; the IP is **never logged** (only `/v1/admin/ip-bans` exposes it). Browser requests (`Origin` header, or `Sec-Fetch-Site` other than `none`) are refused by the handler **before the key is checked** and never count toward a ban — otherwise any web page could get its visitors' address banned; the native app never sends these headers.

**Admin endpoint**: `GET /v1/admin/ip-bans` (`Endpoints/AdminEndpoints.cs`, read through the public `IIpBanReader`) lists the active bans for rok-telemetry, which pulls it. It uses its own scheme/policy (`AdminKeyScheme` / `AdminKeyPolicy`, header `X-Admin-Key`, key `AdminSettings:Key`), served by the same `ApiKeyAuthenticationHandler` (configured through `ApiKeySchemeOptions`), so a wrong admin key also counts toward the ban. The app key must never unlock it (it ships inside the mobile app). With `AdminSettings:Key` empty the group is **not mapped** (404). Responses carry `Cache-Control: no-store` (client addresses are personal data).

### Persistence

LiteDB, single file at `ConnectionStrings:DefaultConnection` (e.g. `/data/database.db` in container; `:memory:` in tests). `ILiteDatabase` is registered as a **singleton** (LiteDB is thread-safe and the file lock is process-scoped — see commit `c187296`, this was a deliberate fix, do not change to scoped). Repositories derive from `Repositories/LiteDbRepository<TEntity>`, are scoped, and expose static `CollectionName` / `EnsureIndexes`; **indexes are created once at startup by the `LiteDbInitializer` hosted service**, not in repository constructors — a new repository/index must be added there. Lookups are case-insensitive via `LOWER($.Field) = @0`, which only an **expression index on the same expression** can serve (`EnsureIndex("idx_name_lower", "LOWER($.Name)")`); a plain index on the field means a full scan. `LiteDbIndexTests` asserts an `INDEX SEEK` through `Query().GetPlan()` — extend it when adding a query. Collections are `"artists"`, `"albums"`, `"lyrics"`. A `LiteDbHealthCheck` is registered with tag `"ready"`.

### Telemetry

OpenTelemetry tracing + metrics, both using the source/meter name `"MusicDataApi"` (declared in `MusicData.Shared/Telemetry/Telemetry.cs`). **Only metrics are exported**: OTLP HTTP/protobuf to `{Telemetry:OTEL_EXPORTER_OTLP_ENDPOINT}/v1/metrics`, configured only when that endpoint is set, authenticated by the `X-Rok-Key` header from `Telemetry:RokKey` (Rok.Telemetry receiver), with **Delta** temporality (it stores per-window deltas). Traces are produced but not exported.

Besides `"MusicDataApi"`, `AddTelemetry` also enables the built-in meters `System.Runtime` (`dotnet.*`: process CPU/memory, GC, thread pool, exceptions…), `Microsoft.AspNetCore.Server.Kestrel` (`kestrel.*`), `Microsoft.AspNetCore.RateLimiting` (`aspnetcore.rate_limiting.*`) and, via the ASP.NET Core instrumentation, `http.server.*`. No extra package. Exported as-is, so the Rok.Telemetry whitelist decides what is kept. `RuntimeMetricsTests` pins the instrument names/shape (Kestrel is checked on a real loopback host because `TestServer` bypasses it).

Custom instruments (names/tags are a contract with Rok.Telemetry): `musicdata.requests` (entity × result) and histogram `musicdata.request.duration` (ms, entity × result), both emitted by `CachedReadHandler`; `musicdata.external_calls` (service × entity × result × outcome ok/timeout/rate_limited/error, emitted by `RateLimitedAggregator`). `musicdata.auth.failures` (`reason` = missing/invalid, emitted on challenge by `ApiKeyAuthenticationHandler`) and `musicdata.ip_bans` (no tag, emitted by `IpBanList`) — never an IP in a tag. `musicdata.clients.active` (ObservableGauge<int>, tag `window` = `5m`/`60m`) counts distinct clients authenticated by the **app key** (`AuthenticationType == ApiKeyScheme`; admin calls are excluded) via `ActiveClientTracker` (singleton, fed by `ActiveClientTrackingMiddleware` placed after `UseAuthorization`). Client id = `X-Rok-Install` GUID, else the remote IP; only an in-memory HMAC-SHA256 hash (random per-process key) is kept, capped at 100 000 entries, purged after 60 min inside the gauge callback. The id is never exported, logged or echoed — keep it that way (don't log the header, don't add it to Activity tags). Endpoints also start a manual `Activity` named after the use case and tag it with the request parameters — replicate that pattern for any new endpoint so dashboards stay consistent.

### Endpoints

All endpoints live under `/v1/...` in `MusicDataApi/Endpoints/`, routed via static `Map*ApiV1` extension methods on `IEndpointRouteBuilder`, and apply both `ApiKeyPolicy` authorization and `IpPolicy` rate limiting at the group level. Each route validates inputs (`Validation.cs`; names capped at 255 chars, MBIDs must be GUIDs) before calling the handler and sets `Cache-Control: private, max-age=30` + `Vary: Accept-Encoding` on success (`private` because every response is API-key authenticated: shared caches must not store it). Health checks are mapped separately at `/health/ready` (filtered by tag `ready`) and `/health/live`. **Exception: the admin group** (`/v1/admin`, `AdminEndpoints`) uses `AdminKeyPolicy` instead of `ApiKeyPolicy`, answers `Cache-Control: no-store`, and is only mapped when `AdminSettings:Key` is set (see Authentication).

## Conventions worth respecting

- Sealed handlers and repositories; primary-constructor DI where used.
- Hand-written mappers in `Application/Mappers` — no AutoMapper.
- `Origin` on DTOs (`IOriginAware`) is a free-form string ("Cache", "Aggregated", or service name); don't enum-ify it.
- Credentials are empty placeholders in `appsettings.json`; there is no committed `appsettings.Development.json`. Set real keys with `dotnet user-secrets ... --project MusicDataApi` (`UserSecretsId` is already set on `MusicData.Api.csproj`; see README) — never commit keys.
