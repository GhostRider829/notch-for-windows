# Notch plugin

Connects Claude Code to [Notch for Windows](https://github.com/GhostRider829/notch-for-windows), a small desktop app. It needs the app running and Python 3 on PATH as `python`.

- Sends each session's state (working, needs you, done) and recent steps to files in `~/.notch`.
- Shows permission requests and questions in the notch, where you can approve, reject or answer. The normal dialog still works, and whichever you use first counts.
- Writes your plan usage to `~/.notch/usage.json`.
- Asks Claude to keep a short checklist of the current work, only when the notch is running.

Nothing is sent over the network. If the notch is closed, permission requests go straight to the normal dialog.
