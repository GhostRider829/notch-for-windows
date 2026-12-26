"""Claude Code hook -> notch app status channel.

Every hook pipes its JSON payload on stdin. This writes the latest state per session to
~/.notch/claude-state.json (next to session.json, the checklist), and the
notch watches that file.

States: working (UserPromptSubmit, PreToolUse, PostToolUse), needs_you (Notification:
permission / question / idle while not done), done (Stop). SessionEnd drops the session.

Rules: stdlib only, finish in well under a second, never print to stdout, ALWAYS exit 0.
"""
import hashlib
import json
import os
import sys
import time

# When this hook fired. PreToolUse/PostToolUse run async, so a late "working" write must not
# clobber a "done" or "needs_you" that happened after it.
STARTED = time.time()

STATE_DIR = os.environ.get("NOTCH_DIR") or os.path.join(os.path.expanduser("~"), ".notch")
STATE_FILE = os.path.join(STATE_DIR, "claude-state.json")
LOCK_FILE = STATE_FILE + ".lock"
MAX_AGE_S = 24 * 3600  # Prune sessions nobody touched in a day.
MSG_LEN = 140
MAX_STEPS = 8  # Activity feed: the notch shows the last 5.
EDIT_TOOLS = {"Edit", "MultiEdit", "Write", "NotebookEdit"}
READ_TOOLS = {"Read", "NotebookRead"}
SEARCH_TOOLS = {"Grep", "Glob", "LS"}
RUN_TOOLS = {"Bash", "PowerShell", "BashOutput"}

# Notification types that mean "Claude is blocked on you right now".
NEEDS_YOU_TYPES = {
    "permission_prompt",
    "elicitation_dialog",
    "elicitation_url_dialog",
    "agent_needs_input",
}


def clip(text, n=MSG_LEN):
    text = " ".join(str(text or "").split())
    return text if len(text) <= n else text[: n - 1].rstrip() + "…"


def tool_message(p):
    name = p.get("tool_name") or "tool"
    ti = p.get("tool_input") if isinstance(p.get("tool_input"), dict) else {}
    path = ti.get("file_path") or ti.get("notebook_path")
    detail = (
        ti.get("description")
        or ti.get("command")
        or (os.path.basename(str(path)) if path else None)
        or ti.get("pattern")
        or ti.get("url")
        or ti.get("prompt")
        or ""
    )
    if name.startswith("mcp__"):
        name = name.split("__")[-1]
    return clip(f"{name}: {detail}" if detail else name)


def step_text(p):
    """One specific line for the activity feed: "Read cart.ts", "Edit checkout.ts", "Bash: npm test"."""
    name = p.get("tool_name") or "tool"
    ti = p.get("tool_input") if isinstance(p.get("tool_input"), dict) else {}
    path = ti.get("file_path") or ti.get("notebook_path")
    base = os.path.basename(str(path)) if path else ""
    if name in ("Read", "NotebookRead") and base:
        return clip(f"Read {base}", 80)
    if name in EDIT_TOOLS and base:
        return clip(f"{'Write' if name == 'Write' else 'Edit'} {base}", 80)
    if name in RUN_TOOLS and ti.get("command"):
        return clip(f"{name}: {ti.get('command')}", 80)
    if name == "Grep" and ti.get("pattern"):
        return clip(f"Grep '{ti.get('pattern')}'", 80)
    if name == "Glob" and ti.get("pattern"):
        return clip(f"Find {ti.get('pattern')}", 80)
    if name == "WebFetch" and ti.get("url"):
        return clip(f"Fetch {ti.get('url')}", 80)
    if name == "WebSearch" and ti.get("query"):
        return clip(f"Search '{ti.get('query')}'", 80)
    if name in ("Task", "Agent") and (ti.get("description") or ti.get("prompt")):
        return clip(f"Agent: {ti.get('description') or ti.get('prompt')}", 80)
    if name == "AskUserQuestion":
        return "Asking you a question"
    return clip(tool_message(p), 80)


def category(name):
    if name in READ_TOOLS:
        return "reads"
    if name in SEARCH_TOOLS:
        return "searches"
    if name in EDIT_TOOLS:
        return "edits"
    if name in RUN_TOOLS:
        return "commands"
    return "other"


def input_hash(tool_input):
    """Same recipe as notch-permission.py: lets a waiting approval see that the dialog already ran this call."""
    try:
        blob = json.dumps(tool_input, sort_keys=True, ensure_ascii=False)
    except Exception:
        blob = str(tool_input)
    return hashlib.sha1(blob.encode("utf-8", "replace")).hexdigest()


def ancestors():
    """[(pid, exe)] of this hook's parents, nearest first, so the notch can focus the window running the session."""
    try:
        import ctypes
        from ctypes import wintypes

        class PE(ctypes.Structure):
            _fields_ = [("dwSize", wintypes.DWORD), ("cntUsage", wintypes.DWORD), ("th32ProcessID", wintypes.DWORD),
                        ("th32DefaultHeapID", ctypes.c_size_t), ("th32ModuleID", wintypes.DWORD),
                        ("cntThreads", wintypes.DWORD), ("th32ParentProcessID", wintypes.DWORD),
                        ("pcPriClassBase", ctypes.c_long), ("dwFlags", wintypes.DWORD), ("szExeFile", ctypes.c_wchar * 260)]

        k32 = ctypes.windll.kernel32
        k32.CreateToolhelp32Snapshot.restype = wintypes.HANDLE
        k32.Process32FirstW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PE)]
        k32.Process32NextW.argtypes = [wintypes.HANDLE, ctypes.POINTER(PE)]
        k32.CloseHandle.argtypes = [wintypes.HANDLE]
        snap = k32.CreateToolhelp32Snapshot(0x2, 0)
        if not snap or snap == ctypes.c_void_p(-1).value:
            return []
        procs = {}
        try:
            e = PE()
            e.dwSize = ctypes.sizeof(PE)
            ok = k32.Process32FirstW(snap, ctypes.byref(e))
            while ok:
                procs[e.th32ProcessID] = (e.th32ParentProcessID, e.szExeFile)
                ok = k32.Process32NextW(snap, ctypes.byref(e))
        finally:
            k32.CloseHandle(snap)
        out, pid = [], procs.get(os.getpid(), (0, ""))[0]
        while pid and pid in procs and len(out) < 12 and all(pid != x[0] for x in out):
            ppid, exe = procs[pid]
            out.append((pid, exe))
            pid = ppid
        return out
    except Exception:
        return []


def decide(p, prev):
    """Return (state, message), ('drop', None) to remove the session, or None to leave it alone."""
    ev = p.get("hook_event_name")
    if ev == "UserPromptSubmit":
        return "working", clip(p.get("prompt")) or "Working"
    if ev == "PreToolUse":
        return "working", tool_message(p)
    if ev == "PostToolUse":
        # Covers the gap after you approve a permission: PreToolUse already fired before the prompt.
        if prev and prev.get("state") == "needs_you":
            return "working", tool_message(p)
        return None
    if ev == "Notification":
        ntype = p.get("notification_type") or ""
        msg = clip(p.get("message") or p.get("title")) or "Claude needs you"
        if ntype in NEEDS_YOU_TYPES:
            return "needs_you", msg
        if ntype == "idle_prompt":
            # Idle after a finished turn is just "done"; keep it green instead of re-alerting.
            if prev and prev.get("state") == "done":
                return None
            return "needs_you", msg
        return None
    if ev == "Stop":
        return "done", clip(p.get("last_assistant_message")) or "Done"
    if ev == "SessionEnd":
        return "drop", None
    return None


class Lock:
    """Best-effort cross-process lock so parallel hooks don't drop each other's writes."""

    def __enter__(self):
        self.fh = None
        try:
            import msvcrt

            self.fh = open(LOCK_FILE, "a+b")
            deadline = time.time() + 1.5
            while True:
                try:
                    self.fh.seek(0)
                    msvcrt.locking(self.fh.fileno(), msvcrt.LK_NBLCK, 1)
                    return self
                except OSError:
                    if time.time() > deadline:
                        return self  # Give up on the lock, still write.
                    time.sleep(0.01)
        except Exception:
            return self

    def __exit__(self, *exc):
        try:
            if self.fh:
                import msvcrt

                self.fh.seek(0)
                try:
                    msvcrt.locking(self.fh.fileno(), msvcrt.LK_UNLCK, 1)
                except OSError:
                    pass
                self.fh.close()
        except Exception:
            pass


def load():
    try:
        with open(STATE_FILE, "r", encoding="utf-8") as f:
            data = json.load(f)
        if isinstance(data, dict) and isinstance(data.get("sessions"), dict):
            return data
    except Exception:
        pass
    return {"version": 1, "sessions": {}}


def save(data):
    tmp = f"{STATE_FILE}.{os.getpid()}.tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=1)
    for _ in range(20):  # The notch may be reading it at this exact moment.
        try:
            os.replace(tmp, STATE_FILE)
            return
        except PermissionError:
            time.sleep(0.01)
    try:
        os.remove(tmp)
    except OSError:
        pass


def main():
    raw = sys.stdin.buffer.read()
    if not raw.strip():
        return
    p = json.loads(raw.decode("utf-8", errors="replace"))
    sid = p.get("session_id") or "unknown"
    os.makedirs(STATE_DIR, exist_ok=True)

    with Lock():
        data = load()
        sessions = data["sessions"]
        prev = sessions.get(sid)
        ev = p.get("hook_event_name")
        now = STARTED
        now_ms = int(now * 1000)
        result = decide(p, prev)
        if result is not None and result[0] == "working" and prev and prev.get("state") != "working" \
                and (prev.get("ts") or 0) > now_ms:
            result = None  # Stale async write that lost the race; its step / count is still recorded below.

        if result is not None and result[0] == "drop":
            sessions.pop(sid, None)
        else:
            cur = dict(prev or {})
            turn_start = cur.get("turn_start") or 0
            changed = False
            if ev == "UserPromptSubmit":
                cur.update(turn_start=now_ms, steps=[], counts={}, files=[])
                changed = True
            elif ev in ("PreToolUse", "PostToolUse") and now_ms >= turn_start:
                if ev == "PreToolUse":
                    steps = [x for x in (cur.get("steps") or []) if isinstance(x, dict)]
                    steps.append({"ts": now_ms, "text": step_text(p)})
                    cur["steps"] = sorted(steps, key=lambda x: x.get("ts") or 0)[-MAX_STEPS:]
                else:
                    name = p.get("tool_name") or ""
                    counts = dict(cur.get("counts") or {})
                    counts[category(name)] = counts.get(category(name), 0) + 1
                    cur["counts"] = counts
                    ti = p.get("tool_input") if isinstance(p.get("tool_input"), dict) else {}
                    path = ti.get("file_path") or ti.get("notebook_path")
                    if name in EDIT_TOOLS and path:
                        files = list(cur.get("files") or [])
                        base = os.path.basename(str(path))
                        if base not in files:
                            files.append(base)
                        cur["files"] = files[-10:]
                    cur["last_post"] = {"hash": input_hash(ti), "ts": now_ms}
                changed = True
            if result is not None:
                state, message = result
                cur.update(state=state, message=message, event=ev, ts=now_ms,
                           timestamp=time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(now)))
                changed = True
            if not changed or not cur.get("state"):
                return
            cwd = p.get("cwd") or cur.get("cwd") or ""
            cur["cwd"] = cwd
            cur["name"] = clip(os.path.basename(cwd.rstrip("\\/")) or "Claude", 40)
            if not cur.get("pids"):
                cur["pids"] = [{"pid": pid, "exe": exe} for pid, exe in ancestors()]
            sessions[sid] = cur

        for k in [k for k, v in sessions.items() if now * 1000 - (v.get("ts") or 0) > MAX_AGE_S * 1000]:
            sessions.pop(k, None)
        data["updated"] = int(now * 1000)
        save(data)


if __name__ == "__main__":
    try:
        main()
    except Exception as e:  # Never break Claude. Leave a trace for debugging instead.
        try:
            with open(os.path.join(STATE_DIR, "claude-state.err.log"), "a", encoding="utf-8") as f:
                f.write(f"{time.strftime('%Y-%m-%d %H:%M:%S')} {type(e).__name__}: {e}\n")
        except Exception:
            pass
    sys.exit(0)
