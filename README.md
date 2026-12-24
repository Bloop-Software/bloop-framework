# bloop-framework

Generic, architecture-agnostic building blocks shared by every Bloop product. Nothing here knows about a particular product or platform structure.

## Layout

- `Bloop` — general-purpose types: security helpers (`ISecretProtector`, PKCE, opaque tokens), `Bloop.Net` (an HTTP handler that only reaches the public internet, and `DomainNames` for normalising domains and matching addresses to them), extensions.
- `Bloop.Dns` — TXT record lookups (`ITxtRecordLookup`, `AddTxtRecordLookup`) over DnsClient.NET, uncached, through the system's resolvers.
- `Bloop.AWS.Lambda` — `LambdaHost`, the in-Lambda router (`RoutedHandler`), `ScheduledHandler`, `ChannelAuthorizerHandler` (decides who may listen to an AppSync event channel) and telemetry. `routes.MapMcp(path, server, open)` serves a Model Context Protocol server of tools (`McpServer`, `McpTool`, `McpSchema`) from a routed handler: Streamable HTTP with nothing kept between requests, for clients of the 2026-07-28 revision and of the three before it. Given `Bloop:Origin:Secret`, a routed handler serves only the requests that carry it (`OriginOptions`), which is how an API behind `ApiFirewall` in `Bloop.AWS.Pulumi`, a CloudFront distribution that limits what each caller may send, turns away whatever goes round it.
- `Bloop.AWS.AppSync` — `AppSyncChannelPublisher`, an `IChannelPublisher` (`Bloop.Realtime`) that publishes to AppSync event channels with IAM signatures. `EventApis` in `Bloop.AWS.Pulumi` creates the event API.
- `Bloop.EntityFramework` — provider-neutral EF Core helpers (read-only contexts, unit of work).
- `Bloop.EntityFramework.PostgreSql` — model-driven schema helpers (`EnsureTablesAsync`, `EnsureColumnAsync`, `EnsureIndexAsync` and friends), the migration runner, shared connections and `TemporaryDatabase` for tests.
- `Bloop.OAuth` — OAuth 2 / OpenID Connect client and id-token validation.
- `Bloop.WebApi` — what an API needs regardless of host: request context, bearer authentication contract, API exceptions.
- `Bloop.IntegrationTests` — the step-based runner used for tests against a deployed stack.
- `client/` — `Bloop.Client` (API client base, secure store and browser abstractions, and `OfflineCopies`: a client's `GetOrCopyAsync` reads keep a copy on the device that stands in when the server cannot be reached, in an `IOfflineStore` such as `FileOfflineStore`, which encrypts each copy with a key from the secure store; `EventChannelListener`, which listens to an AppSync event channel over a WebSocket; and `MergeFrom`, which brings a list on show up to date in place), `Bloop.Client.Testing` (`FakeEventServer`, an event API in memory), `Bloop.Client.Desktop`, and `Bloop.Client.iOS` (iPhone, iPad and Mac Catalyst) and `Bloop.Client.Android` (Keychain or Keystore secrets, preferences, sign-in through the system's sign-in sheet or browser), `Bloop.Client.Browser` (secrets and offline copies in IndexedDB under a key the browser won't let scripts read, preferences in local storage, sign-in in a pop-up that ends on its `signin-callback.html`), and `Bloop.Client.Maui` (.NET MAUI converters, the theme setting, the clipboard and saving a file through the share sheet). The phone and browser projects target .NET 11 (`net11.0-ios`, `net11.0-maccatalyst`, `net11.0-android`, `net11.0-browser`) and need the matching workloads, so they are left out of `Bloop.slnx` and built through the apps that use them; `Bloop.Client.Maui` needs a MAUI workload.

## Build and test

```bash
dotnet test --solution Bloop.slnx
```

Tests that need a real database are reported as skipped unless `BLOOP_TEST_PG` holds a PostgreSQL 16+ connection string for a server where they may create and drop temporary databases.

## Conventions

- Package versions live in `Directory.Packages.props`; `CoreFramework` and the product repositories import it, so a version is stated once.
- Schema changes go through the model-driven helpers. No raw SQL and no EF migrations.
- File-scoped namespaces, LF line endings (`.editorconfig`).
