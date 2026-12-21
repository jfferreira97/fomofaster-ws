# fomofaster-ws: notes for a session

The GROUPCHAT alert bot: live Telegram alerts, and a website, for trades and callouts of followed FOMO and pump.fun traders. README.md has the architecture and the setup.
This repository is public. Nothing about the machine it runs on, accounts, handles, keys or data belongs in it. If `CLAUDE.local.md` exists, read it first: it says where the private notes are.

## Parts
- `telegram-bot/TelegramBot/`: ASP.NET (net8) backend, SQLite. The bot, the alerts, `/manage`, `/feed`, `/dashboard`.
- `fomo-ws-sidecar/`, `pump-ws-sidecar/`: Node + Playwright, one Chrome each, reading the two sites and posting events to the backend. The candle service lives in `pump-ws-sidecar/src/candle-proxy.ts`.
- `xmajor-sidecar/`: big X accounts touching an existing coin ("X Major Interaction").
- `website/`: the public pages.

## What other projects read from here
Local tools read these endpoints, which answer only the machine itself and its private network. Treat them as contracts: add fields freely, do not rename or remove one without changing the readers too.
- `api/internal/export/locks`, `/xmajor` (history, `afterId` and `limit`) and `/stream` (server-sent events). A lock is sent early with `final: false`, and again once saved.
- `api/internal/alerts` and `api/internal/xmajor/wins`: past alerts and how they did.
Trading logic does not belong here: this project exports signals, others act on them.

## Rules
- `api/internal/*`, `api/dashboard/*` and the other admin routes stay on the machine: never make one reachable from the internet.
- Build with `dotnet build --no-restore -p:UseSharedCompilation=false` while the bot is stopped. A restart drops the messages still in the send queue, so let it drain first.
- Do not change the sidecars' Chrome launch flags: logins and bot checks depend on them.
- Trades come from the FOMO and pump.fun feeds, not from reading the chain.
- In anything users see: no latency numbers, no names of other trading tools.
- Commits: one lowercase, plain title that starts with a verb, nothing else.
