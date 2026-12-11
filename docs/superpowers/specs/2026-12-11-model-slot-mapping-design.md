# Model slot mapping: route Claude Code to any provider

Date: 2026-12-11. Status: design agreed, plan next.

## Goal

Let someone without a Claude subscription point Claude Code at OmnisRouter, pick cheap, free or local
models for each Claude slot, and have it just work. What sets it apart from other proxies that do this
is that every request still gets a receipt with its real cost and its saving against the Claude model
that was asked for.

This is OmnisRouter's own code. Other projects in this space (free-claude-code, AGPL) were read for the
feature list only. None of their code is used or consulted.

## Decisions (agreed 2026-12-11)

1. Audience: cheap or free coding for people without a Claude plan. The scorer stays as it is.
2. Selection: one ordered model chain per Claude slot (`fable`, `opus`, `sonnet`, `haiku`). A slot with
   no map falls through to the existing scorer.
3. Providers: two generic kinds, `OpenAiCompatible` and `AnthropicCompatible`, plus about 10 shipped
   presets and a custom entry. No subscription OAuth logins.
4. Failure: ordered fallback per slot, with `Retry-After` benching. No multi-key rotation.
5. Setup: stored in the router, managed through new API endpoints, with a tray Models window and CLI
   commands shipped together.
6. Receipts: every mapped request is priced, and its saving is measured against the requested Claude
   model. Receipts say `mapped` or `scored`, so the two never blur.

## 1. Provider identity and data model

`ModelRef(Provider, ModelId)` currently hangs off a fixed four-value `Provider` enum, which is switched
on in about 11 places. User-added endpoints can't live in an enum.

- Rename the enum to `ProviderKind` (wire format): `Anthropic`, `OpenAI`, `Gemini`, `OpenRouter`,
  `OpenAiCompatible`, `AnthropicCompatible`.
- New `ProviderId` value type (lower-case slug). `ModelRef` becomes `ModelRef(ProviderId Provider,
  string ModelId)`. The built-ins keep fixed ids `anthropic`, `openai`, `gemini`, `openrouter`, so
  pricing keys, receipts and OmnisBench data are unchanged.
- New `Providers` table: `Id`, `Kind`, `DisplayName`, `BaseUrl`, `PresetId` (nullable), `AuthHeader`
  (`x-api-key` or `bearer`), `Capabilities`, `FirstByteTimeout`, `CreatedAt`. Built-ins are implicit
  rows, not stored.
- `ProviderKeys` gains a `ProviderId` column. The migration (SQLite and Npgsql) fills it from the
  enum column, so every existing key keeps resolving. Keys are optional for local endpoints.
- New `ProviderModels` table: `ProviderId`, `ModelId`, `InputPricePerMTok`, `OutputPricePerMTok`
  (both nullable: null means unpriced, never guessed), `Capabilities` override (nullable), `Source`
  (`preset`, `discovered`, `manual`).
- New `SlotMaps` table: `Slot`, `Position`, `ProviderId`, `ModelId`. Position order is the fallback
  chain.
- Presets ship as embedded JSON: id, kind, base URL, auth header, key sign-up link, default
  capabilities, first-byte timeout, known models with dated prices (same convention as the pricing
  snapshot). First set: NVIDIA NIM, Groq, Cerebras, DeepSeek (Anthropic-compatible), Kimi/Moonshot
  (Anthropic-compatible), Z.ai GLM (Anthropic-compatible), Mistral, Together, Fireworks, Ollama,
  LM Studio. Exact URLs and prices are checked against each provider's docs during implementation.

The scorer, calibration and candidate pool keep working on the built-ins only. A user-added provider
enters the request path only through a slot map.

## 2. Request path

The new step sits in `RoutedRequestHandler`, after the kill switch and caps (which still apply) and
before `policy.Decide`.

1. Slot detection: Anthropic-format requests only. The family is parsed from the model name, so
   `claude-opus-5-5`, `claude-opus-5-5[1m]` and dated aliases all map to `opus`. OpenAI- and
   Gemini-format clients are untouched.
2. No map for the slot: the existing scorer runs as now.
3. Map present: walk the chain. For each candidate:
   - `CapabilityGuard` first (images, tools and so on). A failure is a recorded skip, not a call.
   - Benched (inside a `Retry-After` window): skip.
   - Call it. A 429, 5xx, connection refusal or first-byte timeout benches it if it was rate-limited,
     records the reason and moves on. A failure after the first streamed byte goes to the client as a
     normal Anthropic error.
   - Nothing left: `503 no_mapped_model_available`, listing each candidate and why it was skipped.
4. No session pin: each request walks the chain from the top, and the rate-limit bench is what stops
   a model being retried. `SessionPinner` stays a scorer-only thing.

Upstream clients:

- `OpenAiCompatible` reuses the OpenAI mappers with the row's base URL and key. `OpenRouter` likely
  becomes a preset of this kind with its extra headers.
- `AnthropicCompatible` reuses the Anthropic client with the row's base URL and auth header.
- A factory builds one client per `Providers` row and rebuilds it when the row changes.

Traps:

- Thinking signatures: before sending to real Anthropic, strip thinking blocks whose signature didn't
  come from Anthropic (an earlier turn answered by another provider). The result is the same history
  Claude Code sends after a model switch.
- `POST /v1/messages/count_tokens` isn't served today. The plan's first task checks whether Claude
  Code calls it when `ANTHROPIC_BASE_URL` is set. If it does, serve a local estimate.
- First-byte timeout is per provider: 30s default for hosted, 120s for local, so a cold Ollama model
  load isn't treated as a failure.

## 3. Management API, tray and CLI

API (same router-token auth as `/v1/keys`):

- `GET /v1/presets`
- `GET/POST/PATCH/DELETE /v1/providers` (`POST` accepts `presetId`)
- `POST /v1/providers/{id}/models/refresh`: read the endpoint's `/models`, upsert as `discovered`,
  never overwrite a price the user set
- `POST /v1/providers/{id}/test`: one-token request, returns ok or the error, plus latency
- `GET/PUT /v1/slots`: whole-map replace, so a chain is never half saved
- `/v1/keys` accepts `providerId` and still accepts the old enum value

Tray: a Models window, opened next to Keys. `DialogChrome`, one flat grid, rendered to PNG and checked
before review.

- Providers: Add (presets plus Custom), key box (stored by the router, encrypted, as in Keys), Test, Refresh models, a status
  dot per row (ok, rate-limited, untested).
- Slots: four rows, each an ordered chain with add, remove, up and down. The picker lists every model
  tagged `free`, `local`, a price, or `unpriced`.
- Status popup: a line showing the mapped slots, and mapped savings shown separately from scored.

CLI:

```
omnisrouter provider presets | list | add <preset|--custom <url> --kind openai|anthropic> [--key <k>]
omnisrouter provider test <id> | models <id> [--refresh] | remove <id>
omnisrouter map <slot> <provider/model> [<provider/model> ...]
omnisrouter map show | clear <slot>
omnisrouter claude [claude args...]
```

`omnisrouter claude` sets `ANTHROPIC_BASE_URL` and `ANTHROPIC_AUTH_TOKEN` for the child process only,
so Claude Code starts without an Anthropic login and nothing on the machine changes. On Windows the
existing Connect window remains the permanent route.

## 4. Receipts and OmnisVigil

Each mapped receipt records: slot, requested model, answering model, the fallback trail (for example
`deepseek/deepseek-v4 skipped: 429, benched 41s`), cost (or `unpriced`), saving against the requested
Claude model, and `selection: mapped`. Scorer receipts carry `selection: scored`. The tray and `/ui`
show mapped and scored savings on separate lines.

OmnisVigil constraints from `docs/omnisvigil-integration-contract.md`:

- The ingest schema is closed: unknown fields reject the record, so new fields must be accepted by Vigil
  before the router sends them (the `cache_waste` pattern).
- `actual_cost_delta_vs_big_usd` is what the savings guarantee pays out on, and means savings against
  the scorer's strongest measured candidate. A mapped saving isn't measured quality and must never
  feed it.

So, in this feature:

- Mapped receipts stay in the local log until OmnisVigil accepts them. They carry their real cost and
  `actual_cost_delta_vs_big_usd: 0` (and the estimate field likewise 0). The gate is
  `OmnisVigil:EmitMappedReceipts`, off by default.
- New optional fields `selection`, `requested_model` and `mapped_saving_usd` are added to the
  contract and schema as an additive v1 change, gated off in the router.

Follow-up in the OmnisVigil repo (separate change, needs Rob's go-ahead): accept those fields, show
mapped savings as their own ledger line outside the guarantee, then switch the router gate on.

## Testing

- Unit:
  - slot detection (including `[1m]`, dated and odd names);
  - the fallback walker against fake upstreams (429 with `Retry-After`, 5xx, refusal, first-byte
    timeout, mid-stream failure);
  - benching and expiry, no pin on the mapped path, capability skips;
  - foreign thinking-signature stripping;
  - preset JSON validation;
  - price maths including unpriced.
- Migration: an old SQLite database with enum-keyed `ProviderKeys` migrates and every key still
  resolves.
- Integration: fake OpenAI-compatible and Anthropic-compatible servers under the test host, carrying
  streaming, tools, images and thinking end to end through `/v1/messages`.
- Contract: receipts still validate against the v1 schema with the gate off.
- Tray: the Models window rendered to PNG and checked.
- Manual smoke before release: real Claude Code via `omnisrouter claude`, Haiku mapped to local
  Ollama and Opus to one free hosted preset.

## Out of scope

- subscription OAuth logins;
- multi-key rotation;
- mapping by request type;
- a web admin page;
- slot maps for OpenAI- and Gemini-format clients;
- adding new models to the scorer or OmnisBench;
- the OmnisVigil-side change, which is its own follow-up.

## Changes found during planning (2026-12-11)

1. Mapped receipts stay local until Vigil accepts them. Vigil's schema is stricter than this spec
assumed. `chosen_provider` is an enum of the four built-ins, so a receipt for a model on Groq would be
rejected. The router holds mapped receipts back until `OmnisVigil:EmitMappedReceipts` is turned on.

2. The mapped path has its own capability guard. The global guard refuses thinking and cache-pin
requests on models without those flags, which would refuse most Claude Code traffic to an
OpenAI-compatible model. Mapped dispatch refuses only vision on a non-vision model and tools on a model
with no tools. Thinking is degraded by the shaper, and cache pins are not guaranteed on mapped models.

3. Keys are stored by the router, encrypted, through `/v1/keys`, the same as built-in keys today. The
tray does not hold them with DPAPI.

4. There is no session pin for mapped requests. Each request walks the chain from the top, and the
rate-limit bench is what stops retries. A 429 bench usually outlasts the next turn, so the common case
behaves the same. After a 5xx the next request goes back to the user's first choice, which is what they
asked for.
