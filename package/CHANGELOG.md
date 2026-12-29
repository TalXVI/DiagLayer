# Changelog

## 0.2.1

- The links to this mod's GitHub page now use its new address.

## 0.2.0

- Both the server and your game need this version for a report to reach the server or include the server's side.
- Fixes an issue where your game could freeze when a damaged chest update arrived from the server or another player.
- Your game no longer sends anything to the server when you spawn, only when you use a chat command.
- The server's side of a report no longer shows the server's folder names or IP addresses.
- Fixes an issue where part of a Windows username with a space in it stayed visible in reports.
- Reports saved on the server are now removed after 30 days even if nobody sends a new one.
- Fixes an issue where one old log file that couldn't be deleted stopped events from being recorded.
- A report is now also saved when you spawn and when you use `/dl_mark`, so a crash right after joining still leaves one to send.
- The server no longer saves its own report for a player it won't send one to.

## 0.1.0

- First release.
