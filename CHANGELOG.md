# Changelog

All notable changes to OmnisRouter are recorded here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.4.2] - 2026-12-18

### Changed

- Mapped receipts now go to OmnisVigil by default. OmnisVigil accepts them, so
  `OmnisVigil:EmitMappedReceipts` is on unless you set it to false. Mapped receipts from before the
  update were passed over while it was off and aren't sent now.

## [1.4.1] - 2026-12-15

### Fixed

- The container image builds again. 1.4.0's image failed to build because two projects the router
  now depends on weren't copied in before the package restore, so no 1.4.0 image was published.

## [1.4.0] - 2026-12-15

### Added

- Model slot mapping for Claude Code. Send Fable, Opus, Sonnet or Haiku to any model you choose, as an
  ordered list per slot. A rate-limited or failing model is benched and the next one answers, and a
  stream that fails before its first byte falls back without the client noticing.
- Provider presets for NVIDIA NIM, Groq, Cerebras, DeepSeek, Kimi, Z.ai, Mistral, Together AI and
  Fireworks AI, plus Ollama and LM Studio for local models. Custom OpenAI-compatible and
  Anthropic-compatible endpoints can be added too.
- A Models window in the tray, and `omnisrouter provider`, `omnisrouter map` and `omnisrouter claude`
  on the command line. Keys go in with `--key-env <VAR>` or `--key -`. `--key <value>` still works
  but warns, because it lands in shell history.
- Thinking signatures are tagged with the provider that produced them, and a foreign thinking block
  is removed when a later turn goes elsewhere.
- Mapped receipts say `mapped` with their cost and an estimated saving against the Claude model
  asked for. The saving is kept apart from measured savings. They stay in the local log until
  `OmnisVigil:EmitMappedReceipts` is turned on (off by default).
- When OmnisVigil sends an allowed-models list, slot chains are held to it. If the organisation and
  project lists share no model, every model is refused.
- `/v1/messages/count_tokens` now answers for all Anthropic-format traffic, as a local estimate.

### Changed

- A request for a slot you haven't mapped still goes to the scorer, as before.
- An OmnisVigil allowed-models list now always holds. If none of the models it names can be
  reached, the request is refused with `no_routable_models`. It used to fall back to the strong
  default, which the list might not name.

## [0.2.0] - unreleased

### Added

- Local router proxy in the Windows tray. A second toggle, independent of the usage collector, runs
  OmnisRouter itself on `127.0.0.1` and supervises it as a hidden background process, so you route
  through your own provider keys with no Docker and no console. The icon shows when routing is live,
  and the first enable confirms what per-token BYOK billing means.
- Provider keys window to add Anthropic, OpenAI, Gemini or OpenRouter keys straight into the router's
  encrypted store. A stored key is never shown back.
- "Connect an app" to wire Claude Code, Codex or Cursor to the local router in one click, with an
  exact revert that restores each tool's previous settings from state captured at connect time.
  Claude Code and Codex are written to disk with a backup first; Cursor shows the values to paste.
- Routed spend reported to OmnisVigil when a project key is set, carrying the saving against the
  frontier model. A tool connected to the proxy is dropped from the collector at the same time, so
  the same spend is never counted twice.
- A configurable local port (default `8787`). Changing it restarts the router and re-points every
  connected app to the new address.
