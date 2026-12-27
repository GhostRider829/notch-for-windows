# Notch for Windows

A MacBook-style notch at the top of your Windows screen. It shows your music, a focus timer, your next calendar event and what [Claude Code](https://code.claude.com/docs) is doing, and lets you approve or reject what Claude asks without switching windows.

![The Now tab: music, timer, next event and a live checklist](docs/now.png)

![Approving a command from the notch](docs/approval.png)

Free, MIT licensed, no telemetry, no account. Made by Eddie Acosta. It pairs well with [My HQ](https://github.com/GhostRider829/my-hq), but does not need it. Also mine: [Tapglass](https://github.com/GhostRider829/tapglass), your iPhone in a window on Windows (beta).

## What it does

| Tab | Shows |
|---|---|
| **Now** | The song that is playing with controls (anything Windows media controls can see), a 25/5/15 Pomodoro timer, your next calendar event, and a checklist Claude keeps current while it works. |
| **Claude** | Each Claude Code session: working, needs you, or done, with its last steps. Your 5-hour and weekly plan usage. |
| **Tools** | A volume slider per app, a shelf to drop files on (with image and video conversion), and keep-awake while Claude works. |

When Claude asks for permission or has a question, the notch opens by itself with the buttons. Keys while something is waiting: `Ctrl+Alt+Y` approve, `Ctrl+Alt+N` reject, `Ctrl+Alt+T` answer in the editor instead, `Ctrl+Alt+1` to `4` pick an option. `Ctrl+Alt+G` jumps to the session's window at any time.

Hover to open it. The small arrow hides it. Right-click for **Start with Windows** and **Quit**.

## Install

Windows 10 (version 2004 or later) or Windows 11.

1. Download the zip from [the latest release](https://github.com/GhostRider829/notch-for-windows/releases/latest): `x64` for most computers, `arm64` for Snapdragon ones.
2. Unzip it somewhere it can stay and run `Notch.exe`. Windows may say "Windows protected your PC" because the app is not signed: press **More info**, then **Run anyway**. If you would rather not trust a file, build it yourself (below).

Music, the timer and the tools work right away.

### Connect Claude Code

You need [Python 3](https://www.python.org/downloads/) with **Add python.exe to PATH** ticked during its setup (check: `python --version`). Then, inside Claude Code:

```
/plugin marketplace add GhostRider829/notch-for-windows
/plugin install notch@notch-for-windows
```

Start a new Claude Code session with the notch open. To disconnect it, uninstall the plugin. If the notch is closed, Claude Code behaves as usual.

The checklist is a file Claude writes at `~/.notch/session.json`. If Claude keeps asking to write it, add these to `permissions.allow` in `~/.claude/settings.json`:

```json
"Edit(~/.notch/session.json)",
"Write(~/.notch/session.json)"
```

### Optional extras

- **Calendar:** in Google Calendar open your calendar's settings, copy **Secret address in iCal format**, and save it as a Windows user environment variable named `NOTCH_ICS_URL`. Any iCal link works. Treat that link like a password.
- **Converting files on the shelf:** `winget install Gyan.FFmpeg`.
- **Dictation** (hold `Ctrl+Alt+D`, talk, let go and it types): runs on your computer with [whisper.cpp](https://github.com/ggml-org/whisper.cpp). Put `whisper-cli.exe` and its DLLs in `%LOCALAPPDATA%\whisper.cpp\Release`, put [`ggml-base.en.bin`](https://huggingface.co/ggerganov/whisper.cpp/tree/main) in `%LOCALAPPDATA%\whisper.cpp`, then restart the notch. English only. Without these files it stays off and no keyboard hook is installed.

## What to know before you trust it

- **Approve means approve.** The button gives Claude Code the same yes as its own dialog. Long commands are cut off in the notch, so use **In editor** when you need to read all of it.
- **Any program running as you could answer for you,** because the notch and Claude Code talk through files in `~/.notch`. A program with that access can already change your files directly.
- **`~/.notch` holds recent activity in plain text:** the start of your last prompt, recent commands and file names, for sessions from the last day. It stays on your computer.
- **Network:** the only thing the app contacts is the calendar link, if you set one.
- **Staying awake with the lid closed is off by default.** Turned on, it changes your Windows lid setting while Claude is working and puts it back afterwards, also after a crash (on the next start). It will not do it under 20% battery. Do not put a working laptop in a bag.
- You will see two `Notch.exe` processes. The second one restarts the first if it crashes.

## Build it yourself

With the [.NET 10 SDK](https://dotnet.microsoft.com/download):

```
dotnet build -c Release
```

Tests run without opening a window: `./qa.sh <path to Notch.exe>` in Git Bash runs all of them.

Set `NOTCH_DIR` to use a different folder than `~/.notch`.

## Uninstall

Turn off **Start with Windows**, quit, delete the folder and `~/.notch`, and remove the plugin from Claude Code.

Not affiliated with Anthropic, Apple or Microsoft.

## Made by

[Eddie Acosta](https://github.com/GhostRider829) and [Sergio](https://github.com/sergiomurtinhod-ai).
