# DiagLayer

Tracking down bugs in a modded Valheim server is a pain. Someone loses items out of a chest, terrain looks wrong for one player and fine for another, or a mod throws an error mid-session, and by the time anyone mentions it the logs are buried or missing the server's side of what happened. DiagLayer records what's going on behind the scenes on both clients and the server so you can pull a full report from chat right when something goes wrong.

It is read-only and does not change anything about how the game plays.

## What to expect

- **Read-only.** DiagLayer does not change gameplay, items, terrain, or how any other mod works. It only watches and logs.
- **Nothing is sent on its own.** Your client never uploads anything in the background. A report is only sent to the server when you type one of the chat commands below.
- **Works with or without other mods.** You only need BepInExPack_Valheim. If you also have DeepNorthCompat installed, DiagLayer will log its chest-sync and crafting events too, otherwise it just skips them.
- **Windows and Linux.** Supports Windows clients and dedicated servers running either Windows or Linux.

## What it records

- **Chests and inventory.** Keeps track of chests loading, saving, refreshing, and changing owners, as well as when a player who doesn't own a chest overwrites it with an older copy. It also tracks items moving in and out of your own inventory so you can tell if something actually vanished or bounced back.
- **World probe.** When you run a report, DiagLayer takes a snapshot of the area around where you're standing on both your client and the server. That covers stored terrain edits, which mods are patching terrain, nearby wards and base areas, creatures, and synced objects.
- **Mod errors.** Catches errors and exceptions from all of your installed mods (without spamming duplicates) alongside the events that happened right before them.
- **Crash recovery.** Keeps a recent copy of your current session saved on disk. If your game crashes or you disconnect before you can run a report, you can log back into the same world and send the report from before the crash.

## Install

Use either method:

- **Mod manager (Gale recommended):** install DiagLayer like any other mod, and let it install the dependencies for you.
- **Manual:** install BepInExPack_Valheim. After that, just extract the archive so that the dll is located at `BepInEx/plugins/DiagLayer/DiagLayer.dll`.

Install it on both the server and the clients if you want `/dl_report` to grab the server's side of the report too. Once it's installed, just restart your game/server.

## How to collect a report

Nothing gets sent to a server unless you run one of these commands in chat:

1. When you notice a bug, type `/dl_mark` followed by a short note about what happened, for example `/dl_mark chest showed old items`. DiagLayer saves a snapshot of recent events and item movement around that moment.
2. Type `/dl_report` to save a full report to disk and copy it to your clipboard. If the server allows it (see `Server report access` below), the report will also include the server's matching world probe and event summary.
3. If your game crashes or closes before you get a chance to run `/dl_report`, log back into the same server and world and type `/dl_report last` to send the report from the previous session.

## Settings

The settings for this mod are in `BepInEx/config/DiagLayer.cfg`. Restart your game/server after changing any of them.

| Setting | Default | Set it on | What it does |
| ------- | ------- | --------- | ------------ |
| `Enabled` | `true` | Client, server | Turns event recording and chat commands on or off. If this is off, none of the other settings do anything. |
| `Directory` | empty | Client, server | Where DiagLayer saves logs and reports. If left empty, it uses `BepInEx/DiagLayer`. Otherwise set an absolute path. |
| `Server report access` | `Admins` | Server | Decides who gets the server's half of the report when they run `/dl_report`: `Nobody`, `Admins` (players listed in `adminlist.txt`), or `Everyone`. |
| `Send reports to server` | `true` | Client | If this is on, running `/dl_mark`, `/dl_report`, or `/dl_report last` also uploads your report to the server (as long as the server is accepting reports). Turn this off if you only want reports saved on your own machine. |
| `Accept player reports` | `true` | Server | If this is on, the server saves reports uploaded by players into `submissions/`. Turn this off to refuse uploads. |

## What a report shares

When `Send reports to server` is on and the server is accepting reports, running `/dl_mark`, `/dl_report`, or `/dl_report last` sends a copy of your report to the server owner.

A report includes your character name, Steam or platform ID, installed mod list, recent game events, world probe, and mod errors. Before anything is uploaded, DiagLayer replaces your Windows/Linux username in folder paths with `<user>` and replaces IP addresses with `<address>`.

On the server, uploaded reports are saved in `<Directory>/submissions/` (by default `BepInEx/DiagLayer/submissions/`) with an `index.tsv` list. Old reports are cleaned up after 30 days, or sooner if one player has more than 20 reports, the folder has more than 200 reports, or it goes over 100 MiB.

## Report a problem

To report a bug in DiagLayer, open an issue at <https://github.com/TalXVI/DiagLayer/issues>.
