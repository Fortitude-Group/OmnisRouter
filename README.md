# OmnisRouter

<img src="docs/images/tray-popup.png" align="right" width="268" alt="The OmnisRouter tray popup on Windows: routing through your own provider keys, 214 receipts today, £0.84 of avoidable cache waste and £2.37 recovered by the cache fixes, with the three fixes switched on">

A self-hosted proxy that sends each LLM request to the cheapest model that can actually do it, and
hands you a receipt saying why.

Point Claude Code, Codex, Cursor or your own app at it by changing the base URL. It speaks the
Anthropic Messages, OpenAI Chat Completions and Gemini formats, so a request can come in as one, go
out to a different provider's model, and come back in the format your client sent (streaming, tools,
images, prompt caching and extended thinking included). Apache-2.0, your own API keys, and nothing in
the middle but you.

## Why I built it

My coding agents were sending everything to the most expensive model. Most of those requests don't
need a frontier model. Some really do. Trouble is, a monthly bill can't tell you which, so every
request gets the expensive one, just in case.

OmnisRouter makes that call per request and shows its working:

- **Cheapest capable, not cheapest.** If the router isn't confident about a prompt it escalates to a
  strong model, and the receipt says so.
- **A receipt on every request.** `X-Omnis-*` response headers, a `POST /v1/route` endpoint that shows
  the decision without calling anyone (so it costs nothing), and a content-free NDJSON decision log.
  The formats are in [contracts](./specs/001-omnisrouter/contracts/).
- **It only routes to providers you've given a key.** It won't pick a model it can't call.
- **It refuses rather than quietly dropping things.** If the cheaper model can't honour something the
  request needs (images, a cache pin, thinking-signature continuity, a strict schema), you get an
  explicit error, not a worse answer.
- **Your keys, encrypted at rest** (AES-256-GCM). Prompts only go to the upstream model that was picked.
- **One process and a SQLite file.** Run the binary or `docker compose`. Postgres is optional.

How it decides: an embedding model running in-process (`bge-small-en-v1.5`, ONNX) puts the prompt in
an intent cluster, then a published policy table picks the cheapest model that clears the quality bar
for that cluster. Making the decision needs no external calls. Every receipt carries the
`policy_version`, and the policy rebuilds byte-for-byte from public data, so you can check it rather
than take my word for it.

## Getting started

Run the published image (or grab a self-contained binary from the
[latest release](https://github.com/Fortitude-Group/OmnisRouter/releases/latest), no .NET needed). Set a
bootstrap token on first run so you can authenticate straight away:

```bash
docker run -d -p 8080:8080 \
  -e Omnis__BootstrapToken=my-secret-token \
  -v omnisrouter-data:/data \
  ghcr.io/fortitude-group/omnisrouter:latest

curl http://localhost:8080/health          # {"status":"ok"}
```

Add a key for each provider you want in the pool. The router only routes to providers it has a key for:

```bash
curl -X POST http://localhost:8080/v1/keys \
  -H "Authorization: Bearer my-secret-token" -H "Content-Type: application/json" \
  -d '{"provider":"anthropic","label":"primary","api_key":"sk-ant-..."}'

curl -X POST http://localhost:8080/v1/keys \
  -H "Authorization: Bearer my-secret-token" -H "Content-Type: application/json" \
  -d '{"provider":"openai","label":"primary","api_key":"sk-..."}'
```

Ask it what it would do with a prompt. No upstream call, no cost:

```bash
curl -X POST http://localhost:8080/v1/route \
  -H "Authorization: Bearer my-secret-token" -H "Content-Type: application/json" \
  -d '{"messages":[{"role":"user",
        "content":"Generate a git commit message for a fix to a null-reference crash in the payment retry loop."}]}'
```

The reply is the receipt: the model it picked, how confident it was, what else it weighed, and the
saving against the strongest candidate. This is the real reply with every provider keyed, trimmed to
the useful fields:

```json
{
  "decision": "ROUTED",
  "chosen": { "provider": "anthropic", "model_id": "claude-haiku-5-5" },
  "confidence": 0.21,
  "confidence_floor": 0.2,
  "alternatives": [
    { "model_id": "claude-haiku-5-5", "predicted_quality": 0.87, "est_cost_usd": 0.000258 },
    { "model_id": "gemini-3.8-flash", "predicted_quality": 0.87, "est_cost_usd": 0.001937 },
    { "model_id": "gpt-5.6-terra",    "predicted_quality": 0.90, "est_cost_usd": 0.00619 },
    { "model_id": "claude-opus-5-5",  "predicted_quality": 0.93, "est_cost_usd": 0.010332 }
  ],
  "est_cost_usd": 0.000258,
  "est_cost_delta_vs_big_usd": -0.010074,
  "policy_version": "v6-omnisbench-2026-10-19",
  "pricing_snapshot_date": "2026-10-19"
}
```

So a commit message goes to Haiku 5.5 at about a fortieth of Opus 5.5's price. Look at that 0.87,
though. It's an estimate carried over from Haiku 4.5, not a measurement (see below). What it picks depends on
the prompt and which providers you've keyed. When confidence drops below the floor it doesn't gamble
on a cheap model: the receipt says `"decision": "ESCALATED"` and the request goes to a strong one.

Then point a client at it:

```bash
npx omnisrouter-cli@latest --url http://localhost:8080 --token my-secret-token --client cursor --write
```

To build from source instead:

```bash
docker compose -f deploy/docker-compose.yml up -d --build
# or, with the .NET 10 SDK:
dotnet run --project src/OmnisRouter.Api        # http://localhost:8080
```

The operator guide is [`docs/self-host.md`](./docs/self-host.md), and the full API with the receipt
headers is [`docs/api.md`](./docs/api.md).

## Using other models with Claude Code

Claude Code asks for one of four models: Fable, Opus, Sonnet or Haiku. Slot mapping lets you say which
model actually answers each one. You give a slot an ordered list, the router tries the first and
moves down the list if it's rate-limited or down, and Claude Code never knows the difference.

The easy way is the tray. Choose **Models...**, add a provider (the presets are listed below), then
add models to each slot. In a terminal it's five lines:

```bash
omnisrouter provider add ollama
omnisrouter provider models ollama --refresh
omnisrouter provider add groq --key-env GROQ_API_KEY
omnisrouter map haiku ollama/qwen3-coder:14b groq/openai/gpt-oss-20b
omnisrouter claude
```

The CLI talks to the running router, so it needs the router token. Set
`OMNISROUTER_TOKEN` (and `OMNISROUTER_URL` if the router isn't on `http://127.0.0.1:8787`), or pass
`--token` and `--url` each time.

`--key-env` reads the key from an environment variable, and `--key -` reads one line from stdin. Both
keep it out of your shell history. (`--key <value>` still works but prints a warning.) To add a key
to a provider later, run `omnisrouter provider key groq --key-env GROQ_API_KEY`. `omnisrouter map show`
prints the current slots, `omnisrouter provider test <id>` checks a provider answers, and
`omnisrouter claude` starts Claude Code pointed at the router.

The presets are NVIDIA NIM, Groq, Cerebras, DeepSeek, Kimi (Moonshot), Z.ai (GLM), Mistral, Together AI
and Fireworks AI, plus Ollama and LM Studio for models on your own machine. Anything else that speaks
the OpenAI or Anthropic wire format can be added with `provider add --custom <base-url> --kind openai --id <id>`.

What to expect:

- A slot you haven't mapped works as before. The request goes to the scorer.
- A mapped request gets no session pin. If a model is rate-limited, it's benched for the time the
  provider asked and the next one in the list takes over. If the first model fails before it has
  sent a byte, the fallback is invisible, even on a stream.
- Every mapped receipt says `mapped`, what the request cost, and what it saved against the Claude model
  asked for. Those mapped savings are an estimate against a list price. They're never counted as
  measured savings, here or in the OmnisVigil totals.
- Mapped receipts stay in the local log. They aren't sent to OmnisVigil until you turn on
  `OmnisVigil:EmitMappedReceipts`, which is off by default.
- Mapped spend counts towards your local spend, but OmnisVigil budget caps don't see mapped receipts
  while `EmitMappedReceipts` is off.
- Receipts held back while that setting is off aren't sent later when you turn it on.
- If OmnisVigil gives you an allowed-models list, slot chains are held to it, and providers you added
  yourself need to be listed explicitly. If the organisation list and the project list share no
  model, every model is refused.
- Thinking signatures are tagged with the provider that made them. When a later turn goes to a
  different provider, the foreign thinking block is dropped rather than sent where it would be
  rejected.
- `count_tokens` is an estimate for all Anthropic-format traffic, not the provider's own count.

## Connecting it to OmnisVigil

Why is this so near the top? Because OmnisVigil is how I pay for the router. It's the hosted
dashboard I build on top of the receipts: spend by project, team and model, what the routing saved
you, and budget caps and a kill switch that the router enforces. It only ever gets the receipt
numbers (model, token counts, cost), never a prompt or a reply. Free for one person, paid for a team.

[See a real dashboard first](https://omnisvigil.fortitude-omnis.group/sample/?utm_source=omnisrouter&utm_medium=readme),
then sign up and you get a project key. Then give the router the key and restart it:

```bash
OmnisVigil__Enabled=true
OmnisVigil__Endpoint=https://app.omnisvigil.com
OmnisVigil__ProjectKey=<project-key>
```

On a flat-rate Claude subscription there's no API traffic to route, so use `collect` mode instead
(see [Watching a flat-rate Claude subscription](#watching-a-flat-rate-claude-subscription)):

```bash
omnisrouter collect --url https://app.omnisvigil.com --key <project-key> --all --watch
```

Until it's connected, the router logs one line at startup pointing here. Set
`OmnisVigil__ShowSignupHint=false` and it stops. You don't need OmnisVigil at all, the router works
the same without it.

## Endpoints

| Route | Purpose |
|---|---|
| `POST /v1/chat/completions` · `POST /v1/messages` · `POST /v1beta/models/{model}:{action}` | Routed, in each wire format |
| `POST /v1/route` | The routing decision on its own. No upstream call, no cost |
| `GET /v1/analytics/routing-decisions` | Decision log export (NDJSON, content-free) |
| `GET /v1/models` · `POST/GET/DELETE /v1/keys` | Candidate pool · your provider keys |
| `GET /ui` · `GET /health` · `GET /readyz` | Self-host dashboard · probes |

## What's measured and what isn't

The routing is only as good as the quality numbers behind it, so here's where they come from.

- **Coding and maths are measured.** The [OmnisBench](https://github.com/Fortitude-Group/OmnisBench)
  run of 19 October 2026 put Opus 5.5, Sonnet 5.5, Haiku 5.5, GPT-5.6 Terra and GPT-5.6 Luna through
  50 HumanEval, 50 LiveCodeBench (release_v6) and 50 GSM8K problems each. That's 100 coding answers
  and 50 maths answers per model, every one stored, and `omnisbench verify` re-grades the lot offline
  with no API calls. The whole run cost $6.17.
- **None of that is fresh.** HumanEval and GSM8K are almost certainly in every model's training data.
  LiveCodeBench v6 stops in April 2025, which is before every one of these models' cutoffs, so it's
  recent, not unseen.
- **Small samples, so small gaps mean nothing.** Sonnet 5.5 beat Opus 5.5 at coding, 0.98 to 0.96.
  That's two problems out of a hundred. Treat anything inside about five points as a tie.
- **Everything else is estimated.** SQL, reasoning, writing, Q&A, summarising and translation run on
  estimates, and for the current models those estimates are inherited from the model each one
  replaced (Opus 5.5 from Opus 5, Haiku 5.5 from Haiku 4.5, Terra from GPT-5, Gemini 3.8 Flash from
  2.5 Flash, Luna from GPT-5 nano). Every cell says where it came from in
  [`bench-results-v6.json`](./routing/datasets/bench-results-v6.json). Sonnet 5.5 has nothing to
  inherit, so it's only a candidate for coding and maths.
- **Thin clusters are flagged, but the router doesn't act on the flag yet.** The reasoning cluster
  has five prompts behind it and is marked `low_confidence` in the policy file. What actually makes
  the router escalate is confidence below the floor, or a cluster with no usable candidate. (The
  reasoning cluster only offers Terra and Opus anyway.)
- **I tried measuring general knowledge and threw it away.** In August I built a policy from
  MMLU-Pro and MMLU scores across 18 clusters. The confidence floor is fitted for 8, so on 20 everyday
  prompts it sent 19 to Opus. Mixing 25 or 50 of those questions into the current eight clusters
didn't help either: 6 or 7 escalations out of 20, against 6 without them. So
  widening the measured domains needs graded writing, summarising and translation tasks, and that's
  the next job.

If your workload sits in an estimated cluster, treat the router's choices there as a starting point
and check the receipts.

The routing model comes out of a deterministic offline build, described in
[`routing/BUILD.md`](./routing/BUILD.md): same inputs, byte-identical model. A tagged release has to
pass [`scripts/release-gate.ps1`](./scripts/release-gate.ps1) first (clean build, green tests, a
passing OmnisBench run). Tuning notes are in [`docs/calibration.md`](./docs/calibration.md).

## Watching a flat-rate Claude subscription

You can't proxy a subscription, so the same binary has a `collect` mode. It reads Claude Code's local
transcripts and reports the usage (token counts, no content) to an OmnisVigil dashboard:

```bash
omnisrouter collect --url https://app.omnisvigil.com --key <project-key> --all --watch
```

On Windows there's a tray app instead of a console window. Get `OmnisRouter-<version>-win-x64.msi` from
the [latest release](https://github.com/Fortitude-Group/OmnisRouter/releases/latest). It starts at
login, runs with no window, and its icon shows whether collection is healthy. It can also run the
router as a local proxy on `127.0.0.1`, wire Claude Code, Codex or Cursor to it in one click (and put
them back), and count routed spend alongside the subscription usage without double-counting. More in
[`docs/collect-tray.md`](./docs/collect-tray.md).

OmnisVigil is the paid hosted dashboard I build on top of the receipts (spend by project and team,
budget caps, a kill switch), free for one person. Setup is in
[Connecting it to OmnisVigil](#connecting-it-to-omnisvigil). You don't need it. The router is
Apache-2.0 and stays that way.

## Cache hygiene

Routing lowers the price per token. Cache hygiene cuts how often you pay the cache *write* price on
the same model, with no change to the output.

Prompt caching only gives you the cheap read when the start of the prompt comes back byte-for-byte
identical, and the match runs front to back. One stray carriage return, a moved timestamp or a
reordered tool list near the top, and the whole cached prefix gets thrown away and written again at
the higher price. The router sits in the request path, holds the exact bytes and sees the real cache
result come back, so it can measure that waste in pounds and, where a fix is provably safe, remove the
cause before it costs you. It's Anthropic-first, because the explicit cache breakpoint makes the
prefix exact.

Measuring is on by default and content-free. Every fix that changes the bytes you sent is off until
you turn it on, one at a time, and each one only applies where it can prove the meaning is unchanged
for that request. Otherwise it skips and just reports the miss. Three fixes ship:

- `line_ending`: normalise CRLF and CR to LF in text content
- `trailing_whitespace`: strip trailing spaces and tabs from each line
- `tool_ordering`: sort tool definitions and canonicalise their JSON key order, only where the wire
  format treats tools as an unordered set

Three other causes are measured but not fixed automatically, because there's no way to prove a fix is
safe: a volatile header or an injected timestamp before the cache breakpoint, and file concatenation
in a different order each time. Those are a one-off change at the source. Keep timestamps, branch
names and coverage numbers out of the first few lines of a `CLAUDE.md`, and concatenate files in a
fixed order.

### Turning it on

Cache hygiene lives in the `CacheHygiene` section. Reporting the figures to OmnisVigil is a separate
switch in the `OmnisVigil` section. In `appsettings.json`:

```json
{
  "CacheHygiene": {
    "MeasurementEnabled": true,
    "EnabledFixes": [ "LineEnding", "TrailingWhitespace", "ToolOrdering" ],
    "Billing": "PayAsYouGo"
  },
  "OmnisVigil": {
    "EmitCacheWaste": true
  }
}
```

Or as environment variables (arrays are indexed):

```bash
OmnisVigil__EmitCacheWaste=true
CacheHygiene__EnabledFixes__0=LineEnding
CacheHygiene__EnabledFixes__1=TrailingWhitespace
CacheHygiene__EnabledFixes__2=ToolOrdering
```

- `EnabledFixes` is empty by default, so nothing touches a request until you list it. The names map
  to the `line_ending`, `trailing_whitespace` and `tool_ordering` labels on the receipt.
- `OmnisVigil:EmitCacheWaste` is **off** by default, and it's in the `OmnisVigil` section, not
  `CacheHygiene`. It's gated so an older OmnisVigil can't reject a receipt over a field it doesn't
  know. If the dashboard says "no cache-waste data yet", this is usually why. Waste is only measured on
  routed traffic, so a collect-only setup has nothing to send.
- `Billing` is `PayAsYouGo` by default. Set it to `Subscription` if you're on a flat-rate plan, and
  the figures show as shadow estimates rather than money owed.
- If OmnisVigil serves a cache-fixes policy, that wins over `EnabledFixes` here. With no policy from
  OmnisVigil, the local config applies.
- These are read at startup, so restart the router after changing them.

## Build and test

```bash
dotnet build OmnisRouter.slnx -c Release   # 0 warnings, 0 errors
dotnet test  OmnisRouter.slnx              # all green
```

## Licence

Apache-2.0, see [LICENSE](./LICENSE). Copyright 2026 Fortitude Omnis Group.
