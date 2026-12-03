# GRDN Connect

Derail Valley mod that links your game to the GRDN Operations Discord bot: the live train board, `/jobs`, `/complete`, crew voice channels, and radio channel switching.

## Install

- Install with Unity Mod Manager. It needs Multiplayer and CommsRadioAPI; without CommsRadioAPI the mod won't load.
- Everyone in a multiplayer session installs it, on the same release.
- The host runs a Cloudflare tunnel to the mod's local port. See [docs/host-connection.md](docs/host-connection.md) and [docs/cloudflare-access.md](docs/cloudflare-access.md).

On the GRDN bot there's nothing else to set: the bot sends the mod its address, token and radio channels at `/session start`.

## Comms radio

Connect adds two modes to the comms radio.

- **GRDN RADIO** switches your Discord voice channel. Up and Down browse the crew channels, the action button picks one, and the bot moves you there. You have to be linked and already in a voice channel.
- **GRDN CREW** registers you to a loco. Point the radio at the loco from outside, the way the switch changer works, and press the action button. The bot updates your train number and loco type, your nickname and the train board. Run `/setcrew` in Discord once first. If the screen shows the wrong loco, press Up or Down to rescan.

## Settings

In UMM's settings for GRDN Connect. All of them apply straight away.

| Setting | Default | What it does |
|---|---|---|
| Network Port | 7230 | The local port your tunnel connects to. Change it only if 7230 is taken, then point the tunnel at the new port. |
| Live Train Board | on | Sends which jobs each loco is working, for the train board. Off: the board lists locos with no jobs, and crews use `/assign`. |
| Relaxed Job Completion | on | If `/complete` fails because the cars aren't on the job's exact track, the mod moves them onto it and tries again. Meant for cars already at the destination station. |
| Realistic Radio | off | You have to be in a loco to switch Discord voice channel with the radio. |
| Verbose Logging | off | Extra per-job and per-request log lines. Leave it off during ops. Errors and warnings always log. |

**Sync mods to bot (beta):** host only, during an op. Sends your installed mods to the bot's Auto Sync list. The bot has to have the beta switched on. You rarely need the button: while Auto Sync is the bot's active preset, the bot asks for the list itself at Start Op and every 10 minutes, and nothing is sent while your mods are unchanged. Press it if the bot's list comes up empty.

## connect.cfg

`Mods/GRDNConnect/connect.cfg`, created on first load. On the GRDN bot you can ignore it. It's for running your own bot, or a fallback before the bot's first push.

```ini
# lines starting with # or ; are comments
bot_url = https://your-bot.example.com
bot_secret = your-token
channel = Main Line | 123456789012345678
channel = Yard | 234567890123456789
```

- `bot_url`: your bot's address. It has to be https, or a local address for a bot on the same PC; anything else is ignored and logged. The mod only accepts session settings from this address or the GRDN bot.
- `bot_secret`: a fallback token, used only until the bot's first push.
- `channel`: one line per radio channel, display name then Discord voice channel ID. The bot's pushed list replaces these.

After editing, run `connect.reload` in the in-game console, or restart.

## Console commands

- `connect.reload`: re-read `connect.cfg`.
- `connect.lag`: one-off performance report in the log. `connect.lag watch` toggles a line every 10 seconds.

## Versions

See [VERSIONING.md](VERSIONING.md). Releases come from git tags; the release build stamps the version.
