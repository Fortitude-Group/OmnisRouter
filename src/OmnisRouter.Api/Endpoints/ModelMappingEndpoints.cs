using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OmnisRouter.Api.Mapping;
using OmnisRouter.Api.Routing;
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
                || NormalizeBaseUrl(Str(body, "base_url")) is not { } baseUrl
                || ParseAuth(Str(body, "auth")) is not { } auth)
            {
                throw new OmnisException(400, "invalid_request",
                    "Give preset_id, or all of id, kind (openai_compatible or anthropic_compatible), display_name, base_url (an http or https URL) and auth (bearer, x_api_key or none).");
            }

            row = new ProviderEndpointRow
            {
                TenantId = Tenant, Id = id, Kind = kind, DisplayName = name, BaseUrl = baseUrl, Auth = auth,
                Capabilities = ModelCapabilities.Streaming | ModelCapabilities.Tools,
                FirstByteTimeoutSeconds = IsLocal(baseUrl) ? 120 : 30, CreatedAt = DateTimeOffset.UtcNow,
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
        var apiKey = Str(body, "api_key")?.Trim();
        if (apiKey is not null && HeaderText.HasControlCharacter(apiKey))
        {
            throw new OmnisException(400, "invalid_request", "api_key can't contain control characters or line breaks.");
        }

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            db.ProviderKeys.Add(new ProviderKey
            {
                Id = Guid.NewGuid().ToString("n"), TenantId = Tenant, Provider = row.Id,
                Label = $"{row.Id} ({Environment.MachineName})", ApiKey = apiKey, KeyVersion = 1, CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, CancellationToken.None);
        var models = await db.ProviderModels.AsNoTracking().Where(m => m.TenantId == Tenant && m.ProviderId == row.Id).ToListAsync(ct);
        return Results.Created($"/v1/providers/{row.Id}", RowJson(row, !string.IsNullOrWhiteSpace(apiKey), models));
    }

    private static async Task<IResult> UpdateProviderAsync(
        string id, HttpContext http, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        var body = await ReadBodyAsync(http, ct);

        if (body.TryGetProperty("display_name", out var nameValue))
        {
            row.DisplayName = nameValue.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameValue.GetString())
                ? nameValue.GetString()!
                : throw new OmnisException(400, "invalid_request", "display_name must be a non-empty string.");
        }

        if (Str(body, "base_url") is { } url)
        {
            row.BaseUrl = NormalizeBaseUrl(url) ?? throw new OmnisException(400, "invalid_request", "base_url must be an absolute http or https URL.");
        }

        if (body.TryGetProperty("first_byte_timeout_seconds", out var t))
        {
            row.FirstByteTimeoutSeconds = t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var seconds) && seconds is >= 5 and <= 600
                ? seconds
                : throw new OmnisException(400, "invalid_request", "first_byte_timeout_seconds must be a whole number from 5 to 600.");
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, CancellationToken.None);
        return Results.Ok(RowJson(row, await HasKeyAsync(db, row.Id, ct), await ModelsAsync(db, row.Id, ct)));
    }

    private static async Task<IResult> DeleteProviderAsync(
        string id, OmnisRouterDbContext db, SlotMapStore slotMaps, CancellationToken ct)
    {
        var row = await FindRowAsync(db, id, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var slots = await db.SlotMapEntries.Where(s => s.TenantId == Tenant && s.ProviderId == row.Id).ToListAsync(ct);
        db.SlotMapEntries.RemoveRange(slots);
        db.ProviderModels.RemoveRange(await db.ProviderModels.Where(m => m.TenantId == Tenant && m.ProviderId == row.Id).ToListAsync(ct));
        db.ProviderKeys.RemoveRange(await db.ProviderKeys.Where(k => k.TenantId == Tenant && k.Provider == row.Id).ToListAsync(ct));
        db.ProviderEndpoints.Remove(row);
        await db.SaveChangesAsync(ct);
        await RenumberAsync(db, ct);
        await tx.CommitAsync(CancellationToken.None);
        await slotMaps.ReloadAsync(db, CancellationToken.None);
        return Results.Ok(new { removed_slot_entries = slots.Count });
    }

    private static async Task<IResult> RefreshModelsAsync(
        string id, OmnisRouterDbContext db, IModelDiscovery discovery, IProviderCredentialResolver credentials,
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
        catch (TimeoutException)
        {
            throw new OmnisException(502, "upstream_unreachable", $"Couldn't read {row.DisplayName}'s model list: it didn't answer in time.");
        }

        var existing = (await ModelsAsync(db, row.Id, ct)).Select(m => m.ModelId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = row.Auth == AuthHeaderStyle.None ? 0m : (decimal?)null;
        foreach (var modelId in ids.Where(m => existing.Add(m)))
        {
            db.ProviderModels.Add(new ProviderModelRow
            {
                TenantId = Tenant, ProviderId = row.Id, ModelId = modelId,
                InputUsdPerMTok = free, OutputUsdPerMTok = free, Source = "discovered",
            });
        }

        await db.SaveChangesAsync(ct);
        await slotMaps.ReloadAsync(db, CancellationToken.None);
        return Results.Ok(RowJson(row, await HasKeyAsync(db, row.Id, ct), await ModelsAsync(db, row.Id, ct)));
    }

    private static async Task<IResult> TestProviderAsync(
        string id, HttpContext http, OmnisRouterDbContext db, IUpstreamClientFactory factory,
        IProviderCredentialResolver credentials, CancellationToken ct)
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
                InvalidOperationException => "the provider's reply couldn't be read",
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
        var seenSlots = new HashSet<ClaudeSlot>();
        foreach (var property in body.EnumerateObject())
        {
            if (!TryParseSlot(property.Name, out var slot) || property.Value.ValueKind != JsonValueKind.Array)
            {
                throw new OmnisException(400, "invalid_request", $"'{property.Name}' isn't a slot. Use fable, opus, sonnet or haiku, each with a list.");
            }

            if (!seenSlots.Add(slot))
            {
                throw new OmnisException(400, "invalid_request", $"The {property.Name} slot appears twice.");
            }

            if (property.Value.EnumerateArray().Any(v => v.ValueKind != JsonValueKind.String))
            {
                throw new OmnisException(400, "invalid_request", $"Every entry in the {property.Name} slot must be a provider/model string.");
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
                if (!HeaderText.IsPrintableAscii(item))
                {
                    throw new OmnisException(400, "invalid_request",
                        $"Entries in the {property.Name} slot must be plain ASCII text with no control characters or line breaks.");
                }

                var slash = item.IndexOf('/');
                if (slash <= 0 || slash == item.Length - 1
                    || !ProviderId.TryParse(item[..slash], out var provider) || !known.Contains(provider))
                {
                    throw new OmnisException(400, "invalid_request", $"'{item}' must be provider/model with a provider you've added.");
                }

                replacement.Add(new SlotMapEntry { TenantId = Tenant, Slot = slot, Position = position, ProviderId = provider, ModelId = item[(slash + 1)..] });
            }
        }

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            db.SlotMapEntries.RemoveRange(await db.SlotMapEntries.Where(s => s.TenantId == Tenant).ToListAsync(ct));
            await db.SaveChangesAsync(ct);
            db.SlotMapEntries.AddRange(replacement);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(CancellationToken.None);
        }

        await slotMaps.ReloadAsync(db, CancellationToken.None);
        return Results.Ok(await SlotsJsonAsync(db, ct));
    }

    private static bool TryParseSlot(string name, out ClaudeSlot slot)
    {
        slot = default;
        return name.ToLowerInvariant() is "fable" or "opus" or "sonnet" or "haiku"
            && Enum.TryParse(name, ignoreCase: true, out slot);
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

    private static async Task<string> KeyOrEmptyAsync(ProviderEndpointRow row, IProviderCredentialResolver credentials, CancellationToken ct)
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
            // The snapshot is per 1k tokens; 1,000 tokens stays under any long-context tier, so this is the base rate.
            return (input ? pricing.EstimateUsd(model, 1000, 0) : pricing.EstimateUsd(model, 0, 1000)) * 1000m;
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    internal static async Task<JsonElement> ReadBodyAsync(HttpContext http, CancellationToken ct, bool allowEmpty = false)
    {
        if (allowEmpty)
        {
            // A chunked body (the CLI's JsonContent) has no Content-Length, so read it to find out.
            using var reader = new StreamReader(http.Request.Body);
            var text = await reader.ReadToEndAsync(ct);
            if (string.IsNullOrWhiteSpace(text))
            {
                return JsonDocument.Parse("{}").RootElement.Clone();
            }

            try
            {
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.ValueKind == JsonValueKind.Object
                    ? doc.RootElement.Clone()
                    : throw new OmnisException(400, "invalid_request", "Request body must be a JSON object.");
            }
            catch (JsonException)
            {
                throw new OmnisException(400, "invalid_request", "Request body is not valid JSON.");
            }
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

    private static string? NormalizeBaseUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? (url!.EndsWith('/') ? url : url + "/")
            : null;

    private static bool IsLocal(string url) => new Uri(url).IsLoopback;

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
