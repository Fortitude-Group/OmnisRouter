# OmnisRouter API

Base URL: your self-host address (default `http://localhost:8080`). All routes except `/health`,
`/readyz`, `/`, and `/ui` require `Authorization: Bearer <router-token>`. Errors are returned in the
**client's original wire format's** error shape (Anthropic / OpenAI / Gemini), so existing clients
handle them unchanged.

## Routed endpoints (base-URL-swap compatible)

| Client format | Endpoint | Streaming |
|---|---|---|
| OpenAI Chat Completions | `POST /v1/chat/completions` | `"stream": true` → OpenAI SSE chunks + `[DONE]` |
| Anthropic Messages | `POST /v1/messages` | `"stream": true` → Anthropic named-event SSE |
| Gemini generateContent | `POST /v1beta/models/{model}:generateContent` / `:streamGenerateContent` | the `:stream…` action streams |

The chosen model may live on a **different** provider than the request format. Capabilities that
can't cross faithfully (vision→non-vision, cache-pin→provider without it, thinking-signature→different
model, strict schema / parallel-same-tool→Gemini) are **refused with an explicit 4xx**, never silently
dropped. Remote image URLs are fetched + inlined when the target provider can't dereference them.

## Routing receipt headers (on every routed response)

| Header | Meaning |
|---|---|
| `X-Omnis-Model` | `provider/model_id` chosen |
| `X-Omnis-Confidence` | top-1 softmax confidence (0–1) |
| `X-Omnis-Cluster` | intent cluster id |
| `X-Omnis-Policy` | routing-model `policy_version` |
| `X-Omnis-Decision` | `Routed` \| `Escalated` |
| `X-Omnis-Reason` | `CheapestCapable` / `ConfidenceBelowFloor` / `SessionPinned` / … |
| `X-Omnis-Cost-Usd` · `X-Omnis-Cost-Delta-Vs-Big` | estimated cost · savings vs strongest candidate |
| `X-Omnis-Session-Pin` | `applied` \| `none` |
| `X-Omnis-Capability-Notice` | *(only on a non-fatal degradation, e.g. `remote_image_will_be_fetched`)* |
| `X-Omnis-Selection` | `scored` (the scorer picked) \| `mapped` (a Claude slot map picked) |
| `X-Omnis-Requested-Model` | *(mapped only)* the model the client asked for, capped at 200 characters. Anything that isn't printable ASCII is shown as `?` |
| `X-Omnis-Fallback` | *(mapped only)* every model the chain tried, in order, as `provider/model: outcome` joined by `; `. Outcomes are `answered`, `skipped: <reason>` (an HTTP status, `benched <n>s`, `no key`, `not allowed by policy`, `connection failed`, `no response in time` or a capability) and, when a request ends early, `tried`, `failed` or `cancelled`. Capped at 1,000 characters |

### Cache-hygiene headers *(only when an analysis ran for the request)*

Present only when the request used prompt caching, had a prior request to compare against, and the
analysis found a miss worth reporting. Absent otherwise — measurement is fail-open, so a routed
response never depends on it. All figures are content-free (scalars and closed-set labels).

| Header | Meaning |
|---|---|
| `X-Omnis-Cache-Cause` | why the cache prefix diverged: `crlf_drift` / `trailing_whitespace` / `volatile_header` / `timestamp_injection` / `concat_order_change` / `tool_definition_churn` / `model_change` / `system_prompt_change` / `genuine_edit` |
| `X-Omnis-Cache-Avoidable` | `true` \| `false` (false for model/system-prompt/genuine change) |
| `X-Omnis-Cache-Recomputed-Tokens` | tokens paid at cache-write price on this miss |
| `X-Omnis-Cache-Waste-Gbp` | avoidable-miss cost in GBP; `0` when unavoidable |
| `X-Omnis-Cache-Fix` | *(only when a fix ran)* the normaliser applied: `line_ending` / `trailing_whitespace` / `tool_ordering` |
| `X-Omnis-Cache-Saved-Tokens` · `X-Omnis-Cache-Saved-Gbp` | *(with `-Fix`)* tokens the fix turned write→read · their value in GBP |
| `X-Omnis-Cache-Pricing-Version` · `X-Omnis-Cache-Fx-Date` | pricing snapshot date · USD→GBP rate date behind the £ figures |
| `X-Omnis-Cache-Shadow` | `true` on a flat-rate subscription: the £ is a shadow figure, never a bill |

## Transparency & management

| Method + path | Purpose |
|---|---|
| `POST /v1/route` | Full routing decision (JSON per [routing-receipt.schema.json](../specs/001-omnisrouter/contracts/routing-receipt.schema.json)) — **no upstream call, no cost** |
| `GET /v1/analytics/routing-decisions` | NDJSON decision-log export; filters `from,to,cluster_id,decision,provider,limit,cursor`. Content-free: a non-reversible `request_hash`, never prompt/response text or keys |
| `GET /v1/analytics/cache-hygiene/summary` | Content-free running totals of cache waste and recovered saving (since-start and today), read O(1) from an in-memory tally. Every £ carries its pricing/FX basis and a bill-versus-shadow marker. Drives the tray popup |
| `GET /v1/cache-hygiene/fixes` · `PUT /v1/cache-hygiene/fixes` | Read/set the enabled byte-mutating fix classes at runtime (`{local, effective, policy_overrides}`; PUT body `{ "enabled": [...] }`). An OmnisVigil policy override still wins, so `effective` is the truth |
| `GET /v1/models` | Advertised candidate model pool |
| `POST /v1/keys` | Add a BYOK provider key `{provider,label,api_key}` → `201 {id,provider,label,created_at}` (never echoes the key) |
| `GET /v1/keys` · `DELETE /v1/keys/{id}` | List (redacted) · delete |
| `POST /v1/messages/count_tokens` | Anthropic `count_tokens` for any Anthropic-format request → `200 {input_tokens}`. A local estimate (about four characters a token over the whole body), never the provider's own count |
| `GET /ui` | Self-host dashboard (spend, savings, recent decisions) |
| `GET /health` · `GET /readyz` | Liveness · readiness (DB reachable) |

## Model slot mapping

Send Claude Code's Fable, Opus, Sonnet and Haiku slots to models you choose. A mapped `POST /v1/messages`
walks the slot's list in order and skips a model that fails before answering or is benched after a
rate limit. A slot with no list goes to the scorer as before. None of these routes ever returns a key.

| Method + path | Purpose |
|---|---|
| `GET /v1/presets` | Built-in provider presets → `[{id, display_name, kind, base_url, auth, key_url, models: [{id, input_usd_per_mtok, output_usd_per_mtok}]}]` |
| `GET /v1/providers` | Every provider, built-ins first → `[{id, built_in, kind, display_name, base_url, auth, preset_id, first_byte_timeout_seconds, has_key, models: [{id, input_usd_per_mtok, output_usd_per_mtok, source}]}]`. `source` is `catalog`, `preset` or `discovered` |
| `POST /v1/providers` | Add a provider. Either `{preset_id, api_key?}` or `{id, kind, display_name, base_url, auth, api_key?}` with `kind` `openai_compatible` \| `anthropic_compatible` and `auth` `bearer` \| `x_api_key` \| `none` → `201` with the provider. `400` for a built-in id or bad field, `409` if the id exists. `api_key` is trimmed and refused if it holds control characters |
| `PATCH /v1/providers/{id}` | Change `display_name`, `base_url` or `first_byte_timeout_seconds` (5 to 600) → `200` with the provider |
| `DELETE /v1/providers/{id}` | Remove the provider, its models, its key and every slot entry that used it → `200 {removed_slot_entries}` |
| `POST /v1/providers/{id}/models/refresh` | Read the provider's model list and add new ids. Prices already stored are never overwritten → `200` with the provider. `502 upstream_unreachable` if it can't be read, `400 no_provider_key` if a keyed provider has no key |
| `POST /v1/providers/{id}/test` | Send a one-token ping, body `{model?}` (defaults to the first slot entry or model for that provider) → `200 {ok, model, latency_ms, error}`. A failed ping is still a `200` with `ok: false` |
| `GET /v1/slots` | The slot map → `{fable: [...], opus: [...], sonnet: [...], haiku: [...]}`, each entry `provider/model` |
| `PUT /v1/slots` | Replace the whole map, body as `GET` returns it. Up to 5 models a slot, no repeats, and each provider must be a built-in or one you've added. Entries must be printable ASCII → `200` with the new map |

## Auth & tenancy

- **Router tokens** authenticate clients; stored as SHA-256 hashes. Bootstrap the first token with the
  `Omnis:BootstrapToken` config value on startup (seeded only when the store has none).
- v1 is single-tenant (`default`); the schema and code carry `TenantId` for a future hosted layer.
