# Model Slot Mapping Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let Claude Code's four model slots (fable, opus, sonnet, haiku) be mapped to ordered fallback chains of models on any OpenAI- or Anthropic-compatible provider, with priced receipts, managed from the tray and the CLI.

**Architecture:** The fixed `Provider` enum becomes a `ProviderId` slug, so user-added endpoints can live alongside the four built-ins. A new branch at the top of `RoutedRequestHandler` sends Anthropic-format requests whose model's slot is mapped to `MappedRequestHandler`, which walks the slot's chain (capability check, bench, call, fall back before the first byte) and logs a `selection: mapped` receipt. Providers, models and slot chains live in three new store tables, are cached in a `SlotMapStore` singleton, and are managed through new `/v1/presets`, `/v1/providers` and `/v1/slots` endpoints that the tray's Models window and the `omnisrouter provider|map|claude` CLI commands call.

**Tech Stack:** .NET 10, ASP.NET Core minimal APIs, EF Core 10 (SQLite + Npgsql migrations), xUnit 2.9, WinForms (tray).

**Spec:** `docs/superpowers/specs/2026-12-11-model-slot-mapping-design.md`

## Global Constraints

- `TreatWarningsAsErrors` is on (Directory.Build.props): every build must be 0 warnings, 0 errors.
- Gate for every task: `dotnet build OmnisRouter.slnx -c Debug` clean and `dotnet test OmnisRouter.slnx` green.
- Built-in provider ids are exactly `anthropic`, `openai`, `gemini`, `openrouter` (lower case). Pricing keys, receipts and OmnisBench data must not change for them.
- A user-added provider only enters the request path through a slot map. The scorer, calibration and candidate pool stay built-in only.
- Slot detection applies to Anthropic-format requests only.
- Mapped savings never feed `actual_cost_delta_vs_big_usd` (the savings guarantee). Mapped receipts carry 0 there.
- Mapped receipts are NOT pushed to OmnisVigil until `OmnisVigil:EmitMappedReceipts` is true (default false). They stay in the local log.
- No subscription OAuth logins, no multi-key rotation, no request-type mapping, no web admin page.
- Never log, return or print an API key value.
- Commits: authored `Fortitude Omnis <dev@fortitude-omnis.group>`, plain developer English, British spelling, no AI attribution trailer. Push to `main` only when the lead says so.
- User-facing strings (tray, CLI output, README): British English, no em dashes, no semicolons.

## Deviations from the spec (found while planning, keep these)

1. **Vigil schema is stricter than the spec assumed.** `chosen_provider` is an enum of the four built-ins, so a mapped receipt for `groq` would be rejected. Mapped receipts therefore stay local until the gate is on (Task 10), instead of uploading with a zero delta.
2. **Mapped dispatch uses its own capability guard.** The global `CapabilityGuard` refuses thinking and cache-pin requests on models without those flags, which would refuse most Claude Code traffic to an OpenAI-compatible model. Mapped dispatch refuses only vision-on-non-vision and tools-on-no-tools, and degrades the rest (thinking config and foreign thinking blocks removed) through `MappedRequestShaper`.
3. **Keys for user-added providers go through the router's encrypted store** (`/v1/keys`), the same as built-in keys today. The tray doesn't hold them with DPAPI.
4. **No session pin for mapped requests.** Each request walks the chain from the top, and the rate-limit bench is what stops a model being retried. A 429 bench usually outlasts the next turn, so the common case behaves the same. After a 5xx, the next request goes back to the user's first choice, which is what they asked for. `SessionPinner` stays a scorer-only thing.

Task 10 records these four in the spec.

## Parallel execution map

```
Task 1 (foundation, serial)
   │
   ├── Wave A, run in parallel, one worktree each:
   │     Task 2  Store tables + migration
   │     Task 3  Presets
   │     Task 4  Upstream clients, errors, discovery
   │     Task 5  Mapping core (slots, bench, walker, primer, shaper)
   │     Task 6  Thinking-signature provenance
   │     Task 7  count_tokens check (+ endpoint if needed)
   │
   ├── Wave B (after A merges), in parallel:
   │     Task 8  Request path (needs 2, 4, 5, 6)
   │     Task 9  Management API (needs 2, 3, 4)
   │     Task 10 OmnisVigil gate + contract (needs 2)
   │
   ├── Task 11 Management client + CLI (needs 9)
   ├── Task 12 Tray Models window (needs 11)
   └── Task 13 End-to-end tests, docs, smoke (needs 8, 9, 11)
```

Program.cs is touched by Tasks 8 and 9 on different lines. The lead merges and resolves.

---

### Task 1: ProviderId foundation and shared Core types

Serial. Everything else depends on it. One mechanical commit across the solution plus one migration.

**Files:**
- Create: `src/OmnisRouter.Core/Model/ProviderId.cs`
- Create: `src/OmnisRouter.Core/Model/ProviderEndpoint.cs`
- Create: `src/OmnisRouter.Core/Abstractions/UpstreamHttpException.cs`
- Create: `src/OmnisRouter.Store/ProviderIdConverter.cs`
- Modify: `src/OmnisRouter.Core/Model/Enums.cs` (rename `Provider` to `ProviderKind`, add members, add `ClaudeSlot`)
- Modify: `src/OmnisRouter.Core/Routing/ModelDecision.cs` (add `RoutingReason.SlotMapped`)
- Modify: every file listed in Step 4
- Modify: `src/OmnisRouter.Store/OmnisRouterDbContext.cs` (converter convention)
- Create: migrations `ProviderIds` in both migration projects
- Test: `tests/OmnisRouter.Routing.Tests/ProviderIdTests.cs`, `tests/OmnisRouter.Api.Tests/ProviderIdMigrationTests.cs`

**Interfaces:**
- Produces:
  - `readonly record struct ProviderId` with `Value`, `Anthropic`, `OpenAI`, `Gemini`, `OpenRouter`, `BuiltIns`, `IsBuiltIn`, `TryParse(string?, out ProviderId)`, `Parse(string)`, `ToString()`.
  - `enum ProviderKind { Anthropic, OpenAI, Gemini, OpenRouter, OpenAiCompatible, AnthropicCompatible }`
  - `enum ClaudeSlot { Fable, Opus, Sonnet, Haiku }`
  - `enum AuthHeaderStyle { XApiKey, Bearer, None }`
  - `sealed record ProviderEndpoint(ProviderId Id, ProviderKind Kind, string BaseUrl, AuthHeaderStyle Auth)` with init props `DisplayName`, `Capabilities`, `FirstByteTimeout`.
  - `sealed class UpstreamHttpException : HttpRequestException` with `HttpStatusCode Status`, `TimeSpan? RetryAfter`.
  - `ModelRef(ProviderId Provider, string ModelId)`; `IUpstreamClient.Provider` is `ProviderId`; `ProviderCredential(ProviderId Provider, string ApiKey)`; `ThinkingPart.OriginProvider` is `ProviderId?`; `DecisionLogEntry.ChosenProvider` is `ProviderId`; `DecisionQuery.Provider` is `ProviderId?`.
  - `RoutingReason.SlotMapped`, mapped to the Vigil code `"slot_mapped"`.

- [ ] **Step 1: Write the failing ProviderId tests**

`tests/OmnisRouter.Routing.Tests/ProviderIdTests.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Tests;

public class ProviderIdTests
{
    [Theory]
    [InlineData("groq")]
    [InlineData("my-vllm")]
    [InlineData("OLLAMA")]
    [InlineData("a1")]
    public void Valid_slugs_parse_and_lower_case(string raw)
    {
        Assert.True(ProviderId.TryParse(raw, out var id));
        Assert.Equal(raw.ToLowerInvariant(), id.Value);
        Assert.Equal(raw.ToLowerInvariant(), id.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("-groq")]
    [InlineData("groq/x")]
    [InlineData("has space")]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456")] // 33 chars
    [InlineData(null)]
    public void Invalid_slugs_are_rejected(string? raw)
    {
        Assert.False(ProviderId.TryParse(raw, out _));
    }

    [Fact]
    public void Built_ins_have_fixed_ids()
    {
        Assert.Equal("anthropic", ProviderId.Anthropic.Value);
        Assert.Equal("openai", ProviderId.OpenAI.Value);
        Assert.Equal("gemini", ProviderId.Gemini.Value);
        Assert.Equal("openrouter", ProviderId.OpenRouter.Value);
        Assert.True(ProviderId.Parse("Anthropic").IsBuiltIn);
        Assert.False(ProviderId.Parse("groq").IsBuiltIn);
    }

    [Fact]
    public void Equality_is_by_value()
    {
        Assert.Equal(ProviderId.Parse("groq"), ProviderId.Parse("GROQ"));
        Assert.Equal(new ModelRef(ProviderId.Anthropic, "m"), new ModelRef(ProviderId.Parse("anthropic"), "m"));
    }

    [Fact]
    public void ModelRef_keeps_lowercase_pricing_key_and_string_form()
    {
        var m = new ModelRef(ProviderId.Anthropic, "claude-haiku-4-5");
        Assert.Equal("anthropic/claude-haiku-4-5", m.PricingKey);
        Assert.Equal("anthropic/claude-haiku-4-5", m.ToString());
    }
}
```

- [ ] **Step 2: Run it to confirm it fails**

Run: `dotnet test tests/OmnisRouter.Routing.Tests --filter ProviderIdTests`
Expected: build error, `ProviderId` does not exist.

- [ ] **Step 3: Add the Core types**

`src/OmnisRouter.Core/Model/ProviderId.cs`:
```csharp
using System.Text.RegularExpressions;

namespace OmnisRouter.Core.Model;

/// <summary>
/// Identity of an upstream provider: one of the four built-ins ("anthropic", "openai", "gemini",
/// "openrouter") or a user-added endpoint slug ("groq", "ollama", "my-vllm"). Always lower case.
/// </summary>
public readonly partial record struct ProviderId
{
    private readonly string? _value;

    public ProviderId(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var normalised = value.Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(normalised))
        {
            throw new ArgumentException(
                $"'{value}' is not a valid provider id: use a-z, 0-9 and '-', up to 32 characters, starting with a letter or digit.",
                nameof(value));
        }

        _value = normalised;
    }

    public string Value => _value ?? throw new InvalidOperationException("ProviderId was not initialised.");

    public static ProviderId Anthropic { get; } = new("anthropic");
    public static ProviderId OpenAI { get; } = new("openai");
    public static ProviderId Gemini { get; } = new("gemini");
    public static ProviderId OpenRouter { get; } = new("openrouter");

    public static IReadOnlyList<ProviderId> BuiltIns { get; } = [Anthropic, OpenAI, Gemini, OpenRouter];

    public bool IsBuiltIn => BuiltIns.Contains(this);

    public static bool TryParse(string? value, out ProviderId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalised = value.Trim().ToLowerInvariant();
        if (!SlugPattern().IsMatch(normalised))
        {
            return false;
        }

        id = new ProviderId(normalised);
        return true;
    }

    public static ProviderId Parse(string value) => new(value);

    public override string ToString() => Value;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex SlugPattern();
}
```

`src/OmnisRouter.Core/Model/ProviderEndpoint.cs`:
```csharp
namespace OmnisRouter.Core.Model;

/// <summary>How a provider expects its API key on the wire.</summary>
public enum AuthHeaderStyle
{
    XApiKey,
    Bearer,
    None,
}

/// <summary>A user-added provider endpoint (never a built-in), as the request path needs it.</summary>
public sealed record ProviderEndpoint(ProviderId Id, ProviderKind Kind, string BaseUrl, AuthHeaderStyle Auth)
{
    public string DisplayName { get; init; } = string.Empty;

    /// <summary>Default capabilities for this endpoint's models (a model row can override).</summary>
    public ModelCapabilities Capabilities { get; init; } = ModelCapabilities.Streaming | ModelCapabilities.Tools;

    /// <summary>How long to wait for response headers before falling back to the next model.</summary>
    public TimeSpan FirstByteTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
```

`src/OmnisRouter.Core/Abstractions/UpstreamHttpException.cs`:
```csharp
using System.Net;

namespace OmnisRouter.Core.Abstractions;

/// <summary>
/// A non-success upstream HTTP status, with the provider's Retry-After when it sent one. Content-free:
/// the message never includes the response body.
/// </summary>
public sealed class UpstreamHttpException(HttpStatusCode status, TimeSpan? retryAfter)
    : HttpRequestException($"Upstream returned {(int)status} ({status}).", inner: null, statusCode: status)
{
    public HttpStatusCode Status { get; } = status;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}
```

In `src/OmnisRouter.Core/Model/Enums.cs`, replace the `Provider` enum with:
```csharp
/// <summary>The wire protocol a provider speaks. Built-ins have their own kinds.</summary>
public enum ProviderKind
{
    Anthropic,
    OpenAI,
    Gemini,
    OpenRouter,
    OpenAiCompatible,
    AnthropicCompatible,
}

/// <summary>Claude Code's model families, each of which can be mapped to a fallback chain.</summary>
public enum ClaudeSlot
{
    Fable,
    Opus,
    Sonnet,
    Haiku,
}
```

In `src/OmnisRouter.Core/Model/ModelRef.cs` change the record header to `public sealed record ModelRef(ProviderId Provider, string ModelId)` and `ToString()` to `=> $"{Provider}/{ModelId}";`. Leave `PricingKey` as is (it now yields `anthropic/...`, and the pricing book's lookup is case-insensitive).

In `src/OmnisRouter.Core/Routing/ModelDecision.cs`, add `SlotMapped,` as the last `RoutingReason` member with the doc comment `/// <summary>Chosen from the user's slot map, not by the scorer.</summary>`.

- [ ] **Step 4: Mechanical switch to ProviderId**

Apply each edit:

| File | Change |
|---|---|
| `Core/Abstractions/Upstream.cs` | `ProviderCredential(ProviderId Provider, string ApiKey)` and `ProviderId Provider { get; }` |
| `Core/Model/ContentParts.cs:50` | `public ProviderId? OriginProvider { get; init; }` |
| `Core/Routing/DecisionLog.cs:30` | `public ProviderId ChosenProvider { get; init; }` |
| `Core/Routing/DecisionLog.cs:97` | `public ProviderId? Provider { get; init; }` |
| `Adapters/Anthropic/AnthropicAdapter.cs:439,450` | `OriginProvider = ProviderId.Anthropic` |
| `Api/Endpoints/AnalyticsDecisions.cs:135-136` | `private static ProviderId? ParseProvider(string? v) => ProviderId.TryParse(v, out var p) ? p : null;` |
| `Api/Endpoints/Keys.cs` | `TryParseProvider(string? value, out ProviderId provider) => ProviderId.TryParse(value, out provider) && provider.IsBuiltIn;` and `provider = key.Provider.Value` in `ToResponse` |
| `Api/Endpoints/RoutedRequestHandler.cs:96` | `decision.Chosen.Provider == ProviderId.OpenAI` |
| `Api/Routing/ProviderCredentialResolver.cs` | every `Provider` parameter/set type becomes `ProviderId` |
| `Api/Routing/RoutingPipeline.cs:20` | `IReadOnlySet<ProviderId> keyedProviders` and the dictionary is `Dictionary<ProviderId, IUpstreamClient>`; `out IReadOnlyDictionary<ProviderId, IUpstreamClient>` |
| `Routing/Guardrails/CapabilityGuard.cs:44,52,90,98` | `ProviderId.Gemini` / `ProviderId.OpenAI` |
| `Routing/Model/ModelCatalog.cs:21` | `if (!ProviderId.TryParse(entry.Provider, out var provider) \|\| !provider.IsBuiltIn)` |
| `Routing/Model/RoutingModel.cs:6` | `PolicyCandidate(ProviderId Provider, ...)` |
| `Routing/Model/RoutingModelLoader.cs:106` | same pattern as ModelCatalog |
| `Routing/ServiceCollectionExtensions.cs:102` | `&& ProviderId.TryParse(key[..slash], out var provider))` |
| `Store/Entities/ProviderKey.cs`, `SessionPin.cs`, `Usage.cs` | property types `ProviderId` |
| `Telemetry/RoutingMetrics.cs:35,46,55` | parameters `ProviderId provider`, `ProviderTag(ProviderId p) => p.Value` |
| `Upstream/Providers/*UpstreamClient.cs` (4 files) | `public ProviderId Provider => ProviderId.Anthropic;` (OpenAI, Gemini, OpenRouter likewise) |
| `Vigil/IngestRecordMapper.cs:27` | `["chosen_provider"] = e.ChosenProvider.Value,` and add `RoutingReason.SlotMapped => "slot_mapped",` to `ToReasonCode` |

Then fix the tests with a scripted replace and rebuild:
```bash
cd /c/projects/personal/OmnisRouter
grep -rlE '(^|[^.A-Za-z])Provider\.(Anthropic|OpenAI|Gemini|OpenRouter)\b' tests --include=*.cs \
  | xargs sed -i -E 's/(^|[^.A-Za-z])Provider\.(Anthropic|OpenAI|Gemini|OpenRouter)\b/\1ProviderId.\2/g'
dotnet build OmnisRouter.slnx -c Debug 2>&1 | grep -E "error|Warn|Error" | head -40
```
Fix any remaining compile errors the same way (a `Provider` variable that is now a `ProviderId`, or `Enum.TryParse<Provider>`, becomes `ProviderId.TryParse`). Don't change behaviour.

- [ ] **Step 5: Store the id as text**

`src/OmnisRouter.Store/ProviderIdConverter.cs`:
```csharp
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Store;

/// <summary>Persists <see cref="ProviderId"/> as its lower-case slug.</summary>
public sealed class ProviderIdConverter() : ValueConverter<ProviderId, string>(
    id => id.Value,
    value => new ProviderId(value));
```

In `OmnisRouterDbContext`, add:
```csharp
protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
{
    configurationBuilder.Properties<ProviderId>().HaveConversion<ProviderIdConverter>().HaveMaxLength(32);
}
```
(add `using OmnisRouter.Core.Model;`).

- [ ] **Step 6: Write the failing migration test**

`tests/OmnisRouter.Api.Tests/ProviderIdMigrationTests.cs`:
```csharp
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Store;

namespace OmnisRouter.Api.Tests;

public class ProviderIdMigrationTests
{
    private sealed class PassThroughCipher : ISecretCipher
    {
        public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData = default) => plaintext.ToArray();
        public byte[] Decrypt(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData = default) => blob.ToArray();
    }

    [Fact]
    public void Integer_providers_become_slugs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"omnis-provid-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<OmnisRouterDbContext>()
                .UseSqlite($"Data Source={path}", s => s.MigrationsAssembly("OmnisRouter.Store.Migrations.Sqlite"))
                .Options;

            using (var db = new OmnisRouterDbContext(options, new PassThroughCipher()))
            {
                db.GetService<IMigrator>().Migrate("20260918221846_CacheWaste");
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO ProviderKeys (Id, TenantId, Provider, Label, ApiKeyEncrypted, KeyVersion, CreatedAt) " +
                    "VALUES ('k0','default',0,'a',x'00',1,'2026-01-01'), ('k1','default',1,'o',x'00',1,'2026-01-01'), " +
                    "('k2','default',2,'g',x'00',1,'2026-01-01'), ('k3','default',3,'r',x'00',1,'2026-01-01')");
                db.Database.ExecuteSqlRaw(
                    "INSERT INTO Usages (Id, TenantId, Date, Provider, ModelId, Requests, InputTokens, OutputTokens, CostUsd, CostVsBigUsd) " +
                    "VALUES ('u1','default','2026-01-01',2,'gemini-x',1,1,1,'0','0')");
                db.Database.Migrate();
            }

            using var conn = new SqliteConnection($"Data Source={path}");
            conn.Open();
            Assert.Equal(["anthropic", "gemini", "openai", "openrouter"], ReadColumn(conn, "SELECT Provider FROM ProviderKeys ORDER BY Provider"));
            Assert.Equal(["gemini"], ReadColumn(conn, "SELECT Provider FROM Usages"));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static List<string> ReadColumn(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }
}
```

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter ProviderIdMigrationTests`
Expected: FAIL (EF reports pending model changes, or the column still holds integers).

- [ ] **Step 7: Generate and edit the migrations**

```bash
cd /c/projects/personal/OmnisRouter
dotnet ef migrations add ProviderIds --project src/OmnisRouter.Store.Migrations.Sqlite --startup-project src/OmnisRouter.Store.Migrations.Sqlite
dotnet ef migrations add ProviderIds --project src/OmnisRouter.Store.Migrations.Npgsql --startup-project src/OmnisRouter.Store.Migrations.Npgsql
```
Each generated `Up` holds four `AlterColumn` calls (int to text) for `DecisionLogEntries.ChosenProvider`, `ProviderKeys.Provider`, `SessionPins.PinnedProvider` and `Usages.Provider`. At the END of `Up` in BOTH files, add:
```csharp
foreach (var (table, column) in new[]
         {
             ("DecisionLogEntries", "ChosenProvider"),
             ("ProviderKeys", "Provider"),
             ("SessionPins", "PinnedProvider"),
             ("Usages", "Provider"),
         })
{
    migrationBuilder.Sql(
        $"UPDATE \"{table}\" SET \"{column}\" = CASE \"{column}\" " +
        "WHEN '0' THEN 'anthropic' WHEN '1' THEN 'openai' WHEN '2' THEN 'gemini' WHEN '3' THEN 'openrouter' " +
        $"ELSE \"{column}\" END;");
}
```
and at the START of `Down` in both:
```csharp
foreach (var (table, column) in new[]
         {
             ("DecisionLogEntries", "ChosenProvider"),
             ("ProviderKeys", "Provider"),
             ("SessionPins", "PinnedProvider"),
             ("Usages", "Provider"),
         })
{
    migrationBuilder.Sql(
        $"UPDATE \"{table}\" SET \"{column}\" = CASE \"{column}\" " +
        "WHEN 'anthropic' THEN '0' WHEN 'openai' THEN '1' WHEN 'gemini' THEN '2' WHEN 'openrouter' THEN '3' " +
        $"ELSE '0' END;");
}
```
If the Npgsql `AlterColumn` lacks a cast, Postgres converts integer to varchar by assignment cast, so no `USING` is needed. Check the generated SQL with `dotnet ef migrations script CacheWaste ProviderIds --project src/OmnisRouter.Store.Migrations.Npgsql --startup-project src/OmnisRouter.Store.Migrations.Npgsql` and confirm each statement is `ALTER COLUMN ... TYPE character varying(32)`.

- [ ] **Step 8: Run everything**

Run: `dotnet build OmnisRouter.slnx -c Debug` then `dotnet test OmnisRouter.slnx`
Expected: 0 warnings, 0 errors, all tests pass including `ProviderIdTests` and `ProviderIdMigrationTests`.

- [ ] **Step 9: Commit**

```bash
git add -A src tests
git commit -m "Replace the Provider enum with a ProviderId slug

Built-ins keep their names (anthropic, openai, gemini, openrouter), now
stored as text. Adds the shared types the slot-mapping work builds on."
```

---

### Task 2: Store tables for providers, models and slot maps

Wave A. Owns: `src/OmnisRouter.Store/**`, `src/OmnisRouter.Core/Routing/DecisionLog.cs`, both migration projects, `tests/OmnisRouter.Api.Tests/SlotMappingStoreTests.cs`.

**Files:**
- Create: `src/OmnisRouter.Store/Entities/ProviderEndpointRow.cs`, `ProviderModelRow.cs`, `SlotMapEntry.cs`
- Modify: `src/OmnisRouter.Store/OmnisRouterDbContext.cs`
- Modify: `src/OmnisRouter.Core/Routing/DecisionLog.cs` (four new fields)
- Modify: `src/OmnisRouter.Store/Entities/ProviderKey.cs` (no change of type; doc only)
- Create: migration `ModelSlotMapping` in both migration projects
- Test: `tests/OmnisRouter.Api.Tests/SlotMappingStoreTests.cs`

**Interfaces:**
- Consumes: `ProviderId`, `ProviderKind`, `AuthHeaderStyle`, `ClaudeSlot`, `ModelCapabilities` (Task 1).
- Produces:
  - `DbSet<ProviderEndpointRow> ProviderEndpoints`, `DbSet<ProviderModelRow> ProviderModels`, `DbSet<SlotMapEntry> SlotMapEntries` on `OmnisRouterDbContext`.
  - `DecisionLogEntry.Selection` (`string?`, "scored" or "mapped"), `RequestedModel` (`string?`), `MappedSavingUsd` (`decimal?`, positive means saved), `FallbackTrail` (`string?`).

- [ ] **Step 1: Write the failing store test**

`tests/OmnisRouter.Api.Tests/SlotMappingStoreTests.cs`:
```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class SlotMappingStoreTests
{
    [Fact]
    public async Task Providers_models_and_slots_round_trip()
    {
        using var factory = new OmnisApiFactory();
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        var groq = ProviderId.Parse("groq");

        db.ProviderEndpoints.Add(new ProviderEndpointRow
        {
            TenantId = "default", Id = groq, Kind = ProviderKind.OpenAiCompatible, DisplayName = "Groq",
            BaseUrl = "https://api.groq.com/openai/v1/", Auth = AuthHeaderStyle.Bearer, PresetId = "groq",
            Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools, FirstByteTimeoutSeconds = 30,
            CreatedAt = DateTimeOffset.UnixEpoch,
        });
        db.ProviderModels.Add(new ProviderModelRow
        {
            TenantId = "default", ProviderId = groq, ModelId = "llama-4-scout",
            InputUsdPerMTok = 0.11m, OutputUsdPerMTok = null, Source = "preset",
        });
        db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Haiku, Position = 0, ProviderId = groq, ModelId = "llama-4-scout" });
        db.DecisionLogEntries.Add(new DecisionLogEntry
        {
            RequestHash = "h", ChosenProvider = groq, ChosenModelId = "llama-4-scout", PolicyVersion = "slotmap-v1",
            Selection = "mapped", RequestedModel = "claude-haiku-4-5", MappedSavingUsd = 0.0042m,
            FallbackTrail = "groq/llama-4-scout: answered",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var row = await db.ProviderEndpoints.SingleAsync();
        Assert.Equal(groq, row.Id);
        Assert.Equal(ProviderKind.OpenAiCompatible, row.Kind);
        var model = await db.ProviderModels.SingleAsync();
        Assert.Equal(0.11m, model.InputUsdPerMTok);
        Assert.Null(model.OutputUsdPerMTok);
        var slot = await db.SlotMapEntries.SingleAsync();
        Assert.Equal(ClaudeSlot.Haiku, slot.Slot);
        var entry = await db.DecisionLogEntries.SingleAsync();
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(0.0042m, entry.MappedSavingUsd);
    }
}
```

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter SlotMappingStoreTests`
Expected: build error (types don't exist).

- [ ] **Step 2: Add the entities**

`src/OmnisRouter.Store/Entities/ProviderEndpointRow.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>A user-added provider endpoint. Built-ins are never stored here.</summary>
public sealed class ProviderEndpointRow
{
    public required string TenantId { get; set; }
    public required ProviderId Id { get; set; }
    public ProviderKind Kind { get; set; }
    public required string DisplayName { get; set; }
    public required string BaseUrl { get; set; }
    public string? PresetId { get; set; }
    public AuthHeaderStyle Auth { get; set; }
    public ModelCapabilities Capabilities { get; set; }
    public int FirstByteTimeoutSeconds { get; set; } = 30;
    public DateTimeOffset CreatedAt { get; set; }

    public ProviderEndpoint ToEndpoint() => new(Id, Kind, BaseUrl, Auth)
    {
        DisplayName = DisplayName,
        Capabilities = Capabilities,
        FirstByteTimeout = TimeSpan.FromSeconds(FirstByteTimeoutSeconds),
    };
}
```

`src/OmnisRouter.Store/Entities/ProviderModelRow.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>
/// A model offered by a user-added provider. Prices are USD per million tokens. Null means unpriced:
/// never guessed. Source is "preset", "discovered" or "manual".
/// </summary>
public sealed class ProviderModelRow
{
    public required string TenantId { get; set; }
    public required ProviderId ProviderId { get; set; }
    public required string ModelId { get; set; }
    public decimal? InputUsdPerMTok { get; set; }
    public decimal? OutputUsdPerMTok { get; set; }
    public ModelCapabilities? Capabilities { get; set; }
    public required string Source { get; set; }
}
```

`src/OmnisRouter.Store/Entities/SlotMapEntry.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Store.Entities;

/// <summary>One link in a slot's fallback chain. Position 0 is tried first.</summary>
public sealed class SlotMapEntry
{
    public required string TenantId { get; set; }
    public ClaudeSlot Slot { get; set; }
    public int Position { get; set; }
    public required ProviderId ProviderId { get; set; }
    public required string ModelId { get; set; }
}
```

- [ ] **Step 3: Add the DecisionLogEntry fields**

In `src/OmnisRouter.Core/Routing/DecisionLog.cs`, after `TagBranch`, add:
```csharp
    // Slot mapping (spec 2026-12-11). Selection is "scored" (the scorer chose) or "mapped" (the user's
    // slot map chose). For mapped rows, MappedSavingUsd is the requested Claude model's price minus the
    // actual cost (positive = saved) and never feeds ActualCostDeltaVsBigUsd. FallbackTrail lists each
    // model tried and why it was skipped: model ids and status codes only, content-free.
    public string? Selection { get; init; }
    public string? RequestedModel { get; init; }
    public decimal? MappedSavingUsd { get; init; }
    public string? FallbackTrail { get; init; }
```

- [ ] **Step 4: Map them in the DbContext**

Add the three `DbSet`s:
```csharp
public DbSet<ProviderEndpointRow> ProviderEndpoints => Set<ProviderEndpointRow>();
public DbSet<ProviderModelRow> ProviderModels => Set<ProviderModelRow>();
public DbSet<SlotMapEntry> SlotMapEntries => Set<SlotMapEntry>();
```
and inside `OnModelCreating`:
```csharp
modelBuilder.Entity<ProviderEndpointRow>(entity =>
{
    entity.ToTable("Providers");
    entity.HasKey(e => new { e.TenantId, e.Id });
    entity.Property(e => e.Kind).HasConversion<string>().HasMaxLength(32);
    entity.Property(e => e.Auth).HasConversion<string>().HasMaxLength(16);
    entity.Property(e => e.DisplayName).HasMaxLength(100);
    entity.Property(e => e.BaseUrl).HasMaxLength(500);
    entity.Property(e => e.PresetId).HasMaxLength(32);
});

modelBuilder.Entity<ProviderModelRow>(entity =>
{
    entity.HasKey(e => new { e.TenantId, e.ProviderId, e.ModelId });
    entity.Property(e => e.ModelId).HasMaxLength(200);
    entity.Property(e => e.InputUsdPerMTok).HasColumnType("decimal(18,6)");
    entity.Property(e => e.OutputUsdPerMTok).HasColumnType("decimal(18,6)");
    entity.Property(e => e.Source).HasMaxLength(16);
});

modelBuilder.Entity<SlotMapEntry>(entity =>
{
    entity.HasKey(e => new { e.TenantId, e.Slot, e.Position });
    entity.Property(e => e.Slot).HasConversion<string>().HasMaxLength(16);
    entity.Property(e => e.ModelId).HasMaxLength(200);
});
```
and in the existing `DecisionLogEntry` block:
```csharp
entity.Property(e => e.Selection).HasMaxLength(16);
entity.Property(e => e.RequestedModel).HasMaxLength(200);
entity.Property(e => e.MappedSavingUsd).HasColumnType("decimal(18,8)");
entity.Property(e => e.FallbackTrail).HasMaxLength(1000);
```

- [ ] **Step 5: Generate the migrations**

```bash
dotnet ef migrations add ModelSlotMapping --project src/OmnisRouter.Store.Migrations.Sqlite --startup-project src/OmnisRouter.Store.Migrations.Sqlite
dotnet ef migrations add ModelSlotMapping --project src/OmnisRouter.Store.Migrations.Npgsql --startup-project src/OmnisRouter.Store.Migrations.Npgsql
```
Read both generated files: they should only create `Providers`, `ProviderModels`, `SlotMapEntries` and add four nullable columns to `DecisionLogEntries`. Nothing else.

- [ ] **Step 6: Run the tests**

Run: `dotnet test OmnisRouter.slnx`
Expected: all pass, including `SlotMappingStoreTests`.

- [ ] **Step 7: Commit**

```bash
git add -A src/OmnisRouter.Store src/OmnisRouter.Store.Migrations.Sqlite src/OmnisRouter.Store.Migrations.Npgsql src/OmnisRouter.Core/Routing/DecisionLog.cs tests/OmnisRouter.Api.Tests/SlotMappingStoreTests.cs
git commit -m "Store providers, their models and slot chains

Adds the receipt fields a mapped request needs: selection, the model
Claude Code asked for, the saving against it and the fallback trail."
```

---

### Task 3: Provider presets

Wave A. Owns: `src/OmnisRouter.Routing/Mapping/Presets/**`, `src/OmnisRouter.Routing/OmnisRouter.Routing.csproj` (embedded resource line), `tests/OmnisRouter.Routing.Tests/PresetCatalogTests.cs`.

**Files:**
- Create: `src/OmnisRouter.Routing/Mapping/Presets/presets.json`
- Create: `src/OmnisRouter.Routing/Mapping/Presets/PresetCatalog.cs`
- Modify: `src/OmnisRouter.Routing/OmnisRouter.Routing.csproj`
- Test: `tests/OmnisRouter.Routing.Tests/PresetCatalogTests.cs`

**Interfaces:**
- Consumes: `ProviderId`, `ProviderKind`, `AuthHeaderStyle`, `ModelCapabilities`.
- Produces:
  - `sealed record PresetModel(string Id, decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok)`
  - `sealed record ProviderPreset(ProviderId Id, string DisplayName, ProviderKind Kind, string BaseUrl, AuthHeaderStyle Auth, string? KeyUrl, ModelCapabilities Capabilities, int FirstByteTimeoutSeconds, string? PricingDate, IReadOnlyList<PresetModel> Models)`
  - `static class PresetCatalog { IReadOnlyList<ProviderPreset> All; ProviderPreset? Find(string id); }`

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Routing.Tests/PresetCatalogTests.cs`:
```csharp
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping.Presets;

namespace OmnisRouter.Routing.Tests;

public class PresetCatalogTests
{
    [Fact]
    public void Ships_the_agreed_presets()
    {
        var ids = PresetCatalog.All.Select(p => p.Id.Value).ToHashSet();
        foreach (var expected in new[] { "nim", "groq", "cerebras", "deepseek", "kimi", "zai", "mistral", "together", "fireworks", "ollama", "lmstudio" })
        {
            Assert.Contains(expected, ids);
        }
    }

    [Fact]
    public void Every_preset_is_well_formed()
    {
        Assert.Equal(PresetCatalog.All.Count, PresetCatalog.All.Select(p => p.Id).Distinct().Count());
        foreach (var p in PresetCatalog.All)
        {
            Assert.False(p.Id.IsBuiltIn, $"{p.Id} clashes with a built-in");
            Assert.True(p.Kind is ProviderKind.OpenAiCompatible or ProviderKind.AnthropicCompatible, $"{p.Id} kind");
            Assert.True(Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var uri), $"{p.Id} base url");
            Assert.EndsWith("/", p.BaseUrl);
            var local = uri!.Host is "127.0.0.1" or "localhost";
            Assert.Equal(local ? "http" : "https", uri.Scheme);
            Assert.Equal(local, p.Auth == AuthHeaderStyle.None);
            Assert.True(p.Capabilities.HasFlag(ModelCapabilities.Streaming), $"{p.Id} streaming");
            Assert.InRange(p.FirstByteTimeoutSeconds, 5, 600);
            Assert.Equal(p.Models.Count, p.Models.Select(m => m.Id).Distinct().Count());
            foreach (var m in p.Models)
            {
                Assert.True(m.InputUsdPerMTok is null or >= 0m && m.OutputUsdPerMTok is null or >= 0m, $"{p.Id}/{m.Id} price");
            }

            var anyPrice = p.Models.Any(m => m.InputUsdPerMTok is not null || m.OutputUsdPerMTok is not null);
            Assert.True(!anyPrice || local || p.PricingDate is not null, $"{p.Id} has prices but no pricing_date");
        }
    }

    [Fact]
    public void Find_is_case_insensitive()
    {
        Assert.NotNull(PresetCatalog.Find("GROQ"));
        Assert.Null(PresetCatalog.Find("nope"));
    }
}
```

Run: `dotnet test tests/OmnisRouter.Routing.Tests --filter PresetCatalogTests` → build error.

- [ ] **Step 2: Verify every preset against the provider's own docs**

For each row, open the docs page, confirm the base URL and auth header, and write down the date checked. Where a model's price is published, record it in USD per million tokens. Where it isn't, or the tier is free, follow the rules below. Never copy a price from a third-party site.

| id | Kind | Base URL to confirm | Auth to confirm | Key page |
|---|---|---|---|---|
| nim | OpenAI-compatible | `https://integrate.api.nvidia.com/v1/` | Bearer | https://build.nvidia.com/settings/api-keys |
| groq | OpenAI-compatible | `https://api.groq.com/openai/v1/` | Bearer | https://console.groq.com/keys |
| cerebras | OpenAI-compatible | `https://api.cerebras.ai/v1/` | Bearer | https://cloud.cerebras.ai |
| deepseek | Anthropic-compatible | `https://api.deepseek.com/anthropic/` | confirm x-api-key vs Bearer | https://platform.deepseek.com/api_keys |
| kimi | Anthropic-compatible | `https://api.moonshot.ai/anthropic/` | confirm | https://platform.moonshot.ai/console/api-keys |
| zai | Anthropic-compatible | `https://api.z.ai/api/anthropic/` | confirm | https://z.ai/manage-apikey/apikey-list |
| mistral | OpenAI-compatible | `https://api.mistral.ai/v1/` | Bearer | https://console.mistral.ai/api-keys |
| together | OpenAI-compatible | `https://api.together.xyz/v1/` | Bearer | https://api.together.ai/settings/api-keys |
| fireworks | OpenAI-compatible | `https://api.fireworks.ai/inference/v1/` | Bearer | https://fireworks.ai/account/api-keys |
| ollama | OpenAI-compatible | `http://127.0.0.1:11434/v1/` | None | (local) |
| lmstudio | OpenAI-compatible | `http://127.0.0.1:1234/v1/` | None | (local) |

Rules:
- Free-tier presets (nim, and any other whose docs say the API is free within limits) list their models with prices `0` and say so in `display_name`, e.g. "NVIDIA NIM (free tier)".
- Local presets have no models listed: they come from `/models` refresh, priced at 0 by the refresh step (Task 9) because they cost nothing.
- Paid presets list only models whose price you verified today, with `pricing_date` set to today's date. Anything unverified stays out, and the user discovers it through refresh, where it's unpriced.
- Anthropic-compatible presets get capabilities `Streaming,Tools,ParallelTools,Thinking,PromptCachePin` only if their docs say they accept `thinking` and `cache_control`. Otherwise `Streaming,Tools,ParallelTools`.
- First-byte timeout is 30 for hosted presets and 120 for local ones.

- [ ] **Step 3: Write presets.json**

`src/OmnisRouter.Routing/Mapping/Presets/presets.json`. This shape is fixed. Fill URLs, auth, capabilities and models from Step 2. Local presets are shown complete:
```json
{
  "presets": [
    {
      "id": "ollama",
      "display_name": "Ollama (local)",
      "kind": "OpenAiCompatible",
      "base_url": "http://127.0.0.1:11434/v1/",
      "auth": "None",
      "key_url": null,
      "capabilities": ["Streaming", "Tools"],
      "first_byte_timeout_seconds": 120,
      "pricing_date": null,
      "models": []
    },
    {
      "id": "lmstudio",
      "display_name": "LM Studio (local)",
      "kind": "OpenAiCompatible",
      "base_url": "http://127.0.0.1:1234/v1/",
      "auth": "None",
      "key_url": null,
      "capabilities": ["Streaming", "Tools"],
      "first_byte_timeout_seconds": 120,
      "pricing_date": null,
      "models": []
    },
    {
      "id": "groq",
      "display_name": "Groq",
      "kind": "OpenAiCompatible",
      "base_url": "https://api.groq.com/openai/v1/",
      "auth": "Bearer",
      "key_url": "https://console.groq.com/keys",
      "capabilities": ["Streaming", "Tools", "ParallelTools"],
      "first_byte_timeout_seconds": 30,
      "pricing_date": "YYYY-MM-DD of the day you checked",
      "models": [
        { "id": "model id exactly as the provider's API names it", "input_usd_per_mtok": 0.0, "output_usd_per_mtok": 0.0 }
      ]
    }
  ]
}
```
The two Groq placeholder strings are the template for the reader, not literal values: the file you commit has real dates and model ids for every hosted preset, or `"models": []` and `"pricing_date": null`.

Add to `OmnisRouter.Routing.csproj`:
```xml
<ItemGroup>
  <EmbeddedResource Include="Mapping\Presets\presets.json" LogicalName="OmnisRouter.Presets.json" />
</ItemGroup>
```

- [ ] **Step 4: Write the loader**

`src/OmnisRouter.Routing/Mapping/Presets/PresetCatalog.cs`:
```csharp
using System.Text.Json;
using System.Text.Json.Serialization;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping.Presets;

public sealed record PresetModel(string Id, decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok);

public sealed record ProviderPreset(
    ProviderId Id,
    string DisplayName,
    ProviderKind Kind,
    string BaseUrl,
    AuthHeaderStyle Auth,
    string? KeyUrl,
    ModelCapabilities Capabilities,
    int FirstByteTimeoutSeconds,
    string? PricingDate,
    IReadOnlyList<PresetModel> Models);

/// <summary>The provider presets shipped inside the binary (embedded presets.json).</summary>
public static class PresetCatalog
{
    private static readonly Lazy<IReadOnlyList<ProviderPreset>> Loaded = new(Load);

    public static IReadOnlyList<ProviderPreset> All => Loaded.Value;

    public static ProviderPreset? Find(string id) =>
        All.FirstOrDefault(p => string.Equals(p.Id.Value, id, StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<ProviderPreset> Load()
    {
        using var stream = typeof(PresetCatalog).Assembly.GetManifestResourceStream("OmnisRouter.Presets.json")
            ?? throw new InvalidOperationException("Embedded presets.json is missing.");
        var file = JsonSerializer.Deserialize<PresetFile>(stream, Json)
            ?? throw new InvalidDataException("presets.json is empty.");

        return file.Presets.Select(p => new ProviderPreset(
            ProviderId.Parse(p.Id),
            p.DisplayName,
            Enum.Parse<ProviderKind>(p.Kind),
            p.BaseUrl,
            Enum.Parse<AuthHeaderStyle>(p.Auth),
            p.KeyUrl,
            p.Capabilities.Aggregate(ModelCapabilities.None, (acc, c) => acc | Enum.Parse<ModelCapabilities>(c)),
            p.FirstByteTimeoutSeconds,
            p.PricingDate,
            p.Models.Select(m => new PresetModel(m.Id, m.InputUsdPerMTok, m.OutputUsdPerMTok)).ToList())).ToList();
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record PresetFile(IReadOnlyList<PresetDto> Presets);

    private sealed record PresetDto(
        string Id,
        string DisplayName,
        string Kind,
        string BaseUrl,
        string Auth,
        string? KeyUrl,
        IReadOnlyList<string> Capabilities,
        int FirstByteTimeoutSeconds,
        string? PricingDate,
        IReadOnlyList<ModelDto> Models);

    private sealed record ModelDto(
        string Id,
        [property: JsonPropertyName("input_usd_per_mtok")] decimal? InputUsdPerMTok,
        [property: JsonPropertyName("output_usd_per_mtok")] decimal? OutputUsdPerMTok);
}
```

- [ ] **Step 5: Run and commit**

Run: `dotnet test tests/OmnisRouter.Routing.Tests --filter PresetCatalogTests` → PASS.
```bash
git add src/OmnisRouter.Routing/Mapping/Presets src/OmnisRouter.Routing/OmnisRouter.Routing.csproj tests/OmnisRouter.Routing.Tests/PresetCatalogTests.cs
git commit -m "Ship eleven provider presets, checked against each provider's docs"
```

---

### Task 4: Upstream: status errors, compatible clients, model discovery

Wave A. Owns: `src/OmnisRouter.Upstream/**`, `tests/OmnisRouter.Upstream.Tests/**`.

**Files:**
- Create: `src/OmnisRouter.Upstream/Providers/UpstreamResponse.cs`
- Create: `src/OmnisRouter.Upstream/Providers/ProviderAuth.cs`
- Create: `src/OmnisRouter.Upstream/Providers/OpenAiWireTransport.cs`
- Create: `src/OmnisRouter.Upstream/Providers/AnthropicWireTransport.cs`
- Create: `src/OmnisRouter.Upstream/Providers/OpenAiCompatibleUpstreamClient.cs`
- Create: `src/OmnisRouter.Upstream/Providers/AnthropicCompatibleUpstreamClient.cs`
- Create: `src/OmnisRouter.Upstream/Providers/UpstreamClientFactory.cs`
- Create: `src/OmnisRouter.Upstream/Providers/ModelDiscovery.cs`
- Modify: `AnthropicUpstreamClient.cs`, `OpenRouterUpstreamClient.cs` (delegate to the transports), `OpenAiUpstreamClient.cs`, `GeminiUpstreamClient.cs` (status helper only)
- Test: `tests/OmnisRouter.Upstream.Tests/Providers/CompatibleUpstreamClientTests.cs`

**Interfaces:**
- Consumes: `ProviderEndpoint`, `AuthHeaderStyle`, `ProviderKind`, `UpstreamHttpException` (Task 1).
- Produces:
  - `interface IUpstreamClientFactory { IUpstreamClient Create(ProviderEndpoint endpoint); }`, implemented by `UpstreamClientFactory`.
  - `interface IModelDiscovery { Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct); }`, implemented by `ModelDiscovery`.
  - `IServiceCollection AddOmnisCompatibleUpstreams(this IServiceCollection)`
  - Every upstream client throws `UpstreamHttpException` on a non-success status.

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Upstream.Tests/Providers/CompatibleUpstreamClientTests.cs`:
```csharp
using System.Net;
using System.Text;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Upstream.Tests.Providers;

public class CompatibleUpstreamClientTests
{
    private sealed class Capture(HttpStatusCode status, string body, TimeSpan? retryAfter = null) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (retryAfter is { } ra)
            {
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(ra);
            }

            return Task.FromResult(response);
        }
    }

    private const string OpenAiOk =
        """{"id":"x","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"hi"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}""";

    private const string AnthropicOk =
        """{"id":"msg","type":"message","role":"assistant","model":"m","content":[{"type":"text","text":"hi"}],"stop_reason":"end_turn","usage":{"input_tokens":3,"output_tokens":1}}""";

    private static ChatRequest Ping() => new()
    {
        Messages = [new Message(Role.User, [new TextPart("ping")])],
        MaxTokens = 1,
        OriginFormat = ClientFormat.Anthropic,
    };

    private static ProviderEndpoint Endpoint(ProviderKind kind, string baseUrl, AuthHeaderStyle auth) =>
        new(ProviderId.Parse("test"), kind, baseUrl, auth);

    [Fact]
    public async Task OpenAi_compatible_posts_to_chat_completions_with_bearer()
    {
        var handler = new Capture(HttpStatusCode.OK, OpenAiOk);
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var response = await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "llama"), new ProviderCredential(endpoint.Id, "k1"), default);

        Assert.Equal("https://api.groq.com/openai/v1/chat/completions", handler.Last!.RequestUri!.ToString());
        Assert.Equal("Bearer k1", handler.Last.Headers.Authorization!.ToString());
        Assert.Equal(endpoint.Id, client.Provider);
        Assert.NotEmpty(response.Content);
    }

    [Fact]
    public async Task Local_endpoint_sends_no_auth_header()
    {
        var handler = new Capture(HttpStatusCode.OK, OpenAiOk);
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "http://127.0.0.1:11434/v1/", AuthHeaderStyle.None);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "qwen3"), new ProviderCredential(endpoint.Id, ""), default);

        Assert.Null(handler.Last!.Headers.Authorization);
    }

    [Fact]
    public async Task Anthropic_compatible_posts_to_v1_messages_with_version_and_key()
    {
        var handler = new Capture(HttpStatusCode.OK, AnthropicOk);
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic/", AuthHeaderStyle.XApiKey);
        var client = new AnthropicCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        await client.SendAsync(Ping(), new ModelRef(endpoint.Id, "deepseek-v4"), new ProviderCredential(endpoint.Id, "k2"), default);

        Assert.Equal("https://api.deepseek.com/anthropic/v1/messages", handler.Last!.RequestUri!.ToString());
        Assert.Equal("k2", handler.Last.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.Last.Headers.GetValues("anthropic-version").Single());
    }

    [Fact]
    public async Task Rate_limit_surfaces_status_and_retry_after()
    {
        var handler = new Capture(HttpStatusCode.TooManyRequests, "{}", TimeSpan.FromSeconds(7));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "https://api.groq.com/openai/v1/", AuthHeaderStyle.Bearer);
        var client = new OpenAiCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(() =>
            client.SendAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default));

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.Status);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task Stream_failure_throws_before_the_first_event()
    {
        var handler = new Capture(HttpStatusCode.ServiceUnavailable, "{}");
        var endpoint = Endpoint(ProviderKind.AnthropicCompatible, "https://api.deepseek.com/anthropic/", AuthHeaderStyle.Bearer);
        var client = new AnthropicCompatibleUpstreamClient(new HttpClient(handler), endpoint);

        var enumerator = client.StreamAsync(Ping(), new ModelRef(endpoint.Id, "m"), new ProviderCredential(endpoint.Id, "k"), default)
            .GetAsyncEnumerator();
        var ex = await Assert.ThrowsAsync<UpstreamHttpException>(async () => await enumerator.MoveNextAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.Status);
    }

    [Fact]
    public async Task Discovery_reads_the_models_list()
    {
        var handler = new Capture(HttpStatusCode.OK, """{"data":[{"id":"b"},{"id":"a"}]}""");
        var discovery = new ModelDiscovery(new HttpClient(handler));
        var endpoint = Endpoint(ProviderKind.OpenAiCompatible, "http://127.0.0.1:11434/v1/", AuthHeaderStyle.None);

        var ids = await discovery.ListModelIdsAsync(endpoint, "", default);

        Assert.Equal("http://127.0.0.1:11434/v1/models", handler.Last!.RequestUri!.ToString());
        Assert.Equal(["a", "b"], ids);
    }

    [Fact]
    public void Factory_refuses_built_in_kinds()
    {
        var factory = new UpstreamClientFactory(new SingleClientFactory());
        Assert.Throws<ArgumentException>(() => factory.Create(Endpoint(ProviderKind.OpenAI, "https://x/", AuthHeaderStyle.Bearer)));
        Assert.IsType<OpenAiCompatibleUpstreamClient>(factory.Create(Endpoint(ProviderKind.OpenAiCompatible, "https://x/", AuthHeaderStyle.Bearer)));
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
```

Run: `dotnet test tests/OmnisRouter.Upstream.Tests --filter CompatibleUpstreamClientTests` → build error.

- [ ] **Step 2: Status helper and auth helper**

`src/OmnisRouter.Upstream/Providers/UpstreamResponse.cs`:
```csharp
using OmnisRouter.Core.Abstractions;

namespace OmnisRouter.Upstream.Providers;

internal static class UpstreamResponse
{
    /// <summary>Throws <see cref="UpstreamHttpException"/> (with Retry-After) on a non-success status.</summary>
    public static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        TimeSpan? retryAfter = response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };

        if (retryAfter < TimeSpan.Zero)
        {
            retryAfter = TimeSpan.Zero;
        }

        throw new UpstreamHttpException(response.StatusCode, retryAfter);
    }
}
```

`src/OmnisRouter.Upstream/Providers/ProviderAuth.cs`:
```csharp
using System.Net.Http.Headers;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

internal static class ProviderAuth
{
    public static void Apply(HttpRequestMessage request, AuthHeaderStyle style, string apiKey)
    {
        if (string.IsNullOrEmpty(apiKey))
        {
            return;
        }

        switch (style)
        {
            case AuthHeaderStyle.Bearer:
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                break;
            case AuthHeaderStyle.XApiKey:
                request.Headers.Add("x-api-key", apiKey);
                break;
            case AuthHeaderStyle.None:
                break;
        }
    }
}
```

In `OpenAiUpstreamClient.cs` and `GeminiUpstreamClient.cs`, replace every `httpResponse.EnsureSuccessStatusCode();` with `UpstreamResponse.EnsureSuccess(httpResponse);`.

- [ ] **Step 3: Extract the two wire transports**

`src/OmnisRouter.Upstream/Providers/OpenAiWireTransport.cs`. This is the body of today's `OpenRouterUpstreamClient`, with auth passed in:
```csharp
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>OpenAI Chat Completions over HTTP for any endpoint that speaks it. Auth is the caller's.</summary>
internal static class OpenAiWireTransport
{
    public static async Task<ChatResponse> SendAsync(
        HttpClient http, ChatRequest request, ModelRef model, Action<HttpRequestMessage> authorize, CancellationToken ct)
    {
        var wire = OpenAiRequestMapper.ToWireRequest(request, model, stream: false);
        using var message = Create(wire, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        var body = await response.Content
            .ReadFromJsonAsync<OpenAiChatCompletionResponse>(OpenAiUpstreamClient.JsonOptions, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Upstream response body was empty or invalid JSON.");
        return OpenAiResponseMapper.ToChatResponse(body, model);
    }

    public static async IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        HttpClient http, ChatRequest request, ModelRef model, Action<HttpRequestMessage> authorize,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = OpenAiRequestMapper.ToWireRequest(request, model, stream: true);
        using var message = Create(wire, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        yield return new StreamMessageStart(model);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var parser = SseParser.Create(stream);
        var state = new OpenAiStreamState();

        await foreach (var item in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            if (item.Data is "[DONE]")
            {
                break;
            }

            var chunk = JsonSerializer.Deserialize<OpenAiChatCompletionChunk>(item.Data, OpenAiUpstreamClient.JsonOptions);
            if (chunk is null)
            {
                continue;
            }

            foreach (var e in state.Process(chunk))
            {
                yield return e;
            }
        }

        foreach (var e in state.Finalize())
        {
            yield return e;
        }
    }

    private static HttpRequestMessage Create(OpenAiChatRequest body, Action<HttpRequestMessage> authorize)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "chat/completions")
        {
            Content = JsonContent.Create(body, options: OpenAiUpstreamClient.JsonOptions),
        };
        authorize(message);
        return message;
    }
}
```

`src/OmnisRouter.Upstream/Providers/AnthropicWireTransport.cs`. This is the body of today's `AnthropicUpstreamClient.SendAsync`/`StreamAsync`:
```csharp
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>Anthropic Messages over HTTP for any endpoint that speaks it. Auth is the caller's.</summary>
internal static class AnthropicWireTransport
{
    public static async Task<ChatResponse> SendAsync(
        HttpClient http, ChatRequest request, ModelRef model, string anthropicVersion,
        Action<HttpRequestMessage> authorize, CancellationToken ct)
    {
        var wire = AnthropicRequestMapper.ToWireRequest(request, model, stream: false);
        using var message = Create(wire, anthropicVersion, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        var body = await response.Content
            .ReadFromJsonAsync<AnthropicMessagesResponse>(AnthropicUpstreamClient.JsonOptions, ct)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Upstream response body was empty or invalid JSON.");
        return AnthropicResponseMapper.ToChatResponse(body, model);
    }

    public static async IAsyncEnumerable<NeutralStreamEvent> StreamAsync(
        HttpClient http, ChatRequest request, ModelRef model, string anthropicVersion,
        Action<HttpRequestMessage> authorize, [EnumeratorCancellation] CancellationToken ct)
    {
        var wire = AnthropicRequestMapper.ToWireRequest(request, model, stream: true);
        using var message = Create(wire, anthropicVersion, authorize);
        using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        yield return new StreamMessageStart(model);

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var parser = SseParser.Create(stream);
        var state = new AnthropicStreamState();

        await foreach (var item in parser.EnumerateAsync(ct).ConfigureAwait(false))
        {
            if (string.IsNullOrEmpty(item.EventType) || string.IsNullOrEmpty(item.Data))
            {
                continue;
            }

            using var doc = JsonDocument.Parse(item.Data);
            foreach (var e in state.Process(item.EventType, doc.RootElement))
            {
                yield return e;
            }
        }
    }

    private static HttpRequestMessage Create(AnthropicMessagesRequest body, string anthropicVersion, Action<HttpRequestMessage> authorize)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "v1/messages")
        {
            Content = JsonContent.Create(body, options: AnthropicUpstreamClient.JsonOptions),
        };
        message.Headers.Add("anthropic-version", anthropicVersion);
        authorize(message);
        return message;
    }
}
```

Make `AnthropicUpstreamClient.SendAsync`/`StreamAsync` one-liners over the transport, with `authorize: m => m.Headers.Add("x-api-key", credential.ApiKey)` and `_anthropicVersion`, and delete its private `CreateHttpRequest`. Do the same for `OpenRouterUpstreamClient` with `m => m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.ApiKey)`. The existing `AnthropicUpstreamClientTests` must still pass unchanged.

- [ ] **Step 4: The two compatible clients, the factory and discovery**

`src/OmnisRouter.Upstream/Providers/OpenAiCompatibleUpstreamClient.cs`:
```csharp
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>A user-added endpoint that speaks OpenAI Chat Completions (Groq, NIM, Ollama, ...).</summary>
public sealed class OpenAiCompatibleUpstreamClient : IUpstreamClient
{
    private readonly HttpClient _http;
    private readonly ProviderEndpoint _endpoint;

    public OpenAiCompatibleUpstreamClient(HttpClient http, ProviderEndpoint endpoint)
    {
        if (endpoint.Kind != ProviderKind.OpenAiCompatible)
        {
            throw new ArgumentException($"Expected an OpenAI-compatible endpoint, got {endpoint.Kind}.", nameof(endpoint));
        }

        _http = http;
        _http.BaseAddress = new Uri(endpoint.BaseUrl);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _endpoint = endpoint;
    }

    public ProviderId Provider => _endpoint.Id;

    public Task<ChatResponse> SendAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.SendAsync(_http, request, model, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        OpenAiWireTransport.StreamAsync(_http, request, model, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);
}
```

`src/OmnisRouter.Upstream/Providers/AnthropicCompatibleUpstreamClient.cs`:
```csharp
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

/// <summary>A user-added endpoint that speaks Anthropic Messages (DeepSeek, Kimi, GLM, ...).</summary>
public sealed class AnthropicCompatibleUpstreamClient : IUpstreamClient
{
    private const string AnthropicVersion = "2023-06-01";
    private readonly HttpClient _http;
    private readonly ProviderEndpoint _endpoint;

    public AnthropicCompatibleUpstreamClient(HttpClient http, ProviderEndpoint endpoint)
    {
        if (endpoint.Kind != ProviderKind.AnthropicCompatible)
        {
            throw new ArgumentException($"Expected an Anthropic-compatible endpoint, got {endpoint.Kind}.", nameof(endpoint));
        }

        _http = http;
        _http.BaseAddress = new Uri(endpoint.BaseUrl);
        _http.Timeout = Timeout.InfiniteTimeSpan;
        _endpoint = endpoint;
    }

    public ProviderId Provider => _endpoint.Id;

    public Task<ChatResponse> SendAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.SendAsync(_http, request, model, AnthropicVersion, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);

    public IAsyncEnumerable<NeutralStreamEvent> StreamAsync(ChatRequest request, ModelRef model, ProviderCredential credential, CancellationToken cancellationToken) =>
        AnthropicWireTransport.StreamAsync(_http, request, model, AnthropicVersion, m => ProviderAuth.Apply(m, _endpoint.Auth, credential.ApiKey), cancellationToken);
}
```

`src/OmnisRouter.Upstream/Providers/UpstreamClientFactory.cs`:
```csharp
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

public interface IUpstreamClientFactory
{
    IUpstreamClient Create(ProviderEndpoint endpoint);
}

/// <summary>Builds a client per user-added endpoint. HttpClient handlers are pooled by IHttpClientFactory.</summary>
public sealed class UpstreamClientFactory(IHttpClientFactory httpClients) : IUpstreamClientFactory
{
    public const string HttpClientName = "omnis-compatible";

    public IUpstreamClient Create(ProviderEndpoint endpoint) => endpoint.Kind switch
    {
        ProviderKind.OpenAiCompatible => new OpenAiCompatibleUpstreamClient(httpClients.CreateClient(HttpClientName), endpoint),
        ProviderKind.AnthropicCompatible => new AnthropicCompatibleUpstreamClient(httpClients.CreateClient(HttpClientName), endpoint),
        _ => throw new ArgumentException($"{endpoint.Kind} is not a user-added provider kind.", nameof(endpoint)),
    };
}

public static class CompatibleUpstreamServiceCollectionExtensions
{
    public static IServiceCollection AddOmnisCompatibleUpstreams(this IServiceCollection services)
    {
        services.AddHttpClient(UpstreamClientFactory.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(15),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 100,
            });
        services.AddSingleton<IUpstreamClientFactory, UpstreamClientFactory>();
        services.AddSingleton<IModelDiscovery>(sp =>
            new ModelDiscovery(sp.GetRequiredService<IHttpClientFactory>().CreateClient(UpstreamClientFactory.HttpClientName)));
        return services;
    }
}
```

`src/OmnisRouter.Upstream/Providers/ModelDiscovery.cs`:
```csharp
using System.Net.Http.Json;
using System.Text.Json;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Upstream.Providers;

public interface IModelDiscovery
{
    Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct);
}

/// <summary>Reads an endpoint's model list: GET {base}models (OpenAI) or {base}v1/models (Anthropic).</summary>
public sealed class ModelDiscovery(HttpClient http) : IModelDiscovery
{
    public async Task<IReadOnlyList<string>> ListModelIdsAsync(ProviderEndpoint endpoint, string apiKey, CancellationToken ct)
    {
        var path = endpoint.Kind == ProviderKind.AnthropicCompatible ? "v1/models" : "models";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(endpoint.BaseUrl), path));
        if (endpoint.Kind == ProviderKind.AnthropicCompatible)
        {
            request.Headers.Add("anthropic-version", "2023-06-01");
        }

        ProviderAuth.Apply(request, endpoint.Auth, apiKey);
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        UpstreamResponse.EnsureSuccess(response);

        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return data.EnumerateArray()
            .Select(m => m.TryGetProperty("id", out var id) ? id.GetString() : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
```

- [ ] **Step 5: Run and commit**

Run: `dotnet test tests/OmnisRouter.Upstream.Tests` → all pass (old and new).
```bash
git add src/OmnisRouter.Upstream tests/OmnisRouter.Upstream.Tests
git commit -m "Add OpenAI- and Anthropic-compatible upstream clients

Upstream errors now carry the status and Retry-After, so a fallback can
tell a rate limit from an outage. The wire code is shared with the
built-in Anthropic and OpenRouter clients rather than copied."
```

---

### Task 5: Mapping core: slots, bench, chain walker, stream primer, request shaper

Wave A. Owns: `src/OmnisRouter.Routing/Mapping/*.cs` (not `Presets/`), `tests/OmnisRouter.Routing.Tests/Mapping/**`.

**Files:**
- Create: `src/OmnisRouter.Routing/Mapping/SlotParser.cs`
- Create: `src/OmnisRouter.Routing/Mapping/ProviderBench.cs`
- Create: `src/OmnisRouter.Routing/Mapping/MappedCapabilityGuard.cs`
- Create: `src/OmnisRouter.Routing/Mapping/MappedRequestShaper.cs`
- Create: `src/OmnisRouter.Routing/Mapping/StreamPrimer.cs`
- Create: `src/OmnisRouter.Routing/Mapping/MappedChainWalker.cs`
- Test: `tests/OmnisRouter.Routing.Tests/Mapping/SlotParserTests.cs`, `MappedChainWalkerTests.cs`, `StreamPrimerTests.cs`, `MappedRequestShaperTests.cs`

**Interfaces:**
- Consumes: `ClaudeSlot`, `ModelRef`, `ProviderId`, `UpstreamHttpException`, `ICapabilityGuard`, `GuardResult`, `ChatRequest`, `ThinkingPart`.
- Produces:
  - `static class SlotParser { bool TryParse(string? model, out ClaudeSlot slot); string BaseModelId(string model); }`
  - `sealed class ProviderBench(TimeProvider? time = null) { void Bench(ModelRef, TimeSpan); bool IsBenched(ModelRef, out TimeSpan remaining); }`
  - `sealed class MappedCapabilityGuard : ICapabilityGuard`
  - `static class MappedRequestShaper { ChatRequest Shape(ChatRequest request, ModelRef target); }`
  - `static class StreamPrimer { Task<IAsyncEnumerable<T>> PrimeAsync<T>(IAsyncEnumerable<T> source, TimeSpan firstByteTimeout, CancellationToken ct); }`
  - `sealed record ChainAttempt(ModelRef Model, string Outcome)` with `override ToString() => $"{Model}: {Outcome}"`
  - `sealed record ChainResult<T>(ModelRef Answered, T Value, IReadOnlyList<ChainAttempt> Trail)`
  - `sealed class CandidateUnavailableException(string reason) : Exception`
  - `sealed class NoMappedModelAvailableException : Exception` with `IReadOnlyList<ChainAttempt> Trail`
  - `sealed class MappedChainWalker(ICapabilityGuard guard, ProviderBench bench) { Task<ChainResult<T>> RunAsync<T>(ChatRequest, IReadOnlyList<ModelRef>, Func<ModelRef, CancellationToken, Task<T>>, CancellationToken); }`

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Routing.Tests/Mapping/SlotParserTests.cs`:
```csharp
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class SlotParserTests
{
    [Theory]
    [InlineData("claude-opus-5-5", ClaudeSlot.Opus)]
    [InlineData("claude-opus-5-5[1m]", ClaudeSlot.Opus)]
    [InlineData("CLAUDE-SONNET-5-5", ClaudeSlot.Sonnet)]
    [InlineData("claude-haiku-4-5-20251001", ClaudeSlot.Haiku)]
    [InlineData("claude-3-5-haiku-20241022", ClaudeSlot.Haiku)]
    [InlineData("claude-fable-5-2", ClaudeSlot.Fable)]
    [InlineData("opus", ClaudeSlot.Opus)]
    public void Recognises_claude_families(string model, ClaudeSlot expected)
    {
        Assert.True(SlotParser.TryParse(model, out var slot));
        Assert.Equal(expected, slot);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gpt-5")]
    [InlineData("auto")]
    [InlineData("my-opus-finetune")]
    [InlineData("claude-instant")]
    public void Ignores_everything_else(string? model)
    {
        Assert.False(SlotParser.TryParse(model, out _));
    }

    [Theory]
    [InlineData("claude-opus-5-5[1m]", "claude-opus-5-5")]
    [InlineData("claude-haiku-4-5-20251001", "claude-haiku-4-5")]
    [InlineData("claude-sonnet-5-5", "claude-sonnet-5-5")]
    public void Base_model_id_strips_context_and_date_suffixes(string model, string expected)
    {
        Assert.Equal(expected, SlotParser.BaseModelId(model));
    }
}
```

`tests/OmnisRouter.Routing.Tests/Mapping/MappedChainWalkerTests.cs`:
```csharp
using System.Net;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class MappedChainWalkerTests
{
    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly ModelRef A = new(ProviderId.Parse("groq"), "a") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
    private static readonly ModelRef B = new(ProviderId.Parse("nim"), "b") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
    private static readonly ModelRef Vision = new(ProviderId.Parse("nim"), "v") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools | ModelCapabilities.Vision };

    private static ChatRequest Request(RequestCapabilities caps = RequestCapabilities.None) => new()
    {
        Messages = [new Message(Role.User, [new TextPart("x")])],
        CapabilitiesUsed = caps,
        OriginFormat = ClientFormat.Anthropic,
    };

    private static (MappedChainWalker Walker, ProviderBench Bench, ManualTime Time) Make()
    {
        var time = new ManualTime();
        var bench = new ProviderBench(time);
        return (new MappedChainWalker(new MappedCapabilityGuard(), bench), bench, time);
    }

    [Fact]
    public async Task First_working_model_answers()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(Request(), [A, B], (m, _) => Task.FromResult(m.ModelId), default);
        Assert.Equal(A, result.Answered);
        Assert.Equal("a", result.Value);
        Assert.Equal("groq/a: answered", Assert.Single(result.Trail).ToString());
    }

    [Fact]
    public async Task Rate_limit_benches_for_retry_after_and_falls_back()
    {
        var (walker, bench, time) = Make();
        var result = await walker.RunAsync(Request(), [A, B], (m, _) =>
            m == A ? throw new UpstreamHttpException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(41)) : Task.FromResult("ok"), default);

        Assert.Equal(B, result.Answered);
        Assert.Equal("groq/a: skipped: 429, benched 41s", result.Trail[0].ToString());
        Assert.True(bench.IsBenched(A, out _));

        var calls = new List<ModelRef>();
        await walker.RunAsync(Request(), [A, B], (m, _) => { calls.Add(m); return Task.FromResult("ok"); }, default);
        Assert.Equal([B], calls);

        time.Now += TimeSpan.FromSeconds(42);
        Assert.False(bench.IsBenched(A, out _));
    }

    [Fact]
    public async Task Rate_limit_without_retry_after_benches_thirty_seconds()
    {
        var (walker, bench, time) = Make();
        await walker.RunAsync(Request(), [A, B], (m, _) =>
            m == A ? throw new UpstreamHttpException(HttpStatusCode.TooManyRequests, null) : Task.FromResult("ok"), default);
        time.Now += TimeSpan.FromSeconds(29);
        Assert.True(bench.IsBenched(A, out _));
        time.Now += TimeSpan.FromSeconds(2);
        Assert.False(bench.IsBenched(A, out _));
    }

    [Theory]
    [InlineData("5xx")]
    [InlineData("refused")]
    [InlineData("timeout")]
    [InlineData("nokey")]
    public async Task Other_failures_fall_back_without_benching(string kind)
    {
        var (walker, bench, _) = Make();
        Exception failure = kind switch
        {
            "5xx" => new UpstreamHttpException(HttpStatusCode.BadGateway, null),
            "refused" => new HttpRequestException("connection refused"),
            "timeout" => new TimeoutException(),
            _ => new CandidateUnavailableException("no key"),
        };

        var result = await walker.RunAsync(Request(), [A, B], (m, _) => m == A ? throw failure : Task.FromResult("ok"), default);

        Assert.Equal(B, result.Answered);
        Assert.StartsWith("groq/a: skipped: ", result.Trail[0].ToString());
        Assert.False(bench.IsBenched(A, out _));
    }

    [Fact]
    public async Task Vision_request_skips_models_without_vision()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(Request(RequestCapabilities.Vision), [A, Vision], (m, _) => Task.FromResult("ok"), default);
        Assert.Equal(Vision, result.Answered);
        Assert.Equal("groq/a: skipped: vision_unsupported", result.Trail[0].ToString());
    }

    [Fact]
    public async Task Thinking_requests_are_not_refused_by_the_mapped_guard()
    {
        var (walker, _, _) = Make();
        var result = await walker.RunAsync(
            Request(RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.CachePinGuaranteed),
            [A], (m, _) => Task.FromResult("ok"), default);
        Assert.Equal(A, result.Answered);
    }

    [Fact]
    public async Task All_failing_throws_with_the_whole_trail()
    {
        var (walker, _, _) = Make();
        var ex = await Assert.ThrowsAsync<NoMappedModelAvailableException>(() =>
            walker.RunAsync<string>(Request(), [A, B], (_, _) => throw new UpstreamHttpException(HttpStatusCode.InternalServerError, null), default));
        Assert.Equal(2, ex.Trail.Count);
        Assert.Contains("groq/a: skipped: 500", ex.Message);
        Assert.Contains("nim/b: skipped: 500", ex.Message);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        var (walker, _, _) = Make();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            walker.RunAsync<string>(Request(), [A, B], (_, ct) => { ct.ThrowIfCancellationRequested(); return Task.FromResult("x"); }, cts.Token));
    }
}
```

`tests/OmnisRouter.Routing.Tests/Mapping/StreamPrimerTests.cs`:
```csharp
using System.Runtime.CompilerServices;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class StreamPrimerTests
{
    private static async IAsyncEnumerable<int> Source(TimeSpan firstDelay, bool failFirst, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Delay(firstDelay, ct);
        if (failFirst)
        {
            throw new HttpRequestException("boom");
        }

        yield return 1;
        await Task.Delay(50, ct);
        yield return 2;
    }

    [Fact]
    public async Task Replays_the_first_item_then_the_rest()
    {
        var primed = await StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, false), TimeSpan.FromSeconds(5), default);
        var items = new List<int>();
        await foreach (var i in primed)
        {
            items.Add(i);
        }

        Assert.Equal([1, 2], items);
    }

    [Fact]
    public async Task Slow_first_item_is_a_timeout()
    {
        await Assert.ThrowsAsync<TimeoutException>(() =>
            StreamPrimer.PrimeAsync(Source(TimeSpan.FromSeconds(5), false), TimeSpan.FromMilliseconds(100), default));
    }

    [Fact]
    public async Task First_item_failure_surfaces_before_returning()
    {
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, true), TimeSpan.FromSeconds(5), default));
    }

    [Fact]
    public async Task Timer_is_disarmed_after_the_first_item()
    {
        var primed = await StreamPrimer.PrimeAsync(Source(TimeSpan.Zero, false), TimeSpan.FromMilliseconds(20), default);
        await Task.Delay(100);
        var items = new List<int>();
        await foreach (var i in primed)
        {
            items.Add(i);
        }

        Assert.Equal([1, 2], items);
    }
}
```

`tests/OmnisRouter.Routing.Tests/Mapping/MappedRequestShaperTests.cs`:
```csharp
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Routing.Tests.Mapping;

public class MappedRequestShaperTests
{
    private static readonly ProviderId DeepSeek = ProviderId.Parse("deepseek");

    private static ChatRequest WithThinking() => new()
    {
        Model = "claude-opus-5-5",
        Thinking = new ThinkingConfig { Enabled = true, BudgetTokens = 4000 },
        CapabilitiesUsed = RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget,
        OriginFormat = ClientFormat.Anthropic,
        Messages =
        [
            new Message(Role.User, [new TextPart("q")]),
            new Message(Role.Assistant,
            [
                new ThinkingPart { Text = "a", Signature = "sig-anthropic", OriginProvider = ProviderId.Anthropic },
                new ThinkingPart { Text = "d", Signature = "sig-deepseek", OriginProvider = DeepSeek },
                new TextPart("answer"),
            ]),
            new Message(Role.User, [new TextPart("next")]),
        ],
    };

    [Fact]
    public void Anthropic_target_keeps_only_anthropic_thinking()
    {
        var target = new ModelRef(ProviderId.Anthropic, "claude-opus-5-5") { Capabilities = ModelCapabilities.Thinking | ModelCapabilities.Streaming };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        var thinking = shaped.Messages[1].Parts.OfType<ThinkingPart>().ToList();
        Assert.Equal("sig-anthropic", Assert.Single(thinking).Signature);
        Assert.NotNull(shaped.Thinking);
        Assert.True(shaped.CapabilitiesUsed.HasFlag(RequestCapabilities.ThinkingWithSignature));
    }

    [Fact]
    public void Same_provider_target_keeps_its_own_thinking()
    {
        var target = new ModelRef(DeepSeek, "deepseek-v4") { Capabilities = ModelCapabilities.Thinking | ModelCapabilities.Streaming };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        Assert.Equal("sig-deepseek", Assert.Single(shaped.Messages[1].Parts.OfType<ThinkingPart>()).Signature);
    }

    [Fact]
    public void Target_without_thinking_drops_all_thinking_and_the_config()
    {
        var target = new ModelRef(ProviderId.Parse("groq"), "llama") { Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools };
        var shaped = MappedRequestShaper.Shape(WithThinking(), target);
        Assert.Empty(shaped.Messages[1].Parts.OfType<ThinkingPart>());
        Assert.Single(shaped.Messages[1].Parts.OfType<TextPart>());
        Assert.Null(shaped.Thinking);
        Assert.Equal(RequestCapabilities.None, shaped.CapabilitiesUsed & (RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget));
    }

    [Fact]
    public void Request_without_thinking_is_returned_unchanged()
    {
        var plain = new ChatRequest { Messages = [new Message(Role.User, [new TextPart("q")])], OriginFormat = ClientFormat.Anthropic };
        Assert.Same(plain, MappedRequestShaper.Shape(plain, new ModelRef(ProviderId.Parse("groq"), "x")));
    }
}
```

Run: `dotnet test tests/OmnisRouter.Routing.Tests --filter "FullyQualifiedName~Mapping"` → build error.

- [ ] **Step 2: Implement**

`src/OmnisRouter.Routing/Mapping/SlotParser.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>Reads which Claude family a model name belongs to (claude-opus-5-5[1m] is opus).</summary>
public static class SlotParser
{
    private static readonly (string Word, ClaudeSlot Slot)[] Families =
    [
        ("fable", ClaudeSlot.Fable),
        ("opus", ClaudeSlot.Opus),
        ("sonnet", ClaudeSlot.Sonnet),
        ("haiku", ClaudeSlot.Haiku),
    ];

    public static bool TryParse(string? model, out ClaudeSlot slot)
    {
        slot = default;
        if (string.IsNullOrWhiteSpace(model))
        {
            return false;
        }

        var tokens = StripContext(model).Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0 || (tokens.Length > 1 && tokens[0] != "claude"))
        {
            return false;
        }

        foreach (var (word, value) in Families)
        {
            if (tokens.Contains(word))
            {
                slot = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>The model id without a "[1m]" context suffix or a trailing -YYYYMMDD date, for pricing.</summary>
    public static string BaseModelId(string model)
    {
        var name = StripContext(model);
        var dash = name.LastIndexOf('-');
        if (dash > 0 && name.Length - dash - 1 == 8 && name[(dash + 1)..].All(char.IsAsciiDigit))
        {
            name = name[..dash];
        }

        return name;
    }

    private static string StripContext(string model)
    {
        var name = model.Trim().ToLowerInvariant();
        var bracket = name.IndexOf('[');
        return bracket >= 0 ? name[..bracket] : name;
    }
}
```

`src/OmnisRouter.Routing/Mapping/ProviderBench.cs`:
```csharp
using System.Collections.Concurrent;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>Models sitting out a rate limit, keyed by provider/model, until their Retry-After passes.</summary>
public sealed class ProviderBench(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _until = new(StringComparer.OrdinalIgnoreCase);

    public void Bench(ModelRef model, TimeSpan duration) => _until[model.ToString()] = _time.GetUtcNow() + duration;

    public bool IsBenched(ModelRef model, out TimeSpan remaining)
    {
        remaining = TimeSpan.Zero;
        if (!_until.TryGetValue(model.ToString(), out var until))
        {
            return false;
        }

        var left = until - _time.GetUtcNow();
        if (left <= TimeSpan.Zero)
        {
            _until.TryRemove(model.ToString(), out _);
            return false;
        }

        remaining = left;
        return true;
    }
}
```

`src/OmnisRouter.Routing/Mapping/MappedCapabilityGuard.cs`:
```csharp
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// The guard for user-mapped models. The user picked the model, so only what can't be degraded is
/// refused: images to a model that can't see, and tools to a model that can't call them. Thinking and
/// cache pins are degraded by <see cref="MappedRequestShaper"/> instead.
/// </summary>
public sealed class MappedCapabilityGuard : ICapabilityGuard
{
    public GuardResult Check(ChatRequest request, ModelRef candidate)
    {
        if (request.CapabilitiesUsed.HasFlag(RequestCapabilities.Vision) && !candidate.Supports(ModelCapabilities.Vision))
        {
            return GuardResult.Refuse("vision_unsupported", "The mapped model can't take images.");
        }

        if (request.CapabilitiesUsed.HasFlag(RequestCapabilities.Tools) && !candidate.Supports(ModelCapabilities.Tools))
        {
            return GuardResult.Refuse("tools_unsupported", "The mapped model can't call tools.");
        }

        return GuardResult.Ok;
    }
}
```

`src/OmnisRouter.Routing/Mapping/MappedRequestShaper.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// Fits a request to the mapped model it's about to go to. Thinking blocks signed by a different
/// provider are removed (a signature can't be replayed elsewhere). If the target can't think at all,
/// every thinking block and the thinking config go, which is what Claude Code itself sends after a
/// model switch.
/// </summary>
public static class MappedRequestShaper
{
    private const RequestCapabilities ThinkingFlags =
        RequestCapabilities.Thinking | RequestCapabilities.ThinkingWithSignature | RequestCapabilities.NumericReasoningBudget;

    public static ChatRequest Shape(ChatRequest request, ModelRef target)
    {
        var canThink = target.Supports(ModelCapabilities.Thinking);
        var changed = false;
        var messages = new List<Message>(request.Messages.Count);

        foreach (var message in request.Messages)
        {
            var kept = message.Parts
                .Where(p => p is not ThinkingPart t || (canThink && t.OriginProvider == target.Provider))
                .ToList();

            if (kept.Count == message.Parts.Count || kept.Count == 0)
            {
                messages.Add(message);
                continue;
            }

            changed = true;
            messages.Add(message with { Parts = kept });
        }

        if (canThink)
        {
            if (!changed)
            {
                return request;
            }

            var stillSigned = messages.Any(m => m.Parts.OfType<ThinkingPart>().Any(t => t.Signature is not null));
            return request with
            {
                Messages = messages,
                CapabilitiesUsed = stillSigned
                    ? request.CapabilitiesUsed
                    : request.CapabilitiesUsed & ~RequestCapabilities.ThinkingWithSignature,
            };
        }

        if (!changed && request.Thinking is null && (request.CapabilitiesUsed & ThinkingFlags) == 0)
        {
            return request;
        }

        return request with
        {
            Messages = messages,
            Thinking = null,
            CapabilitiesUsed = request.CapabilitiesUsed & ~ThinkingFlags,
        };
    }
}
```

`src/OmnisRouter.Routing/Mapping/StreamPrimer.cs`:
```csharp
using System.Runtime.CompilerServices;

namespace OmnisRouter.Routing.Mapping;

/// <summary>
/// Pulls the first item of a stream (for an upstream client that means the HTTP status is known) under
/// a timeout, so a failure can still fall back to the next model before anything reaches the client.
/// Returns a stream that replays that item and then continues.
/// </summary>
public static class StreamPrimer
{
    public static async Task<IAsyncEnumerable<T>> PrimeAsync<T>(
        IAsyncEnumerable<T> source, TimeSpan firstByteTimeout, CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var enumerator = source.GetAsyncEnumerator(cts.Token);
        cts.CancelAfter(firstByteTimeout);

        bool hasFirst;
        try
        {
            hasFirst = await enumerator.MoveNextAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
            throw new TimeoutException($"No response within {firstByteTimeout.TotalSeconds:0}s.");
        }
        catch
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
            throw;
        }

        cts.CancelAfter(Timeout.InfiniteTimeSpan);
        return Replay(enumerator, hasFirst, cts);
    }

    private static async IAsyncEnumerable<T> Replay<T>(
        IAsyncEnumerator<T> enumerator, bool hasFirst, CancellationTokenSource cts,
        [EnumeratorCancellation] CancellationToken unused = default)
    {
        try
        {
            if (!hasFirst)
            {
                yield break;
            }

            yield return enumerator.Current;
            while (await enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                yield return enumerator.Current;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            cts.Dispose();
        }
    }
}
```

`src/OmnisRouter.Routing/Mapping/MappedChainWalker.cs`:
```csharp
using System.Globalization;
using System.Net;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;

namespace OmnisRouter.Routing.Mapping;

public sealed record ChainAttempt(ModelRef Model, string Outcome)
{
    public override string ToString() => $"{Model}: {Outcome}";
}

public sealed record ChainResult<T>(ModelRef Answered, T Value, IReadOnlyList<ChainAttempt> Trail);

/// <summary>A candidate that can't be tried at all (no key, provider removed).</summary>
public sealed class CandidateUnavailableException(string reason) : Exception(reason);

public sealed class NoMappedModelAvailableException(IReadOnlyList<ChainAttempt> trail)
    : Exception("No mapped model could take the request. " + string.Join("; ", trail))
{
    public IReadOnlyList<ChainAttempt> Trail { get; } = trail;
}

/// <summary>
/// Walks a slot's fallback chain: guard, bench, call. A failure before the attempt returns (for a
/// stream, before its first event) moves on to the next model. A 429 benches the model for its
/// Retry-After, or 30 seconds without one.
/// </summary>
public sealed class MappedChainWalker(ICapabilityGuard guard, ProviderBench bench)
{
    public static readonly TimeSpan DefaultRateLimitBench = TimeSpan.FromSeconds(30);

    public async Task<ChainResult<T>> RunAsync<T>(
        ChatRequest request,
        IReadOnlyList<ModelRef> chain,
        Func<ModelRef, CancellationToken, Task<T>> attempt,
        CancellationToken cancellationToken)
    {
        var trail = new List<ChainAttempt>();
        foreach (var model in chain)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (guard.Check(request, model) is { Allowed: false, Code: var code })
            {
                trail.Add(new ChainAttempt(model, $"skipped: {code}"));
                continue;
            }

            if (bench.IsBenched(model, out var left))
            {
                trail.Add(new ChainAttempt(model, $"skipped: benched {Seconds(left)}s"));
                continue;
            }

            try
            {
                var value = await attempt(model, cancellationToken).ConfigureAwait(false);
                trail.Add(new ChainAttempt(model, "answered"));
                return new ChainResult<T>(model, value, trail);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (UpstreamHttpException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
            {
                var wait = ex.RetryAfter ?? DefaultRateLimitBench;
                bench.Bench(model, wait);
                trail.Add(new ChainAttempt(model, $"skipped: 429, benched {Seconds(wait)}s"));
            }
            catch (UpstreamHttpException ex)
            {
                trail.Add(new ChainAttempt(model, $"skipped: {(int)ex.Status}"));
            }
            catch (TimeoutException)
            {
                trail.Add(new ChainAttempt(model, "skipped: no response in time"));
            }
            catch (OperationCanceledException)
            {
                trail.Add(new ChainAttempt(model, "skipped: timed out"));
            }
            catch (CandidateUnavailableException ex)
            {
                trail.Add(new ChainAttempt(model, $"skipped: {ex.Message}"));
            }
            catch (HttpRequestException)
            {
                trail.Add(new ChainAttempt(model, "skipped: connection failed"));
            }
        }

        throw new NoMappedModelAvailableException(trail);
    }

    private static string Seconds(TimeSpan t) =>
        Math.Ceiling(t.TotalSeconds).ToString(CultureInfo.InvariantCulture);
}
```

- [ ] **Step 3: Run and commit**

Run: `dotnet test tests/OmnisRouter.Routing.Tests` → all pass.
```bash
git add src/OmnisRouter.Routing/Mapping tests/OmnisRouter.Routing.Tests/Mapping
git commit -m "Walk a slot's fallback chain, benching rate-limited models

Reads the Claude family from the model name, guards only what can't be
degraded, and holds the first stream event back so a failure can still
move on to the next model."
```

---

### Task 6: Thinking-signature provenance in the Anthropic adapter

Wave A. Owns: `src/OmnisRouter.Adapters/Anthropic/**`, `tests/OmnisRouter.Adapters.Tests/ThinkingProvenanceTests.cs`.

Thinking that didn't come from Anthropic gets its signature wrapped as `omnis1.<provider>.<signature>` on the way out to Claude Code. On the way back in, the wrapper is removed and the provider is recorded on `ThinkingPart.OriginProvider`, so `MappedRequestShaper` can tell whose thinking it is.

**Files:**
- Create: `src/OmnisRouter.Adapters/Anthropic/ThinkingSignatureTag.cs`
- Modify: `src/OmnisRouter.Adapters/Anthropic/AnthropicAdapter.cs` (ingress `thinking` case ~line 425; `ToClientResponse` and `BuildResponseContentBlock` ~lines 240-310)
- Modify: `src/OmnisRouter.Adapters/Anthropic/AnthropicStream.cs`
- Test: `tests/OmnisRouter.Adapters.Tests/ThinkingProvenanceTests.cs`

**Interfaces:**
- Consumes: `ProviderId`, `ModelDecision.Chosen`.
- Produces: `static class ThinkingSignatureTag { string Wrap(ProviderId origin, string? signature); bool TryUnwrap(string? raw, out ProviderId origin, out string? signature); }`

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Adapters.Tests/ThinkingProvenanceTests.cs`:
```csharp
using System.Text.Json;
using OmnisRouter.Adapters.Anthropic;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;

namespace OmnisRouter.Adapters.Tests;

public class ThinkingProvenanceTests
{
    private static readonly ProviderId DeepSeek = ProviderId.Parse("deepseek");

    private static ModelDecision Decision(ProviderId provider) =>
        new() { Chosen = new ModelRef(provider, "m"), PolicyVersion = "t" };

    [Fact]
    public void Wrap_and_unwrap_round_trip()
    {
        var raw = ThinkingSignatureTag.Wrap(DeepSeek, "abc.def");
        Assert.Equal("omnis1.deepseek.abc.def", raw);
        Assert.True(ThinkingSignatureTag.TryUnwrap(raw, out var origin, out var sig));
        Assert.Equal(DeepSeek, origin);
        Assert.Equal("abc.def", sig);

        Assert.True(ThinkingSignatureTag.TryUnwrap(ThinkingSignatureTag.Wrap(DeepSeek, null), out _, out var empty));
        Assert.Null(empty);
        Assert.False(ThinkingSignatureTag.TryUnwrap("EqQBCkgIAxABGAIiQL", out _, out _));
    }

    [Fact]
    public void Ingress_records_the_origin_from_the_tag()
    {
        var body = JsonDocument.Parse("""
            {"model":"claude-opus-5-5","max_tokens":10,"messages":[
              {"role":"user","content":"hi"},
              {"role":"assistant","content":[
                {"type":"thinking","thinking":"t1","signature":"omnis1.deepseek.xyz"},
                {"type":"thinking","thinking":"t2","signature":"realanthropicsig"},
                {"type":"text","text":"ok"}]},
              {"role":"user","content":"go"}]}
            """).RootElement;

        var request = new AnthropicAdapter().ToInternal(body);
        var thinking = request.Messages[1].Parts.OfType<ThinkingPart>().ToList();

        Assert.Equal(DeepSeek, thinking[0].OriginProvider);
        Assert.Equal("xyz", thinking[0].Signature);
        Assert.Equal(ProviderId.Anthropic, thinking[1].OriginProvider);
        Assert.Equal("realanthropicsig", thinking[1].Signature);
    }

    [Fact]
    public void Non_streaming_egress_wraps_only_foreign_thinking()
    {
        var response = new ChatResponse { Content = [new ThinkingPart { Text = "hm", Signature = null }] };
        var adapter = new AnthropicAdapter();

        var foreign = adapter.ToClientResponse(response, Decision(DeepSeek));
        Assert.Equal("omnis1.deepseek.", foreign.GetProperty("content")[0].GetProperty("signature").GetString());

        var anthropic = adapter.ToClientResponse(response with { Content = [new ThinkingPart { Text = "hm", Signature = "s" }] }, Decision(ProviderId.Anthropic));
        Assert.Equal("s", anthropic.GetProperty("content")[0].GetProperty("signature").GetString());
    }

    [Fact]
    public async Task Streaming_egress_tags_foreign_thinking_blocks()
    {
        var events = new NeutralStreamEvent[]
        {
            new StreamMessageStart(new ModelRef(DeepSeek, "m")),
            new StreamBlockStart(0, "thinking"),
            new StreamThinkingDelta(0, Text: "hm"),
            new StreamBlockStop(0),
            new StreamBlockStart(1, "thinking"),
            new StreamThinkingDelta(1, Signature: "abc"),
            new StreamThinkingDelta(1, Signature: "def"),
            new StreamBlockStop(1),
            new StreamMessageStop(StopReason.EndTurn, new Usage()),
        };

        var signatures = new Dictionary<int, string>();
        await foreach (var item in AnthropicStream.ToClientStream(events.ToAsyncEnumerable(), Decision(DeepSeek), default))
        {
            using var doc = JsonDocument.Parse(item.Data);
            if (doc.RootElement.TryGetProperty("delta", out var delta)
                && delta.TryGetProperty("type", out var type) && type.GetString() == "signature_delta")
            {
                var index = doc.RootElement.GetProperty("index").GetInt32();
                signatures[index] = signatures.GetValueOrDefault(index, "") + delta.GetProperty("signature").GetString();
            }
        }

        Assert.Equal("omnis1.deepseek.", signatures[0]);
        Assert.Equal("omnis1.deepseek.abcdef", signatures[1]);
    }
}
```
`ToAsyncEnumerable()` on an array comes from `System.Linq.AsyncEnumerable` in .NET 10. If the test project doesn't see it, add this helper to the test class instead and call `Async(events)`:
```csharp
private static async IAsyncEnumerable<NeutralStreamEvent> Async(IEnumerable<NeutralStreamEvent> items)
{
    foreach (var item in items)
    {
        yield return item;
        await Task.Yield();
    }
}
```

Run: `dotnet test tests/OmnisRouter.Adapters.Tests --filter ThinkingProvenanceTests` → build error.

- [ ] **Step 2: Implement the tag**

`src/OmnisRouter.Adapters/Anthropic/ThinkingSignatureTag.cs`:
```csharp
using OmnisRouter.Core.Model;

namespace OmnisRouter.Adapters.Anthropic;

/// <summary>
/// Marks a thinking signature that didn't come from Anthropic, so the router knows whose it is when
/// Claude Code sends it back: "omnis1.&lt;provider&gt;.&lt;original signature&gt;".
/// </summary>
public static class ThinkingSignatureTag
{
    private const string Prefix = "omnis1.";

    public static string Wrap(ProviderId origin, string? signature) => $"{Prefix}{origin}.{signature}";

    public static bool TryUnwrap(string? raw, out ProviderId origin, out string? signature)
    {
        origin = default;
        signature = raw;
        if (raw is null || !raw.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var rest = raw[Prefix.Length..];
        var dot = rest.IndexOf('.');
        if (dot <= 0 || !ProviderId.TryParse(rest[..dot], out origin))
        {
            origin = default;
            return false;
        }

        var inner = rest[(dot + 1)..];
        signature = inner.Length == 0 ? null : inner;
        return true;
    }
}
```

- [ ] **Step 3: Ingress**

In `AnthropicAdapter.ParseContentBlock`, the `case "thinking":` block becomes:
```csharp
case "thinking":
{
    var text = blockEl.TryGetProperty("thinking", out var thinkingTextEl) ? thinkingTextEl.GetString() : null;
    var signature = blockEl.TryGetProperty("signature", out var sigEl) ? sigEl.GetString() : null;
    var origin = ProviderId.Anthropic;
    if (ThinkingSignatureTag.TryUnwrap(signature, out var tagged, out var inner))
    {
        origin = tagged;
        signature = inner;
    }

    if (signature is not null)
    {
        thinkingSignatureSeen = true;
    }

    return new ThinkingPart
    {
        Text = text,
        Signature = signature,
        Redacted = false,
        OriginProvider = origin,
    };
}
```

- [ ] **Step 4: Non-streaming egress**

In `ToClientResponse`, call `BuildResponseContentBlock(part, receipt.Chosen.Provider)`, and change the method's signature to `private static JsonObject? BuildResponseContentBlock(ContentPart part, ProviderId chosen)`, with the plain-thinking arm:
```csharp
ThinkingPart thinking => new JsonObject
{
    ["type"] = "thinking",
    ["thinking"] = thinking.Text,
    ["signature"] = chosen == ProviderId.Anthropic ? thinking.Signature : ThinkingSignatureTag.Wrap(chosen, thinking.Signature),
},
```
Leave `BuildContentBlock` (the upstream-direction serializer around line 540) alone.

- [ ] **Step 5: Streaming egress**

In `AnthropicStream.ToClientStream`, after `var modelId = ...` add:
```csharp
var chosen = receipt.Chosen.Provider;
var tag = chosen != ProviderId.Anthropic;
var thinkingBlocks = new HashSet<int>();
var signedBlocks = new HashSet<int>();
```
In `case StreamBlockStart blockStart:` before building, add `if (blockStart.BlockKind == "thinking") { thinkingBlocks.Add(blockStart.Index); }`.
Replace the signature branch of `case StreamThinkingDelta`:
```csharp
if (thinkingDelta.Signature is not null)
{
    var signature = tag && signedBlocks.Add(thinkingDelta.Index)
        ? ThinkingSignatureTag.Wrap(chosen, thinkingDelta.Signature)
        : thinkingDelta.Signature;
    yield return BuildContentBlockDelta(
        thinkingDelta.Index,
        new JsonObject { ["type"] = "signature_delta", ["signature"] = signature });
}
```
At the top of `case StreamBlockStop blockStop:` add:
```csharp
if (tag && thinkingBlocks.Contains(blockStop.Index) && signedBlocks.Add(blockStop.Index))
{
    yield return BuildContentBlockDelta(
        blockStop.Index,
        new JsonObject { ["type"] = "signature_delta", ["signature"] = ThinkingSignatureTag.Wrap(chosen, null) });
}
```

- [ ] **Step 6: Run and commit**

Run: `dotnet test tests/OmnisRouter.Adapters.Tests` → all pass.
```bash
git add src/OmnisRouter.Adapters/Anthropic tests/OmnisRouter.Adapters.Tests/ThinkingProvenanceTests.cs
git commit -m "Tag thinking that didn't come from Anthropic

Claude Code sends thinking blocks back on the next turn. The tag lets the
router drop another provider's signature before it reaches Anthropic,
which would reject it."
```

---

### Task 7: Does Claude Code call count_tokens?

Wave A. Owns: `src/OmnisRouter.Api/Endpoints/CountTokens.cs` (only if needed), `tests/OmnisRouter.Api.Tests/CountTokensTests.cs`.

- [ ] **Step 1: Check against the real client**

Run the router locally, point one Claude Code session at it and look for the path in the router log:
```powershell
cd C:\projects\personal\OmnisRouter
$env:Omnis__BootstrapToken = "probe-token"
dotnet run --project src/OmnisRouter.Api -- --urls http://127.0.0.1:8799 *> $env:TEMP\omnis-probe.log &
$env:ANTHROPIC_BASE_URL = "http://127.0.0.1:8799"
$env:ANTHROPIC_AUTH_TOKEN = "probe-token"
Remove-Item Env:ANTHROPIC_API_KEY -ErrorAction SilentlyContinue
claude -p "say hi" --model haiku
Select-String -Path $env:TEMP\omnis-probe.log -Pattern "count_tokens"
```
This session has no Anthropic key, so the request itself will fail with 503 `no_routable_models`. That's fine, because we only want the paths Claude Code calls. Check `apiKeySource` in Claude Code's first output line before it does anything: it must not be an API key (global rule: nothing bills the API). Stop the router afterwards.

Record the result in the task notes. If `count_tokens` never shows up, mark this task done with "not called, nothing to build" and skip to Step 5.

- [ ] **Step 2 (only if called): Write the failing test**

`tests/OmnisRouter.Api.Tests/CountTokensTests.cs`:
```csharp
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class CountTokensTests
{
    [Fact]
    public async Task Returns_a_local_estimate()
    {
        using var factory = new OmnisApiFactory();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
            db.SaveChanges();
        }

        var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/messages/count_tokens")
        {
            Content = new StringContent("""{"model":"claude-haiku-4-5","messages":[{"role":"user","content":"twelve chars"}]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", "tok");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.GetProperty("input_tokens").GetInt32() > 0);
    }
}
```

- [ ] **Step 3 (only if called): Implement**

`src/OmnisRouter.Api/Endpoints/CountTokens.cs`:
```csharp
using System.Text.Json;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// <c>POST /v1/messages/count_tokens</c>. A local estimate (about four characters a token over the
/// whole body), because a mapped model can't count Anthropic tokens and Claude Code only uses the
/// figure to judge context size.
/// </summary>
public static class CountTokensEndpoint
{
    public static IEndpointRouteBuilder MapCountTokens(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/messages/count_tokens", async (HttpContext http, CancellationToken ct) =>
        {
            JsonElement body;
            try
            {
                body = await http.Request.ReadFromJsonAsync<JsonElement>(ct);
            }
            catch (JsonException)
            {
                throw new OmnisException(400, "invalid_request", "Request body is not valid JSON.");
            }

            var chars = body.GetRawText().Length;
            return Results.Ok(new { input_tokens = Math.Max(1, (int)Math.Ceiling(chars / 4.0)) });
        });
        return app;
    }
}
```
and in `Program.cs` add `app.MapCountTokens();` after `app.MapMessages();`.

- [ ] **Step 4 (only if called): Run**

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter CountTokensTests` → PASS.

- [ ] **Step 5: Commit (or close the task)**

If built:
```bash
git add src/OmnisRouter.Api/Endpoints/CountTokens.cs src/OmnisRouter.Api/Program.cs tests/OmnisRouter.Api.Tests/CountTokensTests.cs
git commit -m "Answer count_tokens with a local estimate"
```
If not built, no commit. Note "Claude Code doesn't call count_tokens against a base URL" in the PR-free hand-off to the lead.

---

### Task 8: The mapped request path

Wave B. Needs Tasks 2, 4, 5 and 6 merged. Owns: `src/OmnisRouter.Api/Mapping/**`, `src/OmnisRouter.Api/Endpoints/MappedRequestHandler.cs`, `src/OmnisRouter.Api/Endpoints/RoutedRequestHandler.cs`, `src/OmnisRouter.Api/Routing/ProviderCredentialResolver.cs`, the `AddOmnisSlotMapping` and startup-reload lines of `Program.cs`, `tests/OmnisRouter.Api.Tests/MappedRoutingTests.cs`.

**Files:**
- Create: `src/OmnisRouter.Api/Mapping/SlotMapStore.cs`
- Create: `src/OmnisRouter.Api/Mapping/MappedPricing.cs`
- Create: `src/OmnisRouter.Api/Mapping/MappingServiceCollectionExtensions.cs`
- Create: `src/OmnisRouter.Api/Endpoints/MappedRequestHandler.cs`
- Modify: `src/OmnisRouter.Api/Endpoints/RoutedRequestHandler.cs`
- Modify: `src/OmnisRouter.Api/Program.cs`
- Test: `tests/OmnisRouter.Api.Tests/MappedRoutingTests.cs`

**Interfaces:**
- Consumes: everything from Tasks 1, 2, 4, 5, 6.
- Produces:
  - `sealed record MappedModelInfo(decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok, ModelCapabilities? Capabilities)`
  - `sealed record SlotMapSnapshot(IReadOnlyDictionary<ProviderId, ProviderEndpoint> Endpoints, IReadOnlyDictionary<string, MappedModelInfo> Models, IReadOnlyDictionary<ClaudeSlot, IReadOnlyList<ModelRef>> Chains)` with `static Empty`
  - `sealed class SlotMapStore(RoutingDefaults defaults) { SlotMapSnapshot Current; Task ReloadAsync(OmnisRouterDbContext db, CancellationToken ct); }`
  - `IServiceCollection AddOmnisSlotMapping(this IServiceCollection)`
  - Receipt headers: `X-Omnis-Selection` (`mapped`/`scored`), and on mapped responses `X-Omnis-Requested-Model` and `X-Omnis-Fallback`.
  - Log entries: `Selection = "scored"` on every scorer entry, and the mapped fields on mapped ones.

- [ ] **Step 1: Write the failing end-to-end tests**

`tests/OmnisRouter.Api.Tests/MappedRoutingTests.cs`. Two fake upstreams sit behind the named compatible HttpClient, and the fake routes by host:
```csharp
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Model;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Tests;

public class MappedRoutingTests
{
    private const string OpenAiOk =
        """{"id":"x","object":"chat.completion","created":0,"model":"m","choices":[{"index":0,"message":{"role":"assistant","content":"from-groq"},"finish_reason":"stop"}],"usage":{"prompt_tokens":1000,"completion_tokens":100,"total_tokens":1100}}""";

    private sealed class FakeProviders : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        public HttpStatusCode GroqStatus { get; set; } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "groq.test" && GroqStatus != HttpStatusCode.OK)
            {
                var limited = new HttpResponseMessage(GroqStatus) { Content = new StringContent("{}") };
                limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(41));
                return Task.FromResult(limited);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(OpenAiOk, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class Factory(FakeProviders fake) : OmnisApiFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(UpstreamClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake));
        }
    }

    private static async Task SeedAsync(Factory factory, params (string Id, string Host)[] chain)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
        var position = 0;
        foreach (var (id, host) in chain)
        {
            var pid = ProviderId.Parse(id);
            db.ProviderEndpoints.Add(new ProviderEndpointRow
            {
                TenantId = "default", Id = pid, Kind = ProviderKind.OpenAiCompatible, DisplayName = id,
                BaseUrl = $"https://{host}/v1/", Auth = AuthHeaderStyle.None,
                Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools, FirstByteTimeoutSeconds = 30,
                CreatedAt = DateTimeOffset.UnixEpoch,
            });
            db.ProviderModels.Add(new ProviderModelRow { TenantId = "default", ProviderId = pid, ModelId = "m", InputUsdPerMTok = 0.10m, OutputUsdPerMTok = 0.50m, Source = "manual" });
            db.SlotMapEntries.Add(new SlotMapEntry { TenantId = "default", Slot = ClaudeSlot.Haiku, Position = position++, ProviderId = pid, ModelId = "m" });
        }

        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
    }

    private static HttpRequestMessage Messages(string model) => new(HttpMethod.Post, "/v1/messages")
    {
        Content = new StringContent(
            $$"""{"model":"{{model}}","max_tokens":50,"messages":[{"role":"user","content":"hi"}]}""",
            Encoding.UTF8, "application/json"),
        Headers = { Authorization = new("Bearer", "tok") },
    };

    [Fact]
    public async Task Mapped_haiku_goes_to_the_mapped_provider_with_no_anthropic_key()
    {
        var fake = new FakeProviders();
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mapped", response.Headers.GetValues("X-Omnis-Selection").Single());
        Assert.Equal("claude-haiku-4-5", response.Headers.GetValues("X-Omnis-Requested-Model").Single());
        Assert.Equal("groq/m", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Equal(["groq.test"], fake.Hosts);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("from-groq", body.GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Rate_limited_first_model_falls_back_and_the_trail_is_logged()
    {
        var fake = new FakeProviders { GroqStatus = HttpStatusCode.TooManyRequests };
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"), ("nim", "nim.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5-20251001"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("nim/m", response.Headers.GetValues("X-Omnis-Model").Single());
        Assert.Contains("groq/m: skipped: 429, benched 41s", response.Headers.GetValues("X-Omnis-Fallback").Single());

        using var scope = factory.Services.CreateScope();
        var entry = await scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>().DecisionLogEntries.SingleAsync();
        Assert.Equal("mapped", entry.Selection);
        Assert.Equal(0m, entry.ActualCostDeltaVsBigUsd);
        Assert.Equal((1000 * 0.10m + 100 * 0.50m) / 1_000_000m, entry.ActualCostUsd);
        Assert.NotNull(entry.MappedSavingUsd);
        Assert.True(entry.MappedSavingUsd > 0m);
        Assert.Contains("nim/m: answered", entry.FallbackTrail);
    }

    [Fact]
    public async Task Everything_failing_is_a_503_listing_the_trail()
    {
        var fake = new FakeProviders { GroqStatus = HttpStatusCode.TooManyRequests };
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("no_mapped_model_available", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unmapped_slot_still_uses_the_scorer()
    {
        var fake = new FakeProviders();
        using var factory = new Factory(fake);
        await SeedAsync(factory, ("groq", "groq.test"));

        var response = await factory.CreateClient().SendAsync(Messages("claude-opus-5-5"));

        // No built-in key is configured, so the scorer path reports that, and nothing reached the fake.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("no_routable_models", await response.Content.ReadAsStringAsync());
        Assert.Empty(fake.Hosts);
    }
}
```
The test for "the saving is positive" relies on the pricing snapshot having `anthropic/claude-haiku-4-5` (it does: `config/pricing/2026-10-19.yaml`).

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter MappedRoutingTests` → build error.

- [ ] **Step 2: SlotMapStore and MappedPricing**

`src/OmnisRouter.Api/Mapping/SlotMapStore.cs`:
```csharp
using Microsoft.EntityFrameworkCore;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing;
using OmnisRouter.Store;

namespace OmnisRouter.Api.Mapping;

public sealed record MappedModelInfo(decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok, ModelCapabilities? Capabilities);

public sealed record SlotMapSnapshot(
    IReadOnlyDictionary<ProviderId, ProviderEndpoint> Endpoints,
    IReadOnlyDictionary<string, MappedModelInfo> Models,
    IReadOnlyDictionary<ClaudeSlot, IReadOnlyList<ModelRef>> Chains)
{
    public static SlotMapSnapshot Empty { get; } = new(
        new Dictionary<ProviderId, ProviderEndpoint>(),
        new Dictionary<string, MappedModelInfo>(StringComparer.OrdinalIgnoreCase),
        new Dictionary<ClaudeSlot, IReadOnlyList<ModelRef>>());
}

/// <summary>
/// In-memory copy of the providers, models and slot chains, so the request path never queries the
/// store. Reloaded at startup and after every management write.
/// </summary>
public sealed class SlotMapStore(RoutingDefaults defaults)
{
    internal const string Tenant = "default";

    private const ModelCapabilities AnthropicCapabilities =
        ModelCapabilities.Vision | ModelCapabilities.Tools | ModelCapabilities.ParallelTools | ModelCapabilities.StrictSchema
        | ModelCapabilities.PromptCachePin | ModelCapabilities.Thinking | ModelCapabilities.Streaming;

    private volatile SlotMapSnapshot _current = SlotMapSnapshot.Empty;

    public SlotMapSnapshot Current => _current;

    public async Task ReloadAsync(OmnisRouterDbContext db, CancellationToken ct)
    {
        var endpoints = (await db.ProviderEndpoints.AsNoTracking().Where(p => p.TenantId == Tenant).ToListAsync(ct))
            .ToDictionary(r => r.Id, r => r.ToEndpoint());
        var models = (await db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant).ToListAsync(ct))
            .ToDictionary(
                m => $"{m.ProviderId}/{m.ModelId}",
                m => new MappedModelInfo(m.InputUsdPerMTok, m.OutputUsdPerMTok, m.Capabilities),
                StringComparer.OrdinalIgnoreCase);
        var chains = (await db.SlotMapEntries.AsNoTracking().Where(s => s.TenantId == Tenant).ToListAsync(ct))
            .GroupBy(s => s.Slot)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ModelRef>)g.OrderBy(s => s.Position)
                    .Select(s => ToModelRef(s.ProviderId, s.ModelId, endpoints, models))
                    .ToList());

        _current = new SlotMapSnapshot(endpoints, models, chains);
    }

    private ModelRef ToModelRef(
        ProviderId provider, string modelId,
        IReadOnlyDictionary<ProviderId, ProviderEndpoint> endpoints,
        IReadOnlyDictionary<string, MappedModelInfo> models)
    {
        var catalogued = defaults.CandidatePool.FirstOrDefault(m =>
            m.Provider == provider && string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
        if (catalogued is not null)
        {
            return catalogued;
        }

        var capabilities =
            models.TryGetValue($"{provider}/{modelId}", out var info) && info.Capabilities is { } own ? own
            : endpoints.TryGetValue(provider, out var endpoint) ? endpoint.Capabilities
            : provider == ProviderId.Anthropic ? AnthropicCapabilities
            : ModelCapabilities.Streaming | ModelCapabilities.Tools;

        return new ModelRef(provider, modelId) { Capabilities = capabilities };
    }
}
```

`src/OmnisRouter.Api/Mapping/MappedPricing.cs`:
```csharp
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing.Mapping;

namespace OmnisRouter.Api.Mapping;

/// <summary>
/// Prices a mapped request. User-added models use their per-million prices, with cache tokens charged
/// at the input rate, since these providers don't publish separate cache rates the router can rely on.
/// Built-ins use the pinned snapshot. Unknown prices are null, never guessed.
/// </summary>
internal static class MappedPricing
{
    public static decimal? CostUsd(ModelRef model, Usage usage, SlotMapSnapshot snapshot, IPricingBook pricing)
    {
        if (snapshot.Models.TryGetValue(model.ToString(), out var info)
            && info.InputUsdPerMTok is { } input && info.OutputUsdPerMTok is { } output)
        {
            var promptTokens = (decimal)usage.InputTokens + usage.CacheCreationTokens + usage.CacheReadTokens;
            return (input * promptTokens + output * usage.OutputTokens) / 1_000_000m;
        }

        return model.Provider.IsBuiltIn ? TrySnapshot(model, usage, pricing) : null;
    }

    /// <summary>What the Claude model Claude Code asked for would have cost on the same usage.</summary>
    public static decimal? RequestedCostUsd(string requestedModel, Usage usage, IPricingBook pricing) =>
        TrySnapshot(new ModelRef(ProviderId.Anthropic, SlotParser.BaseModelId(requestedModel)), usage, pricing);

    private static decimal? TrySnapshot(ModelRef model, Usage usage, IPricingBook pricing)
    {
        try
        {
            return pricing.EstimateUsd(model, usage);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }
}
```

`src/OmnisRouter.Api/Mapping/MappingServiceCollectionExtensions.cs`:
```csharp
using OmnisRouter.Routing.Mapping;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Mapping;

public static class MappingServiceCollectionExtensions
{
    public static IServiceCollection AddOmnisSlotMapping(this IServiceCollection services)
    {
        services.AddOmnisCompatibleUpstreams();
        services.AddSingleton<SlotMapStore>();
        services.AddSingleton(_ => new ProviderBench());
        services.AddSingleton(sp => new MappedChainWalker(new MappedCapabilityGuard(), sp.GetRequiredService<ProviderBench>()));
        return services;
    }
}
```

- [ ] **Step 3: Make the shared pieces of RoutedRequestHandler reachable**

In `RoutedRequestHandler.cs`:
- change `private readonly record struct AttributionTags` to `internal readonly record struct AttributionTags`
- change `private static DecisionLogEntry BuildLogEntry(` to `internal static DecisionLogEntry BuildLogEntry(`
- in `BuildLogEntry`'s initializer add `Selection = "scored",`
- in `WriteReceiptHeaders` add `h["X-Omnis-Selection"] = d.Reason == RoutingReason.SlotMapped ? "mapped" : "scored";`
- make `ChosenProvider = d.Chosen.Provider` unchanged (already a `ProviderId` after Task 1).

Then reorder the top of `ExecuteAsync`: move the `switch (policyState.Evaluate(...))` block so it runs straight after `var tags = ReadTags(http.Request);` (before credentials and routing). The gate doesn't depend on the decision, and a free-only user has no built-in keys, so `BuildContext` would throw 503 before the gate. Then insert the mapped branch right after the gate:
```csharp
if (format == ClientFormat.Anthropic
    && SlotParser.TryParse(request.Model, out var slot)
    && http.RequestServices.GetService<SlotMapStore>() is { } slotMaps
    && slotMaps.Current.Chains.TryGetValue(slot, out var chain)
    && chain.Count > 0)
{
    var services = http.RequestServices;
    return await MappedRequestHandler.ExecuteAsync(
        http, adapter, request, requestHash, tags, chain, slotMaps.Current,
        upstreams.GroupBy(u => u.Provider).ToDictionary(g => g.Key, g => g.First()),
        services.GetRequiredService<IUpstreamClientFactory>(),
        credentials, materializer,
        services.GetRequiredService<MappedChainWalker>(),
        decisionLog, pricing, policyState, stopwatch, cancellationToken);
}
```
(add `using OmnisRouter.Api.Mapping; using OmnisRouter.Routing.Mapping; using OmnisRouter.Upstream.Providers;`).

- [ ] **Step 4: MappedRequestHandler**

`src/OmnisRouter.Api/Endpoints/MappedRequestHandler.cs`:
```csharp
using System.Diagnostics;
using System.Runtime.CompilerServices;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Api.Routing;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Routing.Mapping;
using OmnisRouter.Upstream.Providers;
using OmnisRouter.Vigil;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// Serves an Anthropic-format request whose Claude family has a slot map: walk the chain, answer
/// from the first model that takes it, and log a "mapped" receipt. Cache hygiene doesn't run here:
/// its maths is Anthropic's cache pricing, which doesn't apply to these providers.
/// </summary>
internal static class MappedRequestHandler
{
    internal const string PolicyVersion = "slotmap-v1";
    private static readonly TimeSpan BuiltInFirstByteTimeout = TimeSpan.FromSeconds(30);

    public static async Task<IResult> ExecuteAsync(
        HttpContext http,
        IFormatAdapter adapter,
        ChatRequest request,
        string requestHash,
        RoutedRequestHandler.AttributionTags tags,
        IReadOnlyList<ModelRef> chain,
        SlotMapSnapshot snapshot,
        IReadOnlyDictionary<ProviderId, IUpstreamClient> builtIns,
        IUpstreamClientFactory factory,
        IProviderCredentialResolver credentials,
        IImageMaterializer materializer,
        MappedChainWalker walker,
        IDecisionLog decisionLog,
        IPricingBook pricing,
        VigilPolicyState policyState,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var requestedModel = request.Model ?? string.Empty;

        try
        {
            if (request.Stream)
            {
                var result = await walker.RunAsync(request, chain, async (model, token) =>
                {
                    var prepared = await PrepareAsync(model, request, snapshot, builtIns, factory, credentials, materializer, token);
                    var events = prepared.Client.StreamAsync(prepared.Request, model, prepared.Credential, token);
                    return await StreamPrimer.PrimeAsync(events, prepared.FirstByteTimeout, token);
                }, cancellationToken);

                var decision = Decision(result.Answered, pricing);
                WriteHeaders(http.Response, decision, requestedModel, result.Trail);
                var logged = LogWhenDone(result.Value, entryFor: usage => Entry(
                    request, decision, requestHash, usage, tags, pricing, snapshot, requestedModel, result.Trail, stopwatch, cancellationToken),
                    decisionLog, policyState, tags, cancellationToken);
                return TypedResults.ServerSentEvents(adapter.ToClientStream(logged, decision, cancellationToken));
            }

            var answer = await walker.RunAsync(request, chain, async (model, token) =>
            {
                var prepared = await PrepareAsync(model, request, snapshot, builtIns, factory, credentials, materializer, token);
                return await prepared.Client.SendAsync(prepared.Request, model, prepared.Credential, token);
            }, cancellationToken);

            var chosen = Decision(answer.Answered, pricing);
            WriteHeaders(http.Response, chosen, requestedModel, answer.Trail);
            var entry = Entry(request, chosen, requestHash, answer.Value.Usage, tags, pricing, snapshot, requestedModel, answer.Trail, stopwatch, cancellationToken);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, cancellationToken);
            var json = adapter.ToClientResponse(answer.Value, chosen);
            return Results.Content(json.GetRawText(), "application/json");
        }
        catch (NoMappedModelAvailableException ex)
        {
            var failed = Entry(request, Decision(chain[^1], pricing), requestHash, usage: null, tags, pricing, snapshot,
                requestedModel, ex.Trail, stopwatch, CancellationToken.None);
            await decisionLog.AppendAsync(failed, CancellationToken.None);
            throw new OmnisException(503, "no_mapped_model_available", ex.Message);
        }
    }

    private sealed record Prepared(IUpstreamClient Client, ProviderCredential Credential, ChatRequest Request, TimeSpan FirstByteTimeout);

    private static async Task<Prepared> PrepareAsync(
        ModelRef model, ChatRequest request, SlotMapSnapshot snapshot,
        IReadOnlyDictionary<ProviderId, IUpstreamClient> builtIns, IUpstreamClientFactory factory,
        IProviderCredentialResolver credentials, IImageMaterializer materializer, CancellationToken ct)
    {
        IUpstreamClient client;
        TimeSpan timeout;
        bool needsKey;

        if (snapshot.Endpoints.TryGetValue(model.Provider, out var endpoint))
        {
            client = factory.Create(endpoint);
            timeout = endpoint.FirstByteTimeout;
            needsKey = endpoint.Auth != AuthHeaderStyle.None;
        }
        else if (builtIns.TryGetValue(model.Provider, out var builtIn))
        {
            client = builtIn;
            timeout = BuiltInFirstByteTimeout;
            needsKey = true;
        }
        else
        {
            throw new CandidateUnavailableException("provider not configured");
        }

        ProviderCredential credential;
        if (needsKey)
        {
            try
            {
                credential = await credentials.ResolveAsync(RoutedRequestHandler.DefaultTenant, model.Provider, ct);
            }
            catch (OmnisException ex) when (ex.Code == "no_provider_key")
            {
                throw new CandidateUnavailableException("no key");
            }
        }
        else
        {
            credential = new ProviderCredential(model.Provider, string.Empty);
        }

        var shaped = MappedRequestShaper.Shape(request, model);
        if (model.Provider != ProviderId.OpenAI)
        {
            shaped = await materializer.MaterializeAsync(shaped, ct);
        }

        return new Prepared(client, credential, shaped, timeout);
    }

    private static ModelDecision Decision(ModelRef answered, IPricingBook pricing) => new()
    {
        Chosen = answered,
        PolicyVersion = PolicyVersion,
        Confidence = 1,
        Decision = RoutingDecisionKind.Routed,
        Reason = RoutingReason.SlotMapped,
        PricingSnapshotDate = pricing.SnapshotDate,
    };

    private static void WriteHeaders(HttpResponse response, ModelDecision decision, string requestedModel, IReadOnlyList<ChainAttempt> trail)
    {
        RoutedRequestHandler.WriteReceiptHeaders(response, decision);
        response.Headers["X-Omnis-Requested-Model"] = Cap(requestedModel, 200);
        response.Headers["X-Omnis-Fallback"] = Cap(string.Join("; ", trail), 1000);
    }

    private static DecisionLogEntry Entry(
        ChatRequest request, ModelDecision decision, string requestHash, Usage? usage,
        RoutedRequestHandler.AttributionTags tags, IPricingBook pricing, SlotMapSnapshot snapshot,
        string requestedModel, IReadOnlyList<ChainAttempt> trail, Stopwatch stopwatch, CancellationToken ct)
    {
        var outcome = usage is not null ? RequestOutcome.Success
            : ct.IsCancellationRequested ? RequestOutcome.Cancelled
            : RequestOutcome.UpstreamError;
        var entry = RoutedRequestHandler.BuildLogEntry(request, decision, requestHash, outcome, stopwatch.ElapsedMilliseconds, usage, tags, pricing);

        var cost = usage is null ? null : MappedPricing.CostUsd(decision.Chosen, usage, snapshot, pricing);
        var requested = usage is null ? null : MappedPricing.RequestedCostUsd(requestedModel, usage, pricing);

        return entry with
        {
            Selection = "mapped",
            RequestedModel = Cap(requestedModel, 200),
            FallbackTrail = Cap(string.Join("; ", trail), 1000),
            EstCostUsd = 0m,
            EstCostDeltaVsBigUsd = 0m,
            ActualCostUsd = cost,
            ActualCostDeltaVsBigUsd = usage is null ? null : 0m,
            MappedSavingUsd = cost is { } c && requested is { } r ? r - c : null,
        };
    }

    private static async IAsyncEnumerable<NeutralStreamEvent> LogWhenDone(
        IAsyncEnumerable<NeutralStreamEvent> source,
        Func<Usage?, DecisionLogEntry> entryFor,
        IDecisionLog decisionLog,
        VigilPolicyState policyState,
        RoutedRequestHandler.AttributionTags tags,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Usage? usage = null;
        try
        {
            await foreach (var e in source.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                if (e is StreamMessageStop stop)
                {
                    usage = stop.Usage;
                }

                yield return e;
            }
        }
        finally
        {
            var entry = entryFor(usage);
            policyState.RecordSpend(tags.Project, entry.ActualCostUsd ?? 0m);
            await decisionLog.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static string Cap(string value, int max) => value.Length > max ? value[..max] : value;
}
```

In `Program.cs`:
- after `builder.Services.AddOmnisOpenRouterUpstream();` add `builder.Services.AddOmnisSlotMapping();` (and `using OmnisRouter.Api.Mapping;`)
- inside the startup scope, after `db.Database.Migrate();`, add:
```csharp
scope.ServiceProvider.GetRequiredService<SlotMapStore>().ReloadAsync(db, CancellationToken.None).GetAwaiter().GetResult();
```

- [ ] **Step 5: Credential resolver by ProviderId**

`ProviderCredentialResolver` already takes `ProviderId` after Task 1. Confirm `ResolveAsync` filters on `k.Provider == provider`, so it works for any slug. No code change, but add this test to `MappedRoutingTests` to prove a keyed user-added provider sends its key:
```csharp
[Fact]
public async Task Keyed_provider_sends_its_key()
{
    var fake = new FakeProviders();
    using var factory = new Factory(fake);
    await SeedAsync(factory, ("groq", "groq.test"));
    using (var scope = factory.Services.CreateScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
        var row = await db.ProviderEndpoints.SingleAsync();
        row.Auth = AuthHeaderStyle.Bearer;
        db.ProviderKeys.Add(new ProviderKey { Id = "k", TenantId = "default", Provider = ProviderId.Parse("groq"), Label = "g", ApiKey = "gsk-test", KeyVersion = 1, CreatedAt = DateTimeOffset.UnixEpoch });
        await db.SaveChangesAsync();
        await factory.Services.GetRequiredService<SlotMapStore>().ReloadAsync(db, default);
    }

    var response = await factory.CreateClient().SendAsync(Messages("claude-haiku-4-5"));
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
}
```
Extend `FakeProviders` to record `request.Headers.Authorization?.ToString()` in a `List<string?> Auth` and assert `"Bearer gsk-test"` is in it.

- [ ] **Step 6: Run everything**

Run: `dotnet test OmnisRouter.slnx`
Expected: all green. Moving the governance gate before routing may change the order of two errors in older tests: a request that is both over budget and unroutable now gets 402/403 rather than 503. If a test asserted the old order, update it and say so in the commit message.

- [ ] **Step 7: Commit**

```bash
git add src/OmnisRouter.Api tests/OmnisRouter.Api.Tests/MappedRoutingTests.cs
git commit -m "Route mapped Claude slots to the user's chosen models

A request whose Claude family has a slot map goes down that chain instead
of through the scorer. The receipt says mapped, names the model Claude
Code asked for, and records what it saved and which models were skipped.
The governance gate now runs before routing, so a capped or killed scope
is refused even when nothing is routable."
```

---

### Task 9: Management API for presets, providers and slots

Wave B. Needs Tasks 2, 3 and 4. Owns: `src/OmnisRouter.Api/Endpoints/ModelMappingEndpoints.cs`, `src/OmnisRouter.Api/Endpoints/Keys.cs`, the `app.MapModelMapping();` line of `Program.cs`, `tests/OmnisRouter.Api.Tests/ModelMappingEndpointTests.cs`. It calls `SlotMapStore.ReloadAsync` from Task 8. If Task 8 isn't merged yet, create `SlotMapStore` exactly as written in Task 8 Step 2 and let the lead resolve the duplicate when merging.

**Files:**
- Create: `src/OmnisRouter.Api/Endpoints/ModelMappingEndpoints.cs`
- Modify: `src/OmnisRouter.Api/Endpoints/Keys.cs` (accept any configured provider id)
- Modify: `src/OmnisRouter.Api/Program.cs`
- Test: `tests/OmnisRouter.Api.Tests/ModelMappingEndpointTests.cs`

**Interfaces (the wire contract Tasks 11 and 12 build on; snake_case JSON):**
- `GET /v1/presets` returns `[{ "id", "display_name", "kind", "base_url", "auth", "key_url", "models": [{ "id", "input_usd_per_mtok", "output_usd_per_mtok" }] }]`. Here `kind` is `"openai_compatible"` or `"anthropic_compatible"`, and `auth` is `"bearer"`, `"x_api_key"` or `"none"`.
- `GET /v1/providers` returns `[{ "id", "built_in", "kind", "display_name", "base_url", "auth", "preset_id", "first_byte_timeout_seconds", "has_key", "models": [{ "id", "input_usd_per_mtok", "output_usd_per_mtok", "source" }] }]`. Built-ins are listed first, with their catalogue models (source `"catalog"`) and prices from the pinned snapshot converted to per-million.
- `POST /v1/providers` takes `{ "preset_id"?, "id"?, "kind"?, "display_name"?, "base_url"?, "auth"?, "api_key"? }` and returns 201 with the provider. Either `preset_id` is set, or all of `id`, `kind`, `display_name`, `base_url` and `auth` are.
- `PATCH /v1/providers/{id}` takes `{ "display_name"?, "base_url"?, "first_byte_timeout_seconds"? }` and returns 200 with the provider.
- `DELETE /v1/providers/{id}` returns 200 `{ "removed_slot_entries": n }`. It also removes the provider's models, keys and slot entries.
- `POST /v1/providers/{id}/models/refresh` returns 200 with the provider. Discovered models are added, and existing prices are never overwritten. Local endpoints (auth `none`) get price 0 on new models.
- `POST /v1/providers/{id}/test` takes `{ "model"? }` and returns 200 `{ "ok": bool, "model": string, "latency_ms": int, "error": string? }`.
- `GET /v1/slots` returns `{ "fable": ["provider/model", ...], "opus": [...], "sonnet": [...], "haiku": [...] }`.
- `PUT /v1/slots` takes the same shape and returns 200 with it. The whole map is replaced. Each entry must be `provider/model` with a known provider (built-in or added), at most 5 per slot, and no duplicates within a slot.
- `POST /v1/keys`: `provider` may be any built-in or added provider id.
- Errors use the existing `OmnisException` codes: `invalid_request` (400), `not_found` (404), `conflict` (409).

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Api.Tests/ModelMappingEndpointTests.cs`:
```csharp
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Model;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class ModelMappingEndpointTests
{
    private static HttpClient Client(OmnisApiFactory factory)
    {
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OmnisRouterDbContext>();
            db.RouterTokens.Add(new RouterToken { Id = "t", TenantId = "default", HashedToken = RouterTokenHasher.Hash("tok"), Name = "t", CreatedAt = DateTimeOffset.UnixEpoch });
            db.SaveChanges();
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", "tok");
        return client;
    }

    [Fact]
    public async Task Presets_are_listed()
    {
        using var factory = new OmnisApiFactory();
        var presets = await Client(factory).GetFromJsonAsync<JsonElement>("/v1/presets");
        Assert.Contains(presets.EnumerateArray(), p => p.GetProperty("id").GetString() == "ollama");
    }

    [Fact]
    public async Task Add_from_preset_then_map_a_slot_then_delete()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        var created = await client.PostAsJsonAsync("/v1/providers", new { preset_id = "ollama" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var providers = await client.GetFromJsonAsync<JsonElement>("/v1/providers");
        var ollama = providers.EnumerateArray().Single(p => p.GetProperty("id").GetString() == "ollama");
        Assert.False(ollama.GetProperty("built_in").GetBoolean());
        Assert.Contains(providers.EnumerateArray(), p => p.GetProperty("id").GetString() == "anthropic" && p.GetProperty("built_in").GetBoolean());

        var put = await client.PutAsJsonAsync("/v1/slots", new { haiku = new[] { "ollama/qwen3-coder:14b" } });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.True(factory.Services.GetRequiredService<SlotMapStore>().Current.Chains.ContainsKey(ClaudeSlot.Haiku));

        var slots = await client.GetFromJsonAsync<JsonElement>("/v1/slots");
        Assert.Equal("ollama/qwen3-coder:14b", slots.GetProperty("haiku")[0].GetString());
        Assert.Equal(0, slots.GetProperty("opus").GetArrayLength());

        var deleted = await client.DeleteAsync("/v1/providers/ollama");
        var body = await deleted.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, body.GetProperty("removed_slot_entries").GetInt32());
        Assert.False(factory.Services.GetRequiredService<SlotMapStore>().Current.Chains.ContainsKey(ClaudeSlot.Haiku));
    }

    [Theory]
    [InlineData("""{"haiku":["nope/model"]}""")]
    [InlineData("""{"haiku":["no-slash"]}""")]
    [InlineData("""{"haiku":["anthropic/a","anthropic/b","anthropic/c","anthropic/d","anthropic/e","anthropic/f"]}""")]
    [InlineData("""{"haiku":["anthropic/a","anthropic/a"]}""")]
    [InlineData("""{"turbo":["anthropic/a"]}""")]
    public async Task Bad_slot_maps_are_rejected(string json)
    {
        using var factory = new OmnisApiFactory();
        var response = await Client(factory).PutAsync("/v1/slots", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Custom_provider_needs_every_field_and_cannot_shadow_a_built_in()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/providers", new { id = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "openai", kind = "openai_compatible", display_name = "x", base_url = "https://x.test/v1/", auth = "bearer" })).StatusCode);

        var ok = await client.PostAsJsonAsync("/v1/providers",
            new { id = "my-vllm", kind = "openai_compatible", display_name = "My vLLM", base_url = "https://vllm.test/v1/", auth = "bearer", api_key = "secret" });
        Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        var created = await ok.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(created.GetProperty("has_key").GetBoolean());
        Assert.DoesNotContain("secret", await ok.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/v1/providers",
            new { id = "my-vllm", kind = "openai_compatible", display_name = "x", base_url = "https://vllm.test/v1/", auth = "bearer" })).StatusCode);
    }

    [Fact]
    public async Task Keys_accept_added_providers()
    {
        using var factory = new OmnisApiFactory();
        var client = Client(factory);
        await client.PostAsJsonAsync("/v1/providers", new { preset_id = "groq" });

        var key = await client.PostAsJsonAsync("/v1/keys", new { provider = "groq", label = "g", api_key = "gsk" });
        Assert.Equal(HttpStatusCode.Created, key.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.PostAsJsonAsync("/v1/keys", new { provider = "unknown", label = "u", api_key = "k" })).StatusCode);
    }
}
```

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter ModelMappingEndpointTests` → build error.

- [ ] **Step 2: Implement the endpoints**

`src/OmnisRouter.Api/Endpoints/ModelMappingEndpoints.cs`:
```csharp
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Core.Abstractions;
using OmnisRouter.Core.Model;
using OmnisRouter.Routing;
using OmnisRouter.Routing.Mapping.Presets;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;
using OmnisRouter.Upstream.Providers;

namespace OmnisRouter.Api.Endpoints;

/// <summary>
/// Management API for user-added providers and Claude slot maps (spec 2026-12-11, section 3). Never
/// returns a key value. Every write reloads <see cref="SlotMapStore"/>.
/// </summary>
public static class ModelMappingEndpoints
{
    private const string Tenant = SlotMapStore.Tenant;
    private const int MaxChainLength = 5;

    public static IEndpointRouteBuilder MapModelMapping(this IEndpointRouteBuilder app)
    {
        app.MapGet("/v1/presets", () => Results.Ok(PresetCatalog.All.Select(PresetJson)));
        app.MapGet("/v1/providers", ListProvidersAsync);
        app.MapPost("/v1/providers", CreateProviderAsync);
        app.MapPatch("/v1/providers/{id}", UpdateProviderAsync);
        app.MapDelete("/v1/providers/{id}", DeleteProviderAsync);
        app.MapPost("/v1/providers/{id}/models/refresh", RefreshModelsAsync);
        app.MapPost("/v1/providers/{id}/test", TestProviderAsync);
        app.MapGet("/v1/slots", GetSlotsAsync);
        app.MapPut("/v1/slots", PutSlotsAsync);
        return app;
    }

    private static object PresetJson(ProviderPreset p) => new
    {
        id = p.Id.Value,
        display_name = p.DisplayName,
        kind = KindWire(p.Kind),
        base_url = p.BaseUrl,
        auth = AuthWire(p.Auth),
        key_url = p.KeyUrl,
        models = p.Models.Select(m => new { id = m.Id, input_usd_per_mtok = m.InputUsdPerMTok, output_usd_per_mtok = m.OutputUsdPerMTok }),
    };

    private static async Task<IResult> ListProvidersAsync(
        OmnisRouterDbContext db, RoutingDefaults defaults, IPricingBook pricing, CancellationToken ct) =>
        Results.Ok(await ProvidersJsonAsync(db, defaults, pricing, ct));

    private static async Task<List<object>> ProvidersJsonAsync(
        OmnisRouterDbContext db, RoutingDefaults defaults, IPricingBook pricing, CancellationToken ct)
    {
        var keyed = (await db.ProviderKeys.Where(k => k.TenantId == Tenant).Select(k => k.Provider).ToListAsync(ct)).ToHashSet();
        var rows = await db.ProviderEndpoints.AsNoTracking().Where(p => p.TenantId == Tenant).ToListAsync(ct);
        var models = await db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant).ToListAsync(ct);

        var result = new List<object>();
        foreach (var builtIn in ProviderId.BuiltIns)
        {
            result.Add(new
            {
                id = builtIn.Value,
                built_in = true,
                kind = builtIn.Value,
                display_name = builtIn.Value switch { "openai" => "OpenAI", "openrouter" => "OpenRouter", var v => char.ToUpperInvariant(v[0]) + v[1..] },
                base_url = (string?)null,
                auth = (string?)null,
                preset_id = (string?)null,
                first_byte_timeout_seconds = 30,
                has_key = keyed.Contains(builtIn),
                models = defaults.CandidatePool.Where(m => m.Provider == builtIn).Select(m => new
                {
                    id = m.ModelId,
                    input_usd_per_mtok = PerMillion(pricing, m, input: true),
                    output_usd_per_mtok = PerMillion(pricing, m, input: false),
                    source = "catalog",
                }),
            });
        }

        foreach (var row in rows.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(RowJson(row, keyed.Contains(row.Id), models.Where(m => m.ProviderId == row.Id)));
        }

        return result;
    }

    private static object RowJson(ProviderEndpointRow row, bool hasKey, IEnumerable<ProviderModelRow> models) => new
    {
        id = row.Id.Value,
        built_in = false,
        kind = KindWire(row.Kind),
        display_name = row.DisplayName,
        base_url = row.BaseUrl,
        auth = AuthWire(row.Auth),
        preset_id = row.PresetId,
        first_byte_timeout_seconds = row.FirstByteTimeoutSeconds,
        has_key = hasKey,
        models = models.OrderBy(m => m.ModelId, StringComparer.Ordinal).Select(m => new
        {
            id = m.ModelId,
            input_usd_per_mtok = m.InputUsdPerMTok,
            output_usd_per_mtok = m.OutputUsdPerMTok,
            source = m.Source,
        }),
    };

    private static async Task<IResult> CreateProviderAsync(
        HttpContext http, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var body = await ReadBodyAsync(http, ct);
        var presetId = Str(body, "preset_id");
        ProviderEndpointRow row;
        IEnumerable<ProviderModelRow> seedModels = [];

        if (presetId is not null)
        {
            var preset = PresetCatalog.Find(presetId) ?? throw new OmnisException(400, "invalid_request", $"Unknown preset '{presetId}'.");
            row = new ProviderEndpointRow
            {
                TenantId = Tenant, Id = preset.Id, Kind = preset.Kind, DisplayName = preset.DisplayName,
                BaseUrl = preset.BaseUrl, Auth = preset.Auth, PresetId = preset.Id.Value, Capabilities = preset.Capabilities,
                FirstByteTimeoutSeconds = preset.FirstByteTimeoutSeconds, CreatedAt = DateTimeOffset.UtcNow,
            };
            seedModels = preset.Models.Select(m => new ProviderModelRow
            {
                TenantId = Tenant, ProviderId = preset.Id, ModelId = m.Id,
                InputUsdPerMTok = m.InputUsdPerMTok, OutputUsdPerMTok = m.OutputUsdPerMTok, Source = "preset",
            }).ToList();
        }
        else
        {
            if (!ProviderId.TryParse(Str(body, "id"), out var id)
                || ParseKind(Str(body, "kind")) is not { } kind
                || Str(body, "display_name") is not { Length: > 0 } name
                || !IsBaseUrl(Str(body, "base_url"))
                || ParseAuth(Str(body, "auth")) is not { } auth)
            {
                throw new OmnisException(400, "invalid_request",
                    "Give preset_id, or all of id, kind (openai_compatible or anthropic_compatible), display_name, base_url (ending in /) and auth (bearer, x_api_key or none).");
            }

            row = new ProviderEndpointRow
            {
                TenantId = Tenant, Id = id, Kind = kind, DisplayName = name, BaseUrl = Str(body, "base_url")!, Auth = auth,
                Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools,
                FirstByteTimeoutSeconds = IsLocal(Str(body, "base_url")!) ? 120 : 30, CreatedAt = DateTimeOffset.UtcNow,
            };
        }

        if (row.Id.IsBuiltIn)
        {
            throw new OmnisException(400, "invalid_request", $"'{row.Id}' is a built-in provider. Add its key under keys instead.");
        }

        if (await db.ProviderEndpoints.AnyAsync(p => p.TenantId == Tenant && p.Id == row.Id, ct))
        {
            throw new OmnisException(409, "conflict", $"A provider called '{row.Id}' already exists.");
        }

        db.ProviderEndpoints.Add(row);
        db.ProviderModels.AddRange(seedModels);
        var apiKey = Str(body, "api_key");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            db.ProviderKeys.Add(new ProviderKey
            {
                Id = Guid.NewGuid().ToString("n"), TenantId = Tenant, Provider = row.Id,
                Label = $"{row.Id} ({Environment.MachineName})", ApiKey = apiKey, KeyVersion = 1, CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, ct);
        var models = await db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant && m.ProviderId == row.Id).ToListAsync(ct);
        return Results.Created($"/v1/providers/{row.Id}", RowJson(row, !string.IsNullOrWhiteSpace(apiKey), models));
    }

    private static async Task<IResult> UpdateProviderAsync(
        string id, HttpContext http, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        var body = await ReadBodyAsync(http, ct);

        if (Str(body, "display_name") is { Length: > 0 } name)
        {
            row.DisplayName = name;
        }

        if (Str(body, "base_url") is { } url)
        {
            row.BaseUrl = IsBaseUrl(url) ? url : throw new OmnisException(400, "invalid_request", "base_url must be an absolute http(s) URL ending in /.");
        }

        if (body.TryGetProperty("first_byte_timeout_seconds", out var t) && t.TryGetInt32(out var seconds))
        {
            row.FirstByteTimeoutSeconds = seconds is >= 5 and <= 600 ? seconds : throw new OmnisException(400, "invalid_request", "first_byte_timeout_seconds must be 5 to 600.");
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, ct);
        return Results.Ok(RowJson(row, await HasKeyAsync(db, row.Id, ct), await ModelsAsync(db, row.Id, ct)));
    }

    private static async Task<IResult> DeleteProviderAsync(
        string id, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        var slots = await db.SlotMapEntries.Where(s => s.TenantId == Tenant && s.ProviderId == row.Id).ToListAsync(ct);
        db.SlotMapEntries.RemoveRange(slots);
        db.ProviderModels.RemoveRange(await db.ProviderModels.Where(m => m.TenantId == Tenant && m.ProviderId == row.Id).ToListAsync(ct));
        db.ProviderKeys.RemoveRange(await db.ProviderKeys.Where(k => k.TenantId == Tenant && k.Provider == row.Id).ToListAsync(ct));
        db.ProviderEndpoints.Remove(row);
        await db.SaveChangesAsync(ct);
        await RenumberAsync(db, ct);
        await slotMaps.ReloadAsync(db, ct);
        return Results.Ok(new { removed_slot_entries = slots.Count });
    }

    private static async Task<IResult> RefreshModelsAsync(
        string id, OmnisRouterDbContext db, IModelDiscovery discovery, Routing.IProviderCredentialResolver credentials,
        SlotMapStore slotMaps, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        var key = await KeyOrEmptyAsync(row, credentials, ct);

        IReadOnlyList<string> ids;
        try
        {
            ids = await discovery.ListModelIdsAsync(row.ToEndpoint(), key, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new OmnisException(502, "upstream_unreachable", $"Couldn't read {row.DisplayName}'s model list: {ex.Message}");
        }

        var existing = (await ModelsAsync(db, row.Id, ct)).Select(m => m.ModelId).ToHashSet(StringComparer.Ordinal);
        var free = row.Auth == AuthHeaderStyle.None ? 0m : (decimal?)null;
        foreach (var modelId in ids.Where(m => !existing.Contains(m)))
        {
            db.ProviderModels.Add(new ProviderModelRow
            {
                TenantId = Tenant, ProviderId = row.Id, ModelId = modelId,
                InputUsdPerMTok = free, OutputUsdPerMTok = free, Source = "discovered",
            });
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, ct);
        return Results.Ok(RowJson(row, await HasKeyAsync(db, row.Id, ct), await ModelsAsync(db, row.Id, ct)));
    }

    private static async Task<IResult> TestProviderAsync(
        string id, HttpContext http, OmnisRouterDbContext db, IUpstreamClientFactory factory,
        Routing.IProviderCredentialResolver credentials, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        var body = await ReadBodyAsync(http, ct, allowEmpty: true);
        var model = Str(body, "model")
            ?? (await db.SlotMapEntries.Where(s => s.TenantId == Tenant && s.ProviderId == row.Id).OrderBy(s => s.Position).Select(s => s.ModelId).FirstOrDefaultAsync(ct))
            ?? (await ModelsAsync(db, row.Id, ct)).Select(m => m.ModelId).FirstOrDefault()
            ?? throw new OmnisException(400, "invalid_request", "No model to test. Refresh the model list or pass a model.");

        var key = await KeyOrEmptyAsync(row, credentials, ct);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(row.FirstByteTimeoutSeconds));
            await factory.Create(row.ToEndpoint()).SendAsync(
                new ChatRequest { Messages = [new Message(Role.User, [new TextPart("ping")])], MaxTokens = 1, OriginFormat = ClientFormat.Anthropic },
                new ModelRef(row.Id, model), new ProviderCredential(row.Id, key), timeout.Token);
            return Results.Ok(new { ok = true, model, latency_ms = (int)stopwatch.ElapsedMilliseconds, error = (string?)null });
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            var error = ex switch
            {
                UpstreamHttpException u => $"{(int)u.Status} {u.Status}",
                OperationCanceledException => "timed out",
                _ => ex.Message,
            };
            return Results.Ok(new { ok = false, model, latency_ms = (int)stopwatch.ElapsedMilliseconds, error });
        }
    }

    private static async Task<IResult> GetSlotsAsync(OmnisRouterDbContext db, CancellationToken ct) =>
        Results.Ok(await SlotsJsonAsync(db, ct));

    private static async Task<Dictionary<string, List<string>>> SlotsJsonAsync(OmnisRouterDbContext db, CancellationToken ct)
    {
        var entries = await db.SlotMapEntries.AsNoTracking().Where(s => s.TenantId == Tenant).ToListAsync(ct);
        return Enum.GetValues<ClaudeSlot>().ToDictionary(
            s => s.ToString().ToLowerInvariant(),
            s => entries.Where(e => e.Slot == s).OrderBy(e => e.Position).Select(e => $"{e.ProviderId}/{e.ModelId}").ToList());
    }

    private static async Task<IResult> PutSlotsAsync(
        HttpContext http, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var body = await ReadBodyAsync(http, ct);
        var known = (await db.ProviderEndpoints.Where(p => p.TenantId == Tenant).Select(p => p.Id).ToListAsync(ct))
            .Concat(ProviderId.BuiltIns).ToHashSet();

        var replacement = new List<SlotMapEntry>();
        foreach (var property in body.EnumerateObject())
        {
            if (!Enum.TryParse<ClaudeSlot>(property.Name, ignoreCase: true, out var slot) || property.Value.ValueKind != JsonValueKind.Array)
            {
                throw new OmnisException(400, "invalid_request", $"'{property.Name}' isn't a slot. Use fable, opus, sonnet or haiku, each with a list.");
            }

            var items = property.Value.EnumerateArray().Select(v => v.GetString() ?? string.Empty).ToList();
            if (items.Count > MaxChainLength)
            {
                throw new OmnisException(400, "invalid_request", $"A slot can hold at most {MaxChainLength} models.");
            }

            if (items.Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Count)
            {
                throw new OmnisException(400, "invalid_request", $"The {property.Name} slot lists the same model twice.");
            }

            for (var position = 0; position < items.Count; position++)
            {
                var item = items[position];
                var slash = item.IndexOf('/');
                if (slash <= 0 || slash == item.Length - 1
                    || !ProviderId.TryParse(item[..slash], out var provider) || !known.Contains(provider))
                {
                    throw new OmnisException(400, "invalid_request", $"'{item}' must be provider/model with a provider you've added.");
                }

                replacement.Add(new SlotMapEntry { TenantId = Tenant, Slot = slot, Position = position, ProviderId = provider, ModelId = item[(slash + 1)..] });
            }
        }

        db.SlotMapEntries.RemoveRange(await db.SlotMapEntries.Where(s => s.TenantId == Tenant).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
        db.SlotMapEntries.AddRange(replacement);
        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, ct);
        return Results.Ok(await SlotsJsonAsync(db, ct));
    }

    private static async Task RenumberAsync(OmnisRouterDbContext db, CancellationToken ct)
    {
        var entries = await db.SlotMapEntries.Where(s => s.TenantId == Tenant).ToListAsync(ct);
        var renumbered = entries.GroupBy(e => e.Slot)
            .SelectMany(g => g.OrderBy(e => e.Position).Select((e, i) => new SlotMapEntry { TenantId = Tenant, Slot = e.Slot, Position = i, ProviderId = e.ProviderId, ModelId = e.ModelId }))
            .ToList();
        db.SlotMapEntries.RemoveRange(entries);
        await db.SaveChangesAsync(ct);
        db.SlotMapEntries.AddRange(renumbered);
        await db.SaveChangesAsync(ct);
    }

    private static async Task<ProviderEndpointRow> FindRowAsync(OmnisRouterDbContext db, string id, CancellationToken ct) =>
        ProviderId.TryParse(id, out var pid)
            ? await db.ProviderEndpoints.SingleOrDefaultAsync(p => p.TenantId == Tenant && p.Id == pid, ct)
              ?? throw new OmnisException(404, "not_found", $"No added provider called '{id}'.")
            : throw new OmnisException(404, "not_found", $"No added provider called '{id}'.");

    private static Task<List<ProviderModelRow>> ModelsAsync(OmnisRouterDbContext db, ProviderId id, CancellationToken ct) =>
        db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant && m.ProviderId == id).ToListAsync(ct);

    private static Task<bool> HasKeyAsync(OmnisRouterDbContext db, ProviderId id, CancellationToken ct) =>
        db.ProviderKeys.AnyAsync(k => k.TenantId == Tenant && k.Provider == id, ct);

    private static async Task<string> KeyOrEmptyAsync(ProviderEndpointRow row, Routing.IProviderCredentialResolver credentials, CancellationToken ct)
    {
        if (row.Auth == AuthHeaderStyle.None)
        {
            return string.Empty;
        }

        try
        {
            return (await credentials.ResolveAsync(Tenant, row.Id, ct)).ApiKey;
        }
        catch (OmnisException ex) when (ex.Code == "no_provider_key")
        {
            throw new OmnisException(400, "no_provider_key", $"Add a key for {row.DisplayName} first.");
        }
    }

    private static decimal? PerMillion(IPricingBook pricing, ModelRef model, bool input)
    {
        try
        {
            return input
                ? pricing.EstimateUsd(model, 1_000_000, 0)
                : pricing.EstimateUsd(model, 0, 1_000_000);
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static async Task<JsonElement> ReadBodyAsync(HttpContext http, CancellationToken ct, bool allowEmpty = false)
    {
        if (allowEmpty && (http.Request.ContentLength ?? 0) == 0)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }

        try
        {
            var body = await http.Request.ReadFromJsonAsync<JsonElement>(ct);
            return body.ValueKind == JsonValueKind.Object ? body : throw new OmnisException(400, "invalid_request", "Request body must be a JSON object.");
        }
        catch (JsonException)
        {
            throw new OmnisException(400, "invalid_request", "Request body is not valid JSON.");
        }
    }

    private static string? Str(JsonElement body, string name) =>
        body.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsBaseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && url!.EndsWith('/');

    private static bool IsLocal(string url) => new Uri(url).Host is "127.0.0.1" or "localhost" or "::1";

    private static ProviderKind? ParseKind(string? wire) => wire switch
    {
        "openai_compatible" => ProviderKind.OpenAiCompatible,
        "anthropic_compatible" => ProviderKind.AnthropicCompatible,
        _ => null,
    };

    private static AuthHeaderStyle? ParseAuth(string? wire) => wire switch
    {
        "bearer" => AuthHeaderStyle.Bearer,
        "x_api_key" => AuthHeaderStyle.XApiKey,
        "none" => AuthHeaderStyle.None,
        _ => null,
    };

    private static string KindWire(ProviderKind kind) => kind switch
    {
        ProviderKind.OpenAiCompatible => "openai_compatible",
        ProviderKind.AnthropicCompatible => "anthropic_compatible",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static string AuthWire(AuthHeaderStyle auth) => auth switch
    {
        AuthHeaderStyle.Bearer => "bearer",
        AuthHeaderStyle.XApiKey => "x_api_key",
        _ => "none",
    };
}
```
`Routing.IProviderCredentialResolver` refers to `OmnisRouter.Api.Routing.IProviderCredentialResolver`. Write it as `OmnisRouter.Api.Routing.IProviderCredentialResolver` if the short form is ambiguous with the `OmnisRouter.Routing` namespace.

`IPricingBook.EstimateUsd(model, 1_000_000, 0)` gives the per-million input price because the snapshot is per thousand and the method multiplies out.

- [ ] **Step 3: Keys accept added providers**

In `Keys.cs` `CreateKeyAsync`, replace the provider check with:
```csharp
if (!ProviderId.TryParse(providerRaw, out var provider)
    || (!provider.IsBuiltIn && !await db.ProviderEndpoints.AnyAsync(p => p.TenantId == ResolveTenantId(http) && p.Id == provider, cancellationToken)))
{
    throw new OmnisException(400, "invalid_request",
        "provider must be a built-in (openai, anthropic, gemini, openrouter) or a provider you've added.");
}
```
and delete the now-unused `TryParseProvider`.

In `Program.cs` add `app.MapModelMapping();` after `app.MapKeys();`.

- [ ] **Step 4: Run and commit**

Run: `dotnet test OmnisRouter.slnx` → green.
```bash
git add src/OmnisRouter.Api/Endpoints/ModelMappingEndpoints.cs src/OmnisRouter.Api/Endpoints/Keys.cs src/OmnisRouter.Api/Program.cs tests/OmnisRouter.Api.Tests/ModelMappingEndpointTests.cs
git commit -m "Add the management API for providers and slot maps

Presets, add/edit/remove providers, refresh their model lists, test one
with a single-token call, and read or replace the four slot chains. Keys
can now be stored for any provider you've added."
```

---

### Task 10: OmnisVigil gate, contract and spec notes

Wave B. Needs Task 2. Owns: `src/OmnisRouter.Vigil/**`, `docs/omnisvigil-integration-contract.md`, `docs/contracts/omnisvigil-ingest-record.schema.json`, `docs/superpowers/specs/2026-12-11-model-slot-mapping-design.md`, `tests/OmnisRouter.Api.Tests/MappedReceiptGateTests.cs`.

**Files:**
- Modify: `src/OmnisRouter.Vigil/OmnisVigilOptions.cs` (add `EmitMappedReceipts`)
- Modify: `src/OmnisRouter.Vigil/IngestRecordMapper.cs`
- Modify: `src/OmnisRouter.Vigil/VigilReceiptPusher.cs`
- Modify: `docs/contracts/omnisvigil-ingest-record.schema.json`, `docs/omnisvigil-integration-contract.md`
- Modify: the spec (add the three deviations)
- Test: `tests/OmnisRouter.Api.Tests/MappedReceiptGateTests.cs`

**Interfaces:**
- Produces: `OmnisVigilOptions.EmitMappedReceipts` (bool, default false), `IngestRecordMapper.ToRecord(DecisionLogEntry e, string routerId, bool emitCacheWaste = false, bool emitMappedFields = false)`, and `static bool IngestRecordMapper.ShouldPush(DecisionLogEntry e, bool emitMappedReceipts)`.

- [ ] **Step 1: Write the failing tests**

`tests/OmnisRouter.Api.Tests/MappedReceiptGateTests.cs`:
```csharp
using OmnisRouter.Core.Model;
using OmnisRouter.Core.Routing;
using OmnisRouter.Vigil;

namespace OmnisRouter.Api.Tests;

public class MappedReceiptGateTests
{
    private static DecisionLogEntry Mapped() => new()
    {
        RequestHash = "h", ChosenProvider = ProviderId.Parse("groq"), ChosenModelId = "m", PolicyVersion = "slotmap-v1",
        Reason = RoutingReason.SlotMapped, Selection = "mapped", RequestedModel = "claude-haiku-4-5",
        MappedSavingUsd = 0.01m, FallbackTrail = "groq/m: answered", ActualCostUsd = 0.001m, ActualCostDeltaVsBigUsd = 0m,
    };

    [Fact]
    public void Mapped_receipts_stay_local_while_the_gate_is_off()
    {
        Assert.False(IngestRecordMapper.ShouldPush(Mapped(), emitMappedReceipts: false));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped(), emitMappedReceipts: true));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped() with { Selection = "scored" }, emitMappedReceipts: false));
        Assert.True(IngestRecordMapper.ShouldPush(Mapped() with { Selection = null }, emitMappedReceipts: false));
    }

    [Fact]
    public void Mapped_fields_appear_only_when_asked_for()
    {
        var off = IngestRecordMapper.ToRecord(Mapped(), "r");
        Assert.False(off.ContainsKey("selection"));

        var on = IngestRecordMapper.ToRecord(Mapped(), "r", emitMappedFields: true);
        Assert.Equal("mapped", on["selection"]!.GetValue<string>());
        Assert.Equal("claude-haiku-4-5", on["requested_model"]!.GetValue<string>());
        Assert.Equal(0.01, on["mapped_saving_usd"]!.GetValue<double>());
        Assert.Equal("slot_mapped", on["reason"]!.GetValue<string>());
        Assert.Equal(0.0, on["actual_cost_delta_vs_big_usd"]!.GetValue<double>());
    }
}
```

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter MappedReceiptGateTests` → build error.

- [ ] **Step 2: Implement**

`OmnisVigilOptions.cs`, next to `EmitCacheWaste`:
```csharp
/// <summary>
/// Push mapped receipts (slot-mapped models) and their extra fields. Off until OmnisVigil accepts
/// selection, requested_model, mapped_saving_usd, the slot_mapped reason and non-built-in
/// chosen_provider values. While off, mapped receipts stay in the local log only.
/// </summary>
public bool EmitMappedReceipts { get; set; }
```

`IngestRecordMapper.cs`: add the parameter and, after the cache-waste block:
```csharp
if (emitMappedFields && e.Selection is { } selection)
{
    record["selection"] = selection;
    record["requested_model"] = e.RequestedModel;
    record["mapped_saving_usd"] = e.MappedSavingUsd.HasValue ? (double?)decimal.ToDouble(e.MappedSavingUsd.Value) : null;
}
```
and a new method:
```csharp
/// <summary>Mapped receipts are held back until the control plane accepts them (EmitMappedReceipts).</summary>
public static bool ShouldPush(DecisionLogEntry e, bool emitMappedReceipts) =>
    emitMappedReceipts || !string.Equals(e.Selection, "mapped", StringComparison.Ordinal);
```

`VigilReceiptPusher.PushBatchAsync`: inside the loop, skip entries for which `!IngestRecordMapper.ShouldPush(entry, _options.EmitMappedReceipts)`, and pass `_options.EmitMappedReceipts` as `emitMappedFields`. If `records.Count == 0` after the loop, return `true` without posting. The caller then advances the cursor past the held-back rows, which is right because they're never meant to go up while the gate is off.

- [ ] **Step 3: Contract and schema (additive, gated)**

In `docs/contracts/omnisvigil-ingest-record.schema.json`:
- `chosen_provider`: replace the enum with `{ "type": "string", "pattern": "^[a-z0-9][a-z0-9-]{0,31}$" }`
- add `"slot_mapped"` to the `reason` enum
- add optional properties:
```json
"selection": { "type": "string", "enum": ["scored", "mapped"] },
"requested_model": { "type": ["string", "null"], "maxLength": 200 },
"mapped_saving_usd": { "type": ["number", "null"] }
```

In `docs/omnisvigil-integration-contract.md`, under Versioning after the `cache_waste` paragraph, add a section "Mapped receipts (slot mapping, 2026-12-11)" that says, in plain words:
- what the three fields mean;
- that `mapped_saving_usd` is against the model the client asked for and must never count toward the guarantee or `actual_cost_delta_vs_big_usd` (which is 0 on mapped records);
- that `chosen_provider` widens to any slug;
- that the router holds mapped records back until `EmitMappedReceipts` is switched on, after Vigil accepts them.

- [ ] **Step 4: Record the deviations in the spec**

Add a section "Changes found during planning (2026-12-11)" to the end of the spec, listing the four deviations from the top of this plan in two or three sentences each. Also fix the three lines they contradict: section 2 step 4 (stickiness), the Models window's "DPAPI" key box in section 3, and the "Mapped receipts upload" bullet in section 4.

- [ ] **Step 5: Run and commit**

Run: `dotnet test OmnisRouter.slnx` → green.
```bash
git add src/OmnisRouter.Vigil docs/contracts/omnisvigil-ingest-record.schema.json docs/omnisvigil-integration-contract.md docs/superpowers/specs/2026-12-11-model-slot-mapping-design.md tests/OmnisRouter.Api.Tests/MappedReceiptGateTests.cs
git commit -m "Hold mapped receipts back from OmnisVigil until it accepts them

Vigil's schema only knows the four built-in providers, so a receipt for
a model on Groq would be rejected. The contract gains the fields as an
additive change behind EmitMappedReceipts, off by default."
```

---

### Task 11: Management client and the CLI

After Task 9. Owns: `src/OmnisRouter.LocalProxy/RouterManagementClient.cs`, `src/OmnisRouter.LocalProxy/ModelMappingDtos.cs`, `src/OmnisRouter.Api/Cli/**`, `src/OmnisRouter.Api/Program.cs` (top-of-file command dispatch only), `src/OmnisRouter.Api/OmnisRouter.Api.csproj` (LocalProxy reference), `tests/OmnisRouter.LocalProxy.Tests/ModelMappingClientTests.cs`, `tests/OmnisRouter.Api.Tests/ModelsCliTests.cs`.

**Files:**
- Create: `src/OmnisRouter.LocalProxy/ModelMappingDtos.cs`
- Modify: `src/OmnisRouter.LocalProxy/RouterManagementClient.cs` (new methods, lift the four-provider check in `CreateKeyAsync`)
- Create: `src/OmnisRouter.Api/Cli/ModelsCommand.cs`
- Modify: `src/OmnisRouter.Api/Program.cs`, `src/OmnisRouter.Api/OmnisRouter.Api.csproj`
- Test: `tests/OmnisRouter.LocalProxy.Tests/ModelMappingClientTests.cs`, `tests/OmnisRouter.Api.Tests/ModelsCliTests.cs`

**Interfaces:**
- Consumes: the Task 9 wire contract.
- Produces (LocalProxy):
  - `sealed record PresetInfo(string Id, string DisplayName, string Kind, string BaseUrl, string Auth, string? KeyUrl)`
  - `sealed record ProviderModelInfo(string Id, decimal? InputUsdPerMTok, decimal? OutputUsdPerMTok, string Source)`
  - `sealed record ProviderInfo(string Id, bool BuiltIn, string Kind, string DisplayName, string? BaseUrl, string? Auth, bool HasKey, IReadOnlyList<ProviderModelInfo> Models)`
  - `sealed record ProviderTestResult(bool Ok, string Model, int LatencyMs, string? Error)`
  - `RouterManagementClient`: `ListPresetsAsync`, `ListProvidersAsync`, `AddProviderFromPresetAsync(string presetId, string? apiKey)`, `AddCustomProviderAsync(string id, string kind, string displayName, string baseUrl, string auth, string? apiKey)`, `RemoveProviderAsync(string id)` (returns removed slot count), `RefreshModelsAsync(string id)`, `TestProviderAsync(string id, string? model)`, `GetSlotsAsync()` returning `IReadOnlyDictionary<string, IReadOnlyList<string>>`, `PutSlotsAsync(IReadOnlyDictionary<string, IReadOnlyList<string>>)`.
  - CLI: `omnisrouter provider ...`, `omnisrouter map ...`, `omnisrouter claude ...`.

- [ ] **Step 1: Write the failing client test**

`tests/OmnisRouter.LocalProxy.Tests/ModelMappingClientTests.cs` uses a stub `HttpMessageHandler`, as `RouterManagementClientTests.cs` already does:
```csharp
using System.Net;
using System.Text;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.LocalProxy.Tests;

public class ModelMappingClientTests
{
    private sealed class Stub(string json) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static RouterManagementClient Client(Stub stub) =>
        new(new HttpClient(stub) { BaseAddress = new Uri("http://127.0.0.1:8787") }, "tok");

    [Fact]
    public async Task Lists_providers_with_models()
    {
        var stub = new Stub("""[{"id":"groq","built_in":false,"kind":"openai_compatible","display_name":"Groq","base_url":"https://api.groq.com/openai/v1/","auth":"bearer","preset_id":"groq","first_byte_timeout_seconds":30,"has_key":true,"models":[{"id":"llama","input_usd_per_mtok":0.11,"output_usd_per_mtok":null,"source":"preset"}]}]""");
        var providers = await Client(stub).ListProvidersAsync();

        var groq = Assert.Single(providers);
        Assert.True(groq.HasKey);
        Assert.Equal(0.11m, groq.Models[0].InputUsdPerMTok);
        Assert.Null(groq.Models[0].OutputUsdPerMTok);
        Assert.Equal("Bearer tok", stub.Last!.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task Puts_slots_as_lowercase_lists()
    {
        var stub = new Stub("""{"fable":[],"opus":[],"sonnet":[],"haiku":["ollama/q"]}""");
        var result = await Client(stub).PutSlotsAsync(new Dictionary<string, IReadOnlyList<string>> { ["haiku"] = ["ollama/q"] });

        Assert.Equal(HttpMethod.Put, stub.Last!.Method);
        Assert.Contains("\"haiku\":[\"ollama/q\"]", stub.LastBody);
        Assert.Equal(["ollama/q"], result["haiku"]);
    }

    [Fact]
    public async Task Never_echoes_the_key_in_errors()
    {
        var stub = new Stub("{}");
        await Client(stub).AddProviderFromPresetAsync("groq", "gsk-secret");
        Assert.Contains("gsk-secret", stub.LastBody); // sent to the router, which is the point
        Assert.DoesNotContain("gsk-secret", stub.Last!.RequestUri!.ToString());
    }
}
```

- [ ] **Step 2: DTOs and client methods**

`src/OmnisRouter.LocalProxy/ModelMappingDtos.cs`:
```csharp
using System.Text.Json.Serialization;

namespace OmnisRouter.LocalProxy;

public sealed record PresetInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("base_url")] string BaseUrl,
    [property: JsonPropertyName("auth")] string Auth,
    [property: JsonPropertyName("key_url")] string? KeyUrl);

public sealed record ProviderModelInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("input_usd_per_mtok")] decimal? InputUsdPerMTok,
    [property: JsonPropertyName("output_usd_per_mtok")] decimal? OutputUsdPerMTok,
    [property: JsonPropertyName("source")] string Source)
{
    /// <summary>"free", "local", "$0.11 / $0.34 per M" or "unpriced", for pickers.</summary>
    public string PriceTag(bool local) =>
        InputUsdPerMTok is null || OutputUsdPerMTok is null ? "unpriced"
        : InputUsdPerMTok == 0m && OutputUsdPerMTok == 0m ? (local ? "local" : "free")
        : $"${InputUsdPerMTok:0.###} / ${OutputUsdPerMTok:0.###} per M";
}

public sealed record ProviderInfo(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("built_in")] bool BuiltIn,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("display_name")] string DisplayName,
    [property: JsonPropertyName("base_url")] string? BaseUrl,
    [property: JsonPropertyName("auth")] string? Auth,
    [property: JsonPropertyName("has_key")] bool HasKey,
    [property: JsonPropertyName("models")] IReadOnlyList<ProviderModelInfo> Models)
{
    public bool IsLocal => Auth == "none";
}

public sealed record ProviderTestResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("latency_ms")] int LatencyMs,
    [property: JsonPropertyName("error")] string? Error);
```

In `RouterManagementClient`, delete the `ValidProviders` array and the check in `CreateKeyAsync` (the router validates now). Add:
```csharp
public Task<IReadOnlyList<PresetInfo>> ListPresetsAsync(CancellationToken ct = default) =>
    GetJsonAsync<IReadOnlyList<PresetInfo>>("/v1/presets", ct);

public Task<IReadOnlyList<ProviderInfo>> ListProvidersAsync(CancellationToken ct = default) =>
    GetJsonAsync<IReadOnlyList<ProviderInfo>>("/v1/providers", ct);

public Task<ProviderInfo> AddProviderFromPresetAsync(string presetId, string? apiKey, CancellationToken ct = default) =>
    SendJsonAsync<ProviderInfo>(HttpMethod.Post, "/v1/providers", new Dictionary<string, string?> { ["preset_id"] = presetId, ["api_key"] = apiKey }, ct);

public Task<ProviderInfo> AddCustomProviderAsync(string id, string kind, string displayName, string baseUrl, string auth, string? apiKey, CancellationToken ct = default) =>
    SendJsonAsync<ProviderInfo>(HttpMethod.Post, "/v1/providers", new Dictionary<string, string?>
    {
        ["id"] = id, ["kind"] = kind, ["display_name"] = displayName, ["base_url"] = baseUrl, ["auth"] = auth, ["api_key"] = apiKey,
    }, ct);

public async Task<int> RemoveProviderAsync(string id, CancellationToken ct = default)
{
    var result = await SendJsonAsync<RemovedDto>(HttpMethod.Delete, $"/v1/providers/{Uri.EscapeDataString(id)}", body: null, ct).ConfigureAwait(false);
    return result.RemovedSlotEntries;
}

public Task<ProviderInfo> RefreshModelsAsync(string id, CancellationToken ct = default) =>
    SendJsonAsync<ProviderInfo>(HttpMethod.Post, $"/v1/providers/{Uri.EscapeDataString(id)}/models/refresh", body: null, ct);

public Task<ProviderTestResult> TestProviderAsync(string id, string? model, CancellationToken ct = default) =>
    SendJsonAsync<ProviderTestResult>(HttpMethod.Post, $"/v1/providers/{Uri.EscapeDataString(id)}/test",
        new Dictionary<string, string?> { ["model"] = model }, ct);

public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetSlotsAsync(CancellationToken ct = default) =>
    GetJsonAsync<IReadOnlyDictionary<string, IReadOnlyList<string>>>("/v1/slots", ct);

public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> PutSlotsAsync(
    IReadOnlyDictionary<string, IReadOnlyList<string>> slots, CancellationToken ct = default) =>
    SendJsonAsync<IReadOnlyDictionary<string, IReadOnlyList<string>>>(HttpMethod.Put, "/v1/slots", slots, ct);

private async Task<T> GetJsonAsync<T>(string path, CancellationToken ct) =>
    await SendJsonAsync<T>(HttpMethod.Get, path, body: null, ct).ConfigureAwait(false);

private async Task<T> SendJsonAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
{
    using var content = body is null ? null : JsonContent.Create(body);
    using var response = await SendAsync(method, path, content, ct).ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
    {
        throw await FailureAsync(response, ct).ConfigureAwait(false);
    }

    return await response.Content.ReadFromJsonAsync<T>(ResponseJson, ct).ConfigureAwait(false)
        ?? throw new HttpRequestException($"Router returned an empty body for {path}.");
}

private sealed record RemovedDto([property: JsonPropertyName("removed_slot_entries")] int RemovedSlotEntries);
```

- [ ] **Step 3: The CLI command**

Add `<ProjectReference Include="..\OmnisRouter.LocalProxy\OmnisRouter.LocalProxy.csproj" />` to `OmnisRouter.Api.csproj`.

`src/OmnisRouter.Api/Cli/ModelsCommand.cs`:
```csharp
using System.Diagnostics;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.Api.Cli;

/// <summary>
/// `omnisrouter provider|map|claude`: client commands against a running router. The router URL and
/// token come from --url/--token, else OMNISROUTER_URL/OMNISROUTER_TOKEN, else http://127.0.0.1:8787.
/// </summary>
internal static class ModelsCommand
{
    public const string Usage = """
        omnisrouter provider presets
        omnisrouter provider list
        omnisrouter provider add <preset> [--key <key>]
        omnisrouter provider add --custom <base-url> --kind openai|anthropic --id <id> [--name <name>] [--auth bearer|x_api_key|none] [--key <key>]
        omnisrouter provider test <id> [--model <model>]
        omnisrouter provider models <id> [--refresh]
        omnisrouter provider remove <id>
        omnisrouter map <fable|opus|sonnet|haiku> <provider/model> [<provider/model> ...]
        omnisrouter map show
        omnisrouter map clear <slot>
        omnisrouter claude [claude arguments...]

        Every command takes --url <router url> and --token <router token>, or reads OMNISROUTER_URL and OMNISROUTER_TOKEN.
        """;

    public static bool Handles(string[] args) => args.Length > 0 && args[0] is "provider" or "map" or "claude";

    public static async Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, Func<string, string?> env)
    {
        var (positional, options) = Split(args);
        var url = options.GetValueOrDefault("url") ?? env("OMNISROUTER_URL") ?? "http://127.0.0.1:8787";
        var token = options.GetValueOrDefault("token") ?? env("OMNISROUTER_TOKEN");
        if (string.IsNullOrWhiteSpace(token))
        {
            error.WriteLine("A router token is needed. Pass --token or set OMNISROUTER_TOKEN.");
            return 1;
        }

        if (positional[0] == "claude")
        {
            return RunClaude(url, token, args.Skip(1).Where(a => !a.StartsWith("--url", StringComparison.Ordinal) && !a.StartsWith("--token", StringComparison.Ordinal)).ToArray(), error);
        }

        using var http = new HttpClient { BaseAddress = new Uri(url) };
        var client = new RouterManagementClient(http, token);

        try
        {
            return (positional[0], positional.ElementAtOrDefault(1)) switch
            {
                ("provider", "presets") => await PresetsAsync(client, output),
                ("provider", "list") => await ListAsync(client, output),
                ("provider", "add") => await AddAsync(client, positional, options, output, error),
                ("provider", "test") when positional.Count > 2 => await TestAsync(client, positional[2], options, output),
                ("provider", "models") when positional.Count > 2 => await ModelsAsync(client, positional[2], options.ContainsKey("refresh"), output),
                ("provider", "remove") when positional.Count > 2 => await RemoveAsync(client, positional[2], output),
                ("map", "show") => await ShowAsync(client, output),
                ("map", "clear") when positional.Count > 2 => await SetSlotAsync(client, positional[2], [], output, error),
                ("map", { } slot) when positional.Count > 2 => await SetSlotAsync(client, slot, positional.Skip(2).ToList(), output, error),
                _ => UsageError(error),
            };
        }
        catch (HttpRequestException ex)
        {
            error.WriteLine($"Couldn't reach the router at {url}: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> PresetsAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var p in await client.ListPresetsAsync())
        {
            output.WriteLine($"{p.Id,-12} {p.DisplayName,-28} {p.BaseUrl}{(p.KeyUrl is null ? "" : $"  (key: {p.KeyUrl})")}");
        }

        return 0;
    }

    private static async Task<int> ListAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var p in await client.ListProvidersAsync())
        {
            var key = p.IsLocal ? "local" : p.HasKey ? "key set" : "no key";
            output.WriteLine($"{p.Id,-12} {p.DisplayName,-28} {key,-8} {p.Models.Count} models{(p.BuiltIn ? "  (built in)" : "")}");
        }

        return 0;
    }

    private static async Task<int> AddAsync(RouterManagementClient client, List<string> positional, Dictionary<string, string> options, TextWriter output, TextWriter error)
    {
        ProviderInfo added;
        if (options.TryGetValue("custom", out var baseUrl))
        {
            if (!options.TryGetValue("id", out var id) || !options.TryGetValue("kind", out var kind) || kind is not ("openai" or "anthropic"))
            {
                error.WriteLine("A custom provider needs --id and --kind openai|anthropic.");
                return 1;
            }

            added = await client.AddCustomProviderAsync(
                id, $"{kind}_compatible", options.GetValueOrDefault("name") ?? id, baseUrl,
                options.GetValueOrDefault("auth") ?? "bearer", options.GetValueOrDefault("key"));
        }
        else if (positional.Count > 2)
        {
            added = await client.AddProviderFromPresetAsync(positional[2], options.GetValueOrDefault("key"));
        }
        else
        {
            return UsageError(error);
        }

        output.WriteLine($"Added {added.DisplayName} as '{added.Id}'.");
        if (!added.IsLocal && !added.HasKey)
        {
            output.WriteLine($"It has no key yet. Run: omnisrouter provider add {added.Id} --key <key>, or add one in the tray.");
        }

        return 0;
    }

    private static async Task<int> TestAsync(RouterManagementClient client, string id, Dictionary<string, string> options, TextWriter output)
    {
        var result = await client.TestProviderAsync(id, options.GetValueOrDefault("model"));
        output.WriteLine(result.Ok
            ? $"{id}/{result.Model} answered in {result.LatencyMs} ms."
            : $"{id}/{result.Model} failed after {result.LatencyMs} ms: {result.Error}");
        return result.Ok ? 0 : 2;
    }

    private static async Task<int> ModelsAsync(RouterManagementClient client, string id, bool refresh, TextWriter output)
    {
        var provider = refresh
            ? await client.RefreshModelsAsync(id)
            : (await client.ListProvidersAsync()).FirstOrDefault(p => p.Id == id);
        if (provider is null)
        {
            output.WriteLine($"No provider called '{id}'.");
            return 1;
        }

        foreach (var m in provider.Models)
        {
            output.WriteLine($"{provider.Id}/{m.Id,-40} {m.PriceTag(provider.IsLocal)}");
        }

        return 0;
    }

    private static async Task<int> RemoveAsync(RouterManagementClient client, string id, TextWriter output)
    {
        var removed = await client.RemoveProviderAsync(id);
        output.WriteLine(removed == 0 ? $"Removed '{id}'." : $"Removed '{id}' and {removed} slot entr{(removed == 1 ? "y" : "ies")} that used it.");
        return 0;
    }

    private static async Task<int> ShowAsync(RouterManagementClient client, TextWriter output)
    {
        foreach (var (slot, chain) in await client.GetSlotsAsync())
        {
            output.WriteLine($"{slot,-7} {(chain.Count == 0 ? "scorer (not mapped)" : string.Join("  ->  ", chain))}");
        }

        return 0;
    }

    private static async Task<int> SetSlotAsync(RouterManagementClient client, string slot, List<string> chain, TextWriter output, TextWriter error)
    {
        if (slot is not ("fable" or "opus" or "sonnet" or "haiku"))
        {
            error.WriteLine("The slot must be fable, opus, sonnet or haiku.");
            return 1;
        }

        var slots = (await client.GetSlotsAsync()).ToDictionary(kv => kv.Key, kv => kv.Value);
        slots[slot] = chain;
        await client.PutSlotsAsync(slots);
        output.WriteLine(chain.Count == 0 ? $"{slot} now goes to the scorer." : $"{slot}: {string.Join("  ->  ", chain)}");
        return 0;
    }

    private static int RunClaude(string url, string token, string[] claudeArgs, TextWriter error)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "claude.cmd" : "claude") { UseShellExecute = false };
        foreach (var arg in claudeArgs)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["ANTHROPIC_BASE_URL"] = url;
        start.Environment["ANTHROPIC_AUTH_TOKEN"] = token;
        start.Environment.Remove("ANTHROPIC_API_KEY");

        try
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            error.WriteLine("Couldn't start Claude Code. Is it installed and on your PATH?");
            return 1;
        }
    }

    private static int UsageError(TextWriter error)
    {
        error.WriteLine(Usage);
        return 1;
    }

    private static (List<string> Positional, Dictionary<string, string> Options) Split(string[] args)
    {
        var positional = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var name = args[i][2..];
                var hasValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) && name is not "refresh";
                options[name] = hasValue ? args[++i] : "true";
            }
            else
            {
                positional.Add(args[i]);
            }
        }

        return (positional, options);
    }
}
```
`omnisrouter claude` passes through every argument except `--url`/`--token` and their values. Because `RunClaude` filters on the raw `args`, a value following `--url` would leak through. Filter by index instead: build `claudeArgs` by walking `args[1..]` and skipping `--url`, `--token` and the item after each.

In `Program.cs`, below the `collect` dispatch, add:
```csharp
if (OmnisRouter.Api.Cli.ModelsCommand.Handles(args))
{
    Environment.Exit(await OmnisRouter.Api.Cli.ModelsCommand.RunAsync(args, Console.Out, Console.Error, Environment.GetEnvironmentVariable));
}
```

- [ ] **Step 4: CLI test**

`tests/OmnisRouter.Api.Tests/ModelsCliTests.cs` runs the CLI against the in-process router:
```csharp
using Microsoft.Extensions.DependencyInjection;
using OmnisRouter.Api.Auth;
using OmnisRouter.Api.Cli;
using OmnisRouter.Store;
using OmnisRouter.Store.Entities;

namespace OmnisRouter.Api.Tests;

public class ModelsCliTests
{
    [Fact]
    public async Task Missing_token_is_a_clear_error()
    {
        var error = new StringWriter();
        var code = await ModelsCommand.RunAsync(["map", "show"], new StringWriter(), error, _ => null);
        Assert.Equal(1, code);
        Assert.Contains("OMNISROUTER_TOKEN", error.ToString());
    }

    [Fact]
    public void Recognises_its_commands_only()
    {
        Assert.True(ModelsCommand.Handles(["provider", "list"]));
        Assert.True(ModelsCommand.Handles(["map", "show"]));
        Assert.True(ModelsCommand.Handles(["claude"]));
        Assert.False(ModelsCommand.Handles(["collect"]));
        Assert.False(ModelsCommand.Handles([]));
    }
}
```
The full round trip (add preset, map, show) runs against a real router in Task 13's smoke step, because `ModelsCommand` builds its own `HttpClient` from a URL and the test server has no socket.

- [ ] **Step 5: Run and commit**

Run: `dotnet test OmnisRouter.slnx` → green.
```bash
git add src/OmnisRouter.LocalProxy src/OmnisRouter.Api/Cli src/OmnisRouter.Api/Program.cs src/OmnisRouter.Api/OmnisRouter.Api.csproj tests/OmnisRouter.LocalProxy.Tests/ModelMappingClientTests.cs tests/OmnisRouter.Api.Tests/ModelsCliTests.cs
git commit -m "Add provider, map and claude commands to the CLI

omnisrouter claude starts Claude Code pointed at the router for that one
process, so nothing on the machine changes."
```

---

### Task 12: Tray Models window

After Task 11. Owns: `src/OmnisRouter.Tray/ModelsWindow.cs`, `src/OmnisRouter.Tray/TrayContext.cs` (menu item and popup line only), `src/OmnisRouter.Tray/StatusPopup.cs` (mapped line only).

**Files:**
- Create: `src/OmnisRouter.Tray/ModelsWindow.cs`
- Modify: `src/OmnisRouter.Tray/TrayContext.cs` (add "Models…" next to "Keys…", same pattern as line ~658)
- Modify: `src/OmnisRouter.Tray/StatusPopup.cs` (one line listing mapped slots)

**Interfaces:**
- Consumes: `RouterController.ManagementClient`, `RouterController.Status`, `RouterController.StatusChanged`, `DialogChrome.*`, and Task 11's client methods.

- [ ] **Step 1: Write the window**

`src/OmnisRouter.Tray/ModelsWindow.cs`:
```csharp
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using OmnisRouter.LocalProxy;

namespace OmnisRouter.Tray;

/// <summary>
/// Providers and slot maps (spec 2026-12-11, section 3). Top half: add a provider from a preset,
/// paste its key, test it, refresh its models. Bottom half: an ordered chain of models for each
/// Claude slot. A slot left empty goes to the scorer. Disabled until the router is running.
/// </summary>
internal sealed class ModelsWindow : Form
{
    private const int DialogWidth = 720;
    private static readonly string[] Slots = ["fable", "opus", "sonnet", "haiku"];

    private readonly RouterController _router;
    private readonly TableLayoutPanel _grid;
    private readonly Label _notReady;
    private readonly Label _error;
    private readonly ComboBox _presetPicker;
    private readonly TextBox _presetKey;
    private readonly Button _addPreset;
    private readonly ListView _providers;
    private readonly Button _test;
    private readonly Button _refresh;
    private readonly Button _remove;
    private readonly Dictionary<string, ListBox> _chains = new();
    private readonly ComboBox _modelPicker;
    private readonly ComboBox _slotPicker;
    private readonly Button _addToSlot;
    private readonly Button _up;
    private readonly Button _down;
    private readonly Button _drop;
    private readonly Button _saveSlots;
    private IReadOnlyList<ProviderInfo> _providerData = [];
    private int _row;

    public ModelsWindow(RouterController router)
    {
        _router = router;
        DialogChrome.Apply(this, "OmnisRouter models");

        _grid = DialogChrome.Grid(
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.Percent, 100f),
            new ColumnStyle(SizeType.AutoSize),
            new ColumnStyle(SizeType.AutoSize));

        AddFull(new Label
        {
            Text = "Send each Claude model to a model of your choosing. Add a provider, then give each slot an ordered list: "
                 + "if the first is rate-limited or down, the next one answers. An empty slot goes to the router's scorer.",
            AutoSize = true,
            MaximumSize = new Size(DialogWidth - 28, 0),
            Margin = new Padding(0, 0, 0, 8),
        });

        _notReady = new Label { Text = "Start the router first. Everything here is disabled until it is ready.", AutoSize = true, ForeColor = Color.Firebrick };
        AddFull(_notReady);

        AddFull(DialogChrome.Title("Providers"));
        _presetPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _presetKey = new TextBox { UseSystemPasswordChar = true, PlaceholderText = "API key (not needed for local)", Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _addPreset = new Button { Text = "Add", AutoSize = true, MinimumSize = new Size(72, 26) };
        AddRow(new Label { Text = "Add", AutoSize = true, Anchor = AnchorStyles.Left }, _presetPicker, _presetKey, _addPreset);

        _providers = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, Height = 140, Dock = DockStyle.Fill };
        _providers.Columns.Add("Provider", 200);
        _providers.Columns.Add("Status", 130);
        _providers.Columns.Add("Models", 80);
        AddFull(_providers);

        _test = new Button { Text = "Test", AutoSize = true, MinimumSize = new Size(72, 26) };
        _refresh = new Button { Text = "Refresh models", AutoSize = true, MinimumSize = new Size(110, 26) };
        _remove = new Button { Text = "Remove", AutoSize = true, MinimumSize = new Size(80, 26) };
        var providerButtons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 10) };
        providerButtons.Controls.AddRange([_test, _refresh, _remove]);
        AddFull(providerButtons);

        AddFull(DialogChrome.Title("Slots"));
        foreach (var slot in Slots)
        {
            var list = new ListBox { Height = 52, IntegralHeight = false, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 0, 6) };
            _chains[slot] = list;
            var name = new Label { Text = char.ToUpperInvariant(slot[0]) + slot[1..], AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Top, Margin = new Padding(0, 4, 12, 0) };
            _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _grid.Controls.Add(name, 0, _row);
            _grid.Controls.Add(list, 1, _row);
            _grid.SetColumnSpan(list, 3);
            _row++;
        }

        _slotPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 90, Margin = new Padding(0, 0, 8, 0) };
        _slotPicker.Items.AddRange(Slots);
        _slotPicker.SelectedIndex = 3;
        _modelPicker = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 0, 8, 0) };
        _addToSlot = new Button { Text = "Add to slot", AutoSize = true, MinimumSize = new Size(90, 26) };
        AddRow(_slotPicker, _modelPicker, new Label(), _addToSlot);

        _up = new Button { Text = "Up", AutoSize = true, MinimumSize = new Size(60, 26) };
        _down = new Button { Text = "Down", AutoSize = true, MinimumSize = new Size(60, 26) };
        _drop = new Button { Text = "Take out", AutoSize = true, MinimumSize = new Size(80, 26) };
        var slotButtons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0, 4, 0, 0) };
        slotButtons.Controls.AddRange([_up, _down, _drop]);
        AddFull(slotButtons);

        _error = new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(DialogWidth - 28, 0), Margin = new Padding(0, 6, 0, 0) };
        AddFull(_error);

        _saveSlots = DialogChrome.Button("Save slots");
        var close = DialogChrome.Button("Close", DialogResult.OK);
        DialogChrome.Compose(this, DialogWidth, _grid, DialogChrome.ButtonBar(close, _saveSlots));
        CancelButton = close;

        _addPreset.Click += async (_, _) => await AddPresetAsync();
        _test.Click += async (_, _) => await TestAsync();
        _refresh.Click += async (_, _) => await RefreshModelsAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _addToSlot.Click += (_, _) => AddToSlot();
        _up.Click += (_, _) => Move(-1);
        _down.Click += (_, _) => Move(+1);
        _drop.Click += (_, _) => Drop();
        _saveSlots.Click += async (_, _) => await SaveSlotsAsync();

        _router.StatusChanged += OnStatusChanged;
        FormClosed += (_, _) => _router.StatusChanged -= OnStatusChanged;
        Load += async (_, _) => await ReloadAsync();
        ApplyGate();
    }

    private bool IsReady => _router.ManagementClient is not null && _router.Status.State == RouterProcessState.Running;

    private RouterManagementClient Client => _router.ManagementClient!;

    private void OnStatusChanged(object? sender, RouterStatus status)
    {
        ApplyGate();
        if (status.State == RouterProcessState.Running)
        {
            _ = ReloadAsync();
        }
    }

    private void ApplyGate()
    {
        var ready = IsReady;
        _notReady.Visible = !ready;
        foreach (var c in new Control[] { _presetPicker, _presetKey, _addPreset, _providers, _test, _refresh, _remove, _slotPicker, _modelPicker, _addToSlot, _up, _down, _drop, _saveSlots })
        {
            c.Enabled = ready;
        }

        foreach (var list in _chains.Values)
        {
            list.Enabled = ready;
        }
    }

    private async Task ReloadAsync()
    {
        if (!IsReady)
        {
            return;
        }

        try
        {
            var presets = await Client.ListPresetsAsync().ConfigureAwait(true);
            _providerData = await Client.ListProvidersAsync().ConfigureAwait(true);
            var slots = await Client.GetSlotsAsync().ConfigureAwait(true);

            var added = _providerData.Select(p => p.Id).ToHashSet();
            _presetPicker.Items.Clear();
            foreach (var preset in presets.Where(p => !added.Contains(p.Id)))
            {
                _presetPicker.Items.Add(new PickerItem(preset.Id, preset.DisplayName));
            }

            if (_presetPicker.Items.Count > 0)
            {
                _presetPicker.SelectedIndex = 0;
            }

            _providers.Items.Clear();
            foreach (var p in _providerData)
            {
                var status = p.IsLocal ? "local" : p.HasKey ? "key set" : "no key";
                _providers.Items.Add(new ListViewItem([p.DisplayName, status, p.Models.Count.ToString()]) { Tag = p.Id });
            }

            _modelPicker.Items.Clear();
            foreach (var p in _providerData.Where(p => p.IsLocal || p.HasKey))
            {
                foreach (var m in p.Models)
                {
                    _modelPicker.Items.Add(new PickerItem($"{p.Id}/{m.Id}", $"{p.Id}/{m.Id}   ({m.PriceTag(p.IsLocal)})"));
                }
            }

            foreach (var slot in Slots)
            {
                _chains[slot].Items.Clear();
                foreach (var item in slots.TryGetValue(slot, out var chain) ? chain : [])
                {
                    _chains[slot].Items.Add(item);
                }
            }

            _error.Text = "";
        }
        catch (HttpRequestException ex)
        {
            _error.Text = ex.Message;
        }
    }

    private async Task AddPresetAsync()
    {
        if (_presetPicker.SelectedItem is not PickerItem preset)
        {
            return;
        }

        try
        {
            var key = _presetKey.Text.Trim();
            await Client.AddProviderFromPresetAsync(preset.Value, key.Length == 0 ? null : key).ConfigureAwait(true);
            _presetKey.Clear();
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (HttpRequestException ex)
        {
            _error.Text = ex.Message;
        }
    }

    private string? SelectedProvider => _providers.SelectedItems.Count == 1 ? _providers.SelectedItems[0].Tag as string : null;

    private async Task TestAsync()
    {
        if (SelectedProvider is not { } id)
        {
            _error.Text = "Pick a provider first.";
            return;
        }

        try
        {
            _error.ForeColor = Color.DimGray;
            _error.Text = $"Testing {id}...";
            var result = await Client.TestProviderAsync(id, model: null).ConfigureAwait(true);
            _error.ForeColor = result.Ok ? Color.SeaGreen : Color.Firebrick;
            _error.Text = result.Ok
                ? $"{id}/{result.Model} answered in {result.LatencyMs} ms."
                : $"{id}/{result.Model} failed: {result.Error}";
        }
        catch (HttpRequestException ex)
        {
            _error.ForeColor = Color.Firebrick;
            _error.Text = ex.Message;
        }
    }

    private async Task RefreshModelsAsync()
    {
        if (SelectedProvider is not { } id || _providerData.FirstOrDefault(p => p.Id == id) is not { BuiltIn: false })
        {
            _error.Text = "Pick a provider you've added. Built-in model lists come with the router.";
            return;
        }

        try
        {
            await Client.RefreshModelsAsync(id).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
        }
        catch (HttpRequestException ex)
        {
            _error.Text = ex.Message;
        }
    }

    private async Task RemoveAsync()
    {
        if (SelectedProvider is not { } id || _providerData.FirstOrDefault(p => p.Id == id) is not { BuiltIn: false })
        {
            _error.Text = "Pick a provider you've added. Built-ins can't be removed, only their keys.";
            return;
        }

        try
        {
            var removed = await Client.RemoveProviderAsync(id).ConfigureAwait(true);
            await ReloadAsync().ConfigureAwait(true);
            if (removed > 0)
            {
                _error.ForeColor = Color.DimGray;
                _error.Text = $"Removed {id}, and took it out of {removed} slot entr{(removed == 1 ? "y" : "ies")}.";
            }
        }
        catch (HttpRequestException ex)
        {
            _error.Text = ex.Message;
        }
    }

    private void AddToSlot()
    {
        if (_slotPicker.SelectedItem is not string slot || _modelPicker.SelectedItem is not PickerItem model)
        {
            return;
        }

        var list = _chains[slot];
        if (list.Items.Contains(model.Value) || list.Items.Count >= 5)
        {
            _error.Text = list.Items.Count >= 5 ? "A slot holds at most five models." : "That model is already in the slot.";
            return;
        }

        list.Items.Add(model.Value);
    }

    private (ListBox List, int Index)? Selected() =>
        _chains.Values.Where(l => l.SelectedIndex >= 0).Select(l => ((ListBox, int)?)(l, l.SelectedIndex)).FirstOrDefault();

    private void Move(int delta)
    {
        if (Selected() is not { } s)
        {
            return;
        }

        var target = s.Index + delta;
        if (target < 0 || target >= s.List.Items.Count)
        {
            return;
        }

        var item = s.List.Items[s.Index];
        s.List.Items.RemoveAt(s.Index);
        s.List.Items.Insert(target, item);
        s.List.SelectedIndex = target;
    }

    private void Drop()
    {
        if (Selected() is { } s)
        {
            s.List.Items.RemoveAt(s.Index);
        }
    }

    private async Task SaveSlotsAsync()
    {
        try
        {
            var slots = Slots.ToDictionary(s => s, s => (IReadOnlyList<string>)_chains[s].Items.Cast<string>().ToList());
            await Client.PutSlotsAsync(slots).ConfigureAwait(true);
            _error.ForeColor = Color.SeaGreen;
            _error.Text = "Slots saved. New requests use them straight away.";
        }
        catch (HttpRequestException ex)
        {
            _error.ForeColor = Color.Firebrick;
            _error.Text = ex.Message;
        }
    }

    private void AddRow(Control c0, Control c1, Control c2, Control c3)
    {
        _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _grid.Controls.Add(c0, 0, _row);
        _grid.Controls.Add(c1, 1, _row);
        _grid.Controls.Add(c2, 2, _row);
        _grid.Controls.Add(c3, 3, _row);
        _row++;
    }

    private void AddFull(Control control)
    {
        _grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _grid.Controls.Add(control, 0, _row);
        _grid.SetColumnSpan(control, 4);
        _row++;
    }

    private sealed record PickerItem(string Value, string Display)
    {
        public override string ToString() => Display;
    }
}
```

- [ ] **Step 2: Menu item and popup line**

In `TrayContext.cs`, wherever "Keys…" is added to the menu, add a "Models…" item directly after it, opening the window exactly as the Keys item does (`using (var win = new ModelsWindow(_router)) { win.ShowDialog(); }`).

In `StatusPopup.cs`, when the router is running, call `ManagementClient.GetSlotsAsync()` alongside the existing refresh. Show one line under the receipts line, e.g. `Haiku → ollama/qwen3-coder · Opus → deepseek/deepseek-v4`. List only mapped slots, take the first model of each chain, and hide the line when nothing is mapped. Use the same label style as the neighbouring lines.

- [ ] **Step 3: Render and look**

Follow the WinForms render-verify routine: build, open the Models window with the router running, two providers added and two slots mapped, capture it to a PNG (`DrawToBitmap` from a debug hook, or a screenshot) and LOOK at it before review. Check for:
- clipped text or a squashed list;
- the key box being wide enough;
- the button bar not overlapping the grid;
- the dialog sizing to content.

Fix and re-render until it's clean. Attach the PNG to the hand-off.

- [ ] **Step 4: Build and commit**

Run: `dotnet build OmnisRouter.slnx -c Debug` (0/0) and `dotnet test OmnisRouter.slnx` (green).
```bash
git add src/OmnisRouter.Tray/ModelsWindow.cs src/OmnisRouter.Tray/TrayContext.cs src/OmnisRouter.Tray/StatusPopup.cs
git commit -m "Tray: a Models window for providers and slot chains"
```

---

### Task 13: End-to-end streaming test, docs and smoke

After Tasks 8, 9 and 11. Owns: `tests/OmnisRouter.Api.Tests/MappedStreamingTests.cs`, `README.md`, `CHANGELOG.md`.

- [ ] **Step 1: Streaming, fallback-before-first-byte and thinking end to end**

`tests/OmnisRouter.Api.Tests/MappedStreamingTests.cs`. Use the `Factory`/`SeedAsync` pattern from `MappedRoutingTests` (copy those two private helpers in, they're small), with a fake that:
- for host `groq.test` returns 503;
- for host `deepseek.test` (seeded as `AnthropicCompatible`, base `https://deepseek.test/anthropic/`, capabilities `Streaming | Tools | Thinking`) returns this SSE body with `Content-Type: text/event-stream`:
```
event: message_start
data: {"type":"message_start","message":{"id":"m","type":"message","role":"assistant","model":"deepseek-v4","content":[],"usage":{"input_tokens":10,"output_tokens":0}}}

event: content_block_start
data: {"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}

event: content_block_delta
data: {"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"hmm"}}

event: content_block_delta
data: {"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"ds-sig"}}

event: content_block_stop
data: {"type":"content_block_stop","index":0}

event: content_block_start
data: {"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}

event: content_block_delta
data: {"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"done"}}

event: content_block_stop
data: {"type":"content_block_stop","index":1}

event: message_delta
data: {"type":"message_delta","delta":{"stop_reason":"end_turn"},"usage":{"output_tokens":5}}

event: message_stop
data: {"type":"message_stop"}

```
Chain for opus: `groq/m`, then `deepseek/deepseek-v4`. Send `{"model":"claude-opus-5-5","stream":true,"max_tokens":50,"thinking":{"type":"enabled","budget_tokens":1000},"messages":[{"role":"user","content":"hi"}]}`.

Assert:
- status 200 and `X-Omnis-Model` = `deepseek/deepseek-v4`;
- `X-Omnis-Fallback` contains `groq/m: skipped: 503`;
- the SSE body contains `"text":"done"`;
- the concatenated `signature_delta` values for index 0 equal `omnis1.deepseek.ds-sig`;
- the DeepSeek request (captured by the fake) reached `/anthropic/v1/messages` with the `thinking` field present;
- after reading the stream to the end, one decision-log entry exists with `Selection == "mapped"` and `ActualOutputTokens == 5`.

Then send a second turn whose assistant message carries the thinking block with signature `omnis1.deepseek.ds-sig`, with opus mapped to `anthropic/claude-opus-5-5` first (seed an Anthropic key, and route the Anthropic built-in client to a fake via `services.AddHttpClient<IUpstreamClient, AnthropicUpstreamClient>().ConfigurePrimaryHttpMessageHandler(...)`). Assert the body the Anthropic fake received contains no `thinking` block. That's the foreign signature being removed.

Run: `dotnet test tests/OmnisRouter.Api.Tests --filter MappedStreamingTests` → PASS.

- [ ] **Step 2: README and CHANGELOG**

Use the writing-no-slop skill for both. In `README.md`, add a section "Using other models with Claude Code" after "Getting started". Keep it short and concrete:
- what slot mapping is, in two sentences;
- the tray route (Models window);
- the CLI route, as a five-line example:
```
omnisrouter provider add ollama
omnisrouter provider models ollama --refresh
omnisrouter provider add groq --key <your Groq key>
omnisrouter map haiku ollama/qwen3-coder:14b groq/llama-4-scout
omnisrouter claude
```
- that each receipt says `mapped`, what it cost, and what it saved against the Claude model asked for;
- that mapped savings are never counted as measured savings;
- the preset list.

Add a CHANGELOG entry under "Unreleased".

- [ ] **Step 3: Manual smoke (needs Rob's machine, no API billing)**

1. Install Ollama if it's not there. Pull `qwen3-coder:14b`, or the largest coder model that fits.
2. Run the router from this branch with a bootstrap token.
3. Map haiku to Ollama and opus to one free hosted preset (NIM), using a key Rob adds himself through the tray, since keys are Rob's to paste.
4. Run `omnisrouter claude`. Check the first line's `apiKeySource` is not an API key, then ask it to read a file and make a one-line edit.
5. Confirm both slots answer, the receipts in `/ui` say mapped, and the tray popup shows the slot line.
6. Stop Ollama mid-session. The next Haiku request should fall back or 503 with a clear trail.

Write the results (what worked, what didn't, latency) into the hand-off to the lead.

- [ ] **Step 4: Full gate and commit**

Run: `dotnet build OmnisRouter.slnx -c Debug` (0 warnings, 0 errors), `dotnet test OmnisRouter.slnx` (all green).
```bash
git add tests/OmnisRouter.Api.Tests/MappedStreamingTests.cs README.md CHANGELOG.md
git commit -m "Document slot mapping and test it end to end with streaming"
```

---

## Self-review notes

- **Spec coverage:**
  - provider identity → Task 1;
  - tables and presets → Tasks 2 and 3;
  - generic clients and auth styles → Task 4;
  - slot detection, fallback, bench, stickiness and timeouts → Tasks 5 and 8;
  - signature trap → Tasks 5 and 6;
  - count_tokens → Task 7;
  - management API → Task 9;
  - tray and CLI → Tasks 11 and 12;
  - receipts → Task 8;
  - OmnisVigil gate and contract → Task 10;
  - tests, docs and smoke → Task 13.
- **Stickiness** is dropped on purpose (deviation 4). Task 10 corrects the spec.
- **Types:**
  - `ProviderId`, `ClaudeSlot`, `AuthHeaderStyle` and `ProviderEndpoint` are defined in Task 1 and used unchanged after.
  - `SlotMapStore.ReloadAsync(OmnisRouterDbContext, CancellationToken)` is used identically in Tasks 8, 9 and 13.
  - `ChainAttempt.ToString()` formats as `provider/model: outcome` everywhere.
