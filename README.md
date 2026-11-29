# Island

A Dynamic Island for Windows. It lives at the top of your screen, as a notch or a floating pill, and shows what's going on: music, timers, calls, notifications, Claude Code / Codex status, battery, weather, and more. Hover it to open a full panel.

## Install

1. Open **[Releases](../../releases/latest)** and download **Island-win-x64.zip**.
2. Unzip it into a folder you'll keep, for example `D:\Apps\Island`.
3. Run **Island.exe**.
   - If Windows says *"Windows protected your PC"*, click **More info**, then **Run anyway**. Island isn't signed by a publisher, so Windows shows this once.
   - If it asks for the **.NET Desktop Runtime**, click the link it shows and install it (free, from Microsoft). You only need to do this once.
4. To start Island with Windows, right-click its tray icon (by the clock) and tick **Start with Windows**.

**Updates are automatic.** Island checks this page every few hours, downloads new versions in the background, and asks to restart. Your settings and data are never touched.

## What it does

- **Closed notch:** date or weather, the time, and battery, or whatever is happening now (song, timer, call, AI agent working)
- **Music:** controls, album art, live lyrics
- **Notifications:** Windows notifications pop out of the notch; click one to open its app
- **AI agents:** shows when Claude Code or Codex is working, done, or waiting for you
- **Widgets, calendar, reminders, focus timer, to-dos, clipboard history, file shelf, app launcher**
- **Controls:** volume, brightness, Wi-Fi, Bluetooth, mic mute (Ctrl+Alt+M)
- **Phone link:** send files and text from your phone over Wi-Fi with a QR code
- **Looks:** notch or floating island; black, liquid glass, frosted glass, or album colour; three sizes

## Privacy

Everything stays on your PC. Settings and data are saved next to Island.exe. The only things Island fetches from the internet are the ones you switch on (weather, lyrics, calendar link) and the update check, which asks GitHub for the latest version number.

## Requirements

Windows 10 (version 2004 or newer) or Windows 11, 64-bit.

## Building from source

Install the .NET 10 SDK, then run:

```
cd Island
dotnet build -c Release
```
