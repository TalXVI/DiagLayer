# DiagLayer

Bugs in a modded Valheim server are hard to track down. By the time someone mentions that items went missing from a chest or terrain looks wrong for them, the logs are usually buried or missing the server's side of what happened. DiagLayer records what's happening on both the clients and the server, so you can pull a full report from chat right when you notice a bug.

## What to expect

- **Read-only.** DiagLayer doesn't change gameplay, items, terrain, or how any other mod works. It only watches and logs.
- **Nothing is sent on its own.** Your game only sends something to the server when you use one of the chat commands below.
- **No other mods needed.** You only need BepInExPack_Valheim. If you have CrossModCompat installed, DiagLayer will also log its chest and crafting events.
- **Windows and Linux.** Supports Windows clients and dedicated servers running either Windows or Linux.

## What it records

- **Chests and inventory.** Chests loading, saving, refreshing, and changing owners, as well as when a player who doesn't own a chest overwrites it with an older copy. It also tracks items moving in and out of your inventory so you can tell if something actually disappeared.
- **World probe.** When you run a report, DiagLayer takes a snapshot of the area around you on both your client and the server. That covers terrain edits, which mods are patching terrain, nearby wards and base areas, creatures, and synced objects.
- **Mod errors.** Errors from all of your installed mods (without duplicates), along with the events that happened right before them.
- **Crash recovery.** If your game crashes before you can run a report, you can log back into the same world and still send the last one DiagLayer saved. It saves one when you spawn, when you use `/dl_mark`, and every five minutes, so the last few minutes before the crash can be missing. If you only got disconnected, just rejoin and run `/dl_report` like normal, everything from before is still in it.

## Install

Use either method:

- **Mod manager (Gale recommended):** install DiagLayer like any other mod, and let it install the dependencies for you.
- **Manual:** install BepInExPack_Valheim. After that, just extract the archive so that the dll is located at `BepInEx/plugins/DiagLayer/DiagLayer.dll`.

Install it on the server too if you want reports to include the server's side. Once installed, just restart your game/server.

## Collect a report

1. When you notice a bug, type `/dl_mark` followed by a short note, for example `/dl_mark chest showed old items`. This saves the recent events and item movement from around that moment.
2. Type `/dl_report` to save a full report and copy it to your clipboard. If the server allows it (see `Server report access` below), the report will also include the server's side.
3. If your game crashes before you can run `/dl_report`, log back into the same world and type `/dl_report last` to send the server the report from your previous session.

## Settings

The settings for this mod are under `[Diagnostics]` in `BepInEx/config/DiagLayer.cfg`. Restart your game/server after changing any of them.

| Setting | Default | Set it on | What it does |
| ------- | ------- | --------- | ------------ |
| `Enabled` | `true` | Client, server | Turns event recording and the chat commands on or off. If this is off, the other settings do nothing. |
| `Directory` | empty | Client, server | Where reports and logs are saved. If left empty, it uses `BepInEx/DiagLayer`. Otherwise, set an absolute path. |
| `Server report access` | `Admins` | Server | Who gets the server's side of the report when they run `/dl_report`: `Nobody`, `Admins` (players in `adminlist.txt`), or `Everyone`. |
| `Send reports to server` | `true` | Client | If this is on, `/dl_mark` and `/dl_report` also send your report to the server. Turn this off to keep reports on your own computer. |
| `Accept player reports` | `true` | Server | If this is on, the server saves the reports players send. Turn this off to refuse them. |

## What a report shares

A report includes your character name, Steam or platform ID, installed mod list, recent game events, world probe, and mod errors. Before anything is sent to the server, DiagLayer replaces your username in folder paths with `<user>` and IP addresses with `<address>`. The server does the same to its side of the report before you get it.

When you join, a server with DiagLayer tells your game its version and whether it takes reports. A server that also has CrossModCompat sends that mod's list of fixes in place of the version. Your game doesn't answer.

The server saves reports in the `submissions` folder inside `Directory` (by default `BepInEx/DiagLayer/submissions/`), along with an `index.tsv` list. The server checks this folder once a day while DiagLayer is on. Reports are removed after 30 days, or sooner if one player has more than 20 reports, the folder has more than 200, or it goes over 100 MiB.

## Report a problem

To report a bug in DiagLayer, open an issue at <https://github.com/Txlents/DiagLayer/issues>.
