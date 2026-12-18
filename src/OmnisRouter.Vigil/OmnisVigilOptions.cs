namespace OmnisRouter.Vigil;

/// <summary>
/// Configuration for the optional OmnisVigil integration (the paid team control plane). Bound from
/// the "OmnisVigil" configuration section. When <see cref="Enabled"/> is false or the section is
/// absent, the router runs fully standalone (the free tier): no receipt push, no policy poll, only
/// its own local cap and kill-switch.
/// </summary>
public sealed class OmnisVigilOptions
{
    public const string SectionName = "OmnisVigil";

    /// <summary>Turns the integration on. Off by default so the open router is standalone out of the box.</summary>
    public bool Enabled { get; set; }

    /// <summary>Base URL of the OmnisVigil collector, e.g. https://ingest.omnisvigil.fortitude-omnis.group.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Project key (Bearer credential). A secret, supplied from the environment, never committed.</summary>
    public string? ProjectKey { get; set; }

    /// <summary>Stable id for this router deployment (router_id on every receipt). Defaults to the machine name.</summary>
    public string? RouterId { get; set; }

    /// <summary>Flush a receipt batch after this many records.</summary>
    public int BatchSize { get; set; } = 200;

    /// <summary>Flush a receipt batch at least this often, even below <see cref="BatchSize"/>.</summary>
    public int FlushSeconds { get; set; } = 10;

    /// <summary>How often to poll OmnisVigil for the current policy (caps, kill state, allowed models).</summary>
    public int PolicyPollSeconds { get; set; } = 45;

    /// <summary>
    /// Emit the content-free cache-waste block on ingest records. Off by default: a cache_waste field
    /// sent to an OmnisVigil that has not yet accepted it would be rejected under the closed schema,
    /// dropping the whole receipt. Turn on only once the control plane accepts the block (spec 004 D5).
    /// </summary>
    public bool EmitCacheWaste { get; set; }

    /// <summary>
    /// Push mapped receipts (slot-mapped models) and their extra fields. On by default since 1.4.2,
    /// because OmnisVigil accepts selection, requested_model, mapped_saving_usd, the slot_mapped reason
    /// and any chosen_provider slug (live 18 Dec 2026). Set false to keep mapped receipts in the local
    /// log only, for a control plane older than that.
    /// </summary>
    public bool EmitMappedReceipts { get; set; } = true;

    /// <summary>
    /// Log one line at startup pointing at OmnisVigil while the integration isn't connected. On by
    /// default, quiet once OmnisVigil is configured, and set false to silence it.
    /// </summary>
    public bool ShowSignupHint { get; set; } = true;
}
