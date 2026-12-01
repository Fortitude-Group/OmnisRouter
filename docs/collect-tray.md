# The collect tray (Windows)

`omnisrouter collect --watch` reads Claude Code's local transcripts and reports your subscription
usage to your OmnisVigil dashboard. On Windows you don't have to run it as a console command and
leave the window open. Install the tray instead: it runs quietly in the background from login and
shows a small icon that tells you, at a glance, whether collection is healthy.

The command line still works everywhere (Linux, CI, or if you just prefer it). The tray is the same
engine with a Windows face.

## Install

```powershell
winget install OmnisRouter
```

Or download `OmnisRouter-<version>-win-x64.msi` from the
[latest release](https://github.com/Fortitude-Group/OmnisRouter/releases/latest) and run it. The
installer is per-user, so it never asks for administrator rights, and it lands in "Installed apps"
like any other program.

The first time it runs it asks for two things: your OmnisVigil dashboard URL (already filled in with
`https://app.omnisvigil.com`) and your project key. The "Get a key from OmnisVigil" button opens the
dashboard's Connect page, where you can generate one. Paste it, save, and that's it. The key is
encrypted with your Windows account and stored in `%APPDATA%\OmnisRouter\collect.json`. It never sits
on a command line and never leaves your machine except as the Bearer token on the receipts it posts.

From then on it starts on its own every time you log in.

## The tray icon

- **Green** means it's watching and the last post went through.
- **Grey** means you've paused it.
- **Amber** means the last post failed and it's retrying. Collection isn't lost, it catches up.

Hover for the last-post time and today's count. Left-click for a small panel with the same plus any
error, and a link straight to the dashboard where the real spend and savings numbers live. Right-click
for the menu: pause and resume, open the dashboard, open or clear the logs, settings, check for
updates, and quit. If you only use the local router and haven't connected OmnisVigil, there's nothing
being collected, so the collection lines and "Pause" don't show.

The tray shows liveness only, on purpose. The full analytics belong in the dashboard, which already
does them well, so there's no second copy to drift out of step. The one exception is the cache-hygiene
headline below.

## Cache hygiene in the popup

The left-click panel shows a short cache-hygiene summary so you see what prompt caching is costing
without opening the dashboard. Every figure says what it is, the period it covers, and the basis behind
the pounds.

- **When the tray is running the router**, it shows the avoidable cache waste and the amount recovered
  by fixes for today, in GBP, with the pricing snapshot and FX date behind the numbers and whether they
  are a real bill or a subscription shadow figure. Below that are per-class toggles for the byte-mutating
  fixes (line endings, trailing spaces, tool order). Turn one on and recovery starts on the next
  matching request, no config edit or restart. If an OmnisVigil policy sets the fixes, the toggles show
  the policy's state and say it is in control.
- **When you are only watching a subscription** (collect mode, no router), it shows the shadow cost of
  the cache re-writes it has observed today, in USD, labelled an estimate and never a bill. Collect mode
  reads token counts only, never your prompts, so it cannot say *why* a prefix missed or split avoidable
  from unavoidable churn. It is a rough "your caching is costing this" signal, not the cause-classified
  breakdown the router gives.
- Before anything is measured it reads "nothing measured yet"; with measurement turned off it says so;
  if the router is stopped it reads "not measuring". It never blocks the panel or shows a stale number.

Nothing content-bearing is ever shown or sent: the panel renders scalars and labels only.

### Making the choices stick

The popup toggles are for the running session. To make them durable, open **Router settings** (right-click
the tray). Its cache-hygiene section persists three choices and applies them every time the router
starts: which fixes are on, whether to report cache-waste to OmnisVigil, and the billing model
(pay-as-you-go or subscription, which decides whether the pounds are a bill or a shadow estimate).
Saving restarts the router. If an OmnisVigil policy governs the fixes, the settings window shows them as
managed by OmnisVigil and does not let a local edit override the policy. Reporting to OmnisVigil only
takes effect once a workspace is connected.

## Local router proxy

The tray does a second job, off by default and separate from the collector. Turn on "Local router
proxy" from the menu and it runs OmnisRouter itself, a small server on `127.0.0.1:8787`, and lets you
point your coding tools at it. Your requests then go through your own provider API keys (Anthropic,
OpenAI, Gemini or OpenRouter), billed per token by the provider, with the router's cap and
kill-switch applied on your machine. No Docker, no console.

The two toggles are independent. Report a flat-rate subscription with the collector, route through
the proxy, do both, or neither. Each is remembered across restarts. When routing is on the tray icon
changes, so you can tell at a glance that traffic is going through the router, and the first time you
turn it on it explains what per-token BYOK billing means and asks you to confirm. It's a different
model from a flat-rate plan and worth a deliberate yes.

### Provider keys

"Provider keys…" opens a window to paste a key for each provider you want to use. Keys go straight
into the router's encrypted store and are never shown back afterwards. The actions stay disabled
until the router is up.

### Connect an app

"Connect an app…" wires a coding tool to the local router in one click, and reverts it cleanly. The
tray records the tool's current settings before it changes anything, so Revert restores them exactly.

- **Claude Code** gets `ANTHROPIC_BASE_URL` and `ANTHROPIC_AUTH_TOKEN` merged into
  `~/.claude/settings.json`. Everything else in the file is left alone, and a timestamped backup is
  written first.
- **Codex** gets a small managed block in `~/.codex/config.toml` plus the `OMNISROUTER_API_KEY`
  environment variable. Connect again and it replaces that block in place rather than stacking a
  second one.
- **Cursor** has no config file that's safe to script, so the tray shows the base URL and key to
  paste into Cursor Settings, Models, with copy buttons.

Turn the proxy off while apps are still connected and the tray warns you, then offers to revert them,
so nothing is left pointing at a router that has stopped listening.

### Routed spend on the dashboard

With the proxy on and an OmnisVigil project key set, the router reports its own usage to the
dashboard, carrying the saving against the frontier model. A tool connected to the proxy is dropped
from the collector at the same moment, so the same spend never lands twice. Route without a key and
the tray offers to capture one first. Skip that and the router still runs, and reports nothing.

### The port

The router listens on `127.0.0.1:8787` by default. "Router settings…" changes the port if 8787
clashes with something else. A change restarts the router and re-points every connected app to the
new address.

## Updates

A minute after it starts, and once a day after that, the tray asks GitHub for the latest release. That's
one anonymous request to the public releases API, and nothing about you or your traffic goes with it.
When there's a newer version you get a notification, a line at the top of the popup and an
"Update to x.y.z…" item in the menu. "Check for updates…" in the menu asks straight away.

Say yes and it downloads the new MSI, checks it against the SHA-256 that GitHub publishes for the file
(a mismatch gets deleted, never run), and starts the installer. The installer closes the tray and the
router, upgrades in place, then offers to start it again. Settings, keys and connected apps are left
alone. Cancel the installer and you're still on the version you had.

That only works for the copy the MSI (or winget) installed. A zip or a local build just gets pointed
at the release page.

## Where things live

| What | Where |
|---|---|
| Collector config (URL + encrypted key) | `%APPDATA%\OmnisRouter\collect.json` |
| Router settings (port, encrypted token, connected apps) | `%APPDATA%\OmnisRouter\router.json` |
| Router data (database, keys, embedder) | `%APPDATA%\OmnisRouter\router\` |
| Logs (rolling, size-capped) | `%LOCALAPPDATA%\OmnisRouter\logs\` |
| Auto-start | a per-user "at log on" Scheduled Task, `OmnisRouter Collect`, with restart-on-failure |

## Uninstall

Remove it from "Installed apps" (or `winget uninstall OmnisRouter`). That takes the program, its
Start-Menu entry, and the login task with it. Your config is left in place in case you reinstall.

## A note on the SmartScreen warning

Until the installer is signed with a certificate, Windows SmartScreen will warn that the publisher is
unknown. Choose "More info" then "Run anyway". Signing is on the list.
