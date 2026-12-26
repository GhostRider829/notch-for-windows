"""SessionStart hook: asks Claude to keep the notch's checklist current. Says nothing when the notch is not running."""
import json
import os
import sys
import time

DIR = os.environ.get("NOTCH_DIR") or os.path.join(os.path.expanduser("~"), ".notch")
TEXT = (
    "The user runs Notch, a desktop app that shows {path} as a live checklist of the current work. "
    "For any request that takes 3 or more steps, before starting write that file as plain JSON: "
    '{{"title": "<under 30 characters>", "tasks": [{{"text": "<verb first, under 60 characters>", "done": false}}]}} '
    "with 3 to 8 steps. Set done to true on each step as you finish it. "
    "If the file holds open steps written today for a different task, ask before replacing it; otherwise overwrite it. "
    "Do not touch it for quick questions. If writing it is denied, carry on without it."
)

try:
    if time.time() - os.path.getmtime(os.path.join(DIR, "notch.alive")) < 8:
        text = TEXT.format(path=os.path.join(DIR, "session.json"))
        sys.stdout.write(json.dumps({"hookSpecificOutput": {"hookEventName": "SessionStart", "additionalContext": text}}))
except OSError:
    pass  # The notch is not running.
sys.exit(0)
