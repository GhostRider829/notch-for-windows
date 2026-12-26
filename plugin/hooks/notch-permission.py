"""Claude Code PermissionRequest hook -> notch approve / reject buttons (software macropad).

Flow
  1. Claude Code is about to ask for permission (a tool call, an AskUserQuestion, an ExitPlanMode plan).
  2. If the notch app is alive (heartbeat file fresh), write ~/.notch/pending/<id>.json describing it.
  3. Wait for ~/.notch/responses/<id>.json from the notch's buttons / hotkeys, up to WAIT_S.
  4. Print the documented PermissionRequest decision JSON:
       allow  -> {"hookSpecificOutput": {"hookEventName": "PermissionRequest", "decision": {"behavior": "allow"}}}
                 (AskUserQuestion: plus updatedInput = original input + "answers")
       deny   -> {"hookSpecificOutput": {"hookEventName": "PermissionRequest",
                   "decision": {"behavior": "deny", "message": "...", "interrupt": true}}}
       pass / timeout / notch gone / answered elsewhere -> no output, exit 0, so the normal dialog decides.

The editor / terminal dialog stays usable while this waits; whoever answers first wins. When the dialog wins,
the next hook write for the session (PostToolUse of this exact call, Stop, UserPromptSubmit, SessionEnd) shows up
in ~/.notch/claude-state.json and this script gives up and cleans its pending file.

Rules: stdlib only, never a traceback, ALWAYS exit 0.
Test overrides: NOTCH_DIR (state folder), NOTCH_WAIT_S (seconds to wait).
"""
import hashlib
import json
import os
import sys
import time

STARTED = time.time()
NOTCH_DIR = os.environ.get("NOTCH_DIR") or os.path.join(os.path.expanduser("~"), ".notch")
PENDING_DIR = os.path.join(NOTCH_DIR, "pending")
RESPONSE_DIR = os.path.join(NOTCH_DIR, "responses")
HEARTBEAT = os.path.join(NOTCH_DIR, "notch.alive")
STATE_FILE = os.path.join(NOTCH_DIR, "claude-state.json")
LOG = os.path.join(NOTCH_DIR, "notch-permission.log")

try:
    WAIT_S = float(os.environ.get("NOTCH_WAIT_S") or 300)
except ValueError:
    WAIT_S = 300.0
HEARTBEAT_STALE_S = 8  # The notch rewrites the heartbeat every 2 s.
POLL_S = 0.15
DETAIL_LEN = 1200
DENY_MESSAGE = "The user rejected this from the notch. Don't retry it; wait for their instructions."


def log(msg):
    try:
        with open(LOG, "a", encoding="utf-8") as f:
            f.write(f"{time.strftime('%Y-%m-%d %H:%M:%S')} [{os.getpid()}] {msg}\n")
    except Exception:
        pass


def clip(text, n):
    text = str(text or "").strip()
    return text if len(text) <= n else text[: n - 1].rstrip() + "…"


def input_hash(tool_input):
    """Same recipe as notch-state.py, so a PostToolUse of this exact call can be recognised."""
    try:
        blob = json.dumps(tool_input, sort_keys=True, ensure_ascii=False)
    except Exception:
        blob = str(tool_input)
    return hashlib.sha1(blob.encode("utf-8", "replace")).hexdigest()


def describe(tool, ti):
    """(title, detail): what is being asked, specific enough to decide on without opening the terminal."""
    path = ti.get("file_path") or ti.get("notebook_path") or ti.get("path")
    if tool in ("Bash", "PowerShell") or ("command" in ti and isinstance(ti.get("command"), str)):
        title = f"{tool}: {ti.get('description')}" if ti.get("description") else f"Run {tool}"
        return title, clip(ti.get("command"), DETAIL_LEN)
    if tool == "Edit" and path:
        old, new = clip(ti.get("old_string"), 400), clip(ti.get("new_string"), 400)
        extra = " (all)" if ti.get("replace_all") else ""
        return f"Edit {os.path.basename(path)}{extra}", f"{path}\n- {old}\n+ {new}"
    if tool == "MultiEdit" and path:
        edits = ti.get("edits") if isinstance(ti.get("edits"), list) else []
        return f"Edit {os.path.basename(path)} ({len(edits)} edits)", str(path)
    if tool == "Write" and path:
        return f"Write {os.path.basename(path)}", f"{path}\n{clip(ti.get('content'), 600)}"
    if tool == "NotebookEdit" and path:
        return f"Edit notebook {os.path.basename(path)}", str(path)
    if tool == "WebFetch":
        return "Fetch a web page", clip(ti.get("url"), DETAIL_LEN)
    if tool == "WebSearch":
        return "Web search", clip(ti.get("query"), DETAIL_LEN)
    if tool == "ExitPlanMode":
        return "Approve the plan?", clip(ti.get("plan"), 3000)
    if tool == "AskUserQuestion":
        qs = ti.get("questions") if isinstance(ti.get("questions"), list) else []
        return "Claude has a question", clip(" / ".join(str(q.get("question", "")) for q in qs if isinstance(q, dict)), DETAIL_LEN)
    if path:
        return f"{tool} {os.path.basename(str(path))}", str(path)
    name = tool
    if tool.startswith("mcp__"):
        parts = tool.split("__")
        name = f"{parts[1]}: {parts[-1]}" if len(parts) >= 3 else tool
    try:
        detail = json.dumps(ti, ensure_ascii=False)
    except Exception:
        detail = str(ti)
    return name, clip(detail, DETAIL_LEN)


def questions_of(ti):
    out = []
    for q in (ti.get("questions") or [])[:4]:
        if not isinstance(q, dict):
            continue
        opts = [o for o in (q.get("options") or []) if isinstance(o, dict)][:6]
        out.append({
            "question": str(q.get("question") or ""),
            "header": str(q.get("header") or ""),
            "multiSelect": bool(q.get("multiSelect")),
            "options": [{"label": str(o.get("label") or ""), "description": str(o.get("description") or "")} for o in opts],
        })
    return out


def notch_alive():
    try:
        return time.time() - os.path.getmtime(HEARTBEAT) < HEARTBEAT_STALE_S
    except OSError:
        return False


def answered_elsewhere(sid, my_hash, since_ms):
    """True when the session moved on without us: the dialog (or a new prompt) already settled it."""
    try:
        with open(STATE_FILE, "r", encoding="utf-8") as f:
            s = (json.load(f).get("sessions") or {}).get(sid) or {}
    except Exception:
        return False
    if (s.get("ts") or 0) > since_ms and s.get("event") in ("Stop", "UserPromptSubmit"):
        return True
    post = s.get("last_post") or {}
    return post.get("hash") == my_hash and (post.get("ts") or 0) > since_ms


def write_json(path, obj):
    tmp = f"{path}.{os.getpid()}.tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(obj, f, ensure_ascii=False, indent=1)
    os.replace(tmp, path)


def read_response(path):
    try:
        with open(path, "r", encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None  # Missing, or caught mid-write; try again next tick.


def decision_json(resp, tool, ti):
    choice = str(resp.get("decision") or "").lower()
    if choice == "allow":
        decision = {"behavior": "allow"}
        if tool == "AskUserQuestion":
            answers = resp.get("answers") if isinstance(resp.get("answers"), dict) else {}
            clean = {str(k): clip(v, 2000) for k, v in answers.items() if str(v or "").strip()}
            if not clean:
                return None  # An empty answer would be worse than letting the dialog ask.
            updated = dict(ti)
            updated["answers"] = clean
            decision["updatedInput"] = updated
    elif choice == "deny":
        decision = {"behavior": "deny", "message": clip(resp.get("message") or DENY_MESSAGE, 500), "interrupt": True}
    else:
        return None  # "pass": leave it to the dialog.
    return {"hookSpecificOutput": {"hookEventName": "PermissionRequest", "decision": decision}}


def main():
    raw = sys.stdin.buffer.read()
    if not raw.strip():
        return
    p = json.loads(raw.decode("utf-8", errors="replace"))
    tool = str(p.get("tool_name") or "")
    ti = p.get("tool_input") if isinstance(p.get("tool_input"), dict) else {}
    if not tool:
        return
    if not notch_alive():
        log(f"notch not running, passing {tool}")
        return

    sid = str(p.get("session_id") or "unknown")
    cwd = str(p.get("cwd") or "")
    req_id = f"{int(STARTED * 1000)}-{os.getpid()}"
    title, detail = describe(tool, ti)
    my_hash = input_hash(ti)
    req = {
        "id": req_id,
        "session_id": sid,
        "name": os.path.basename(cwd.rstrip("\\/")) or "Claude",
        "cwd": cwd,
        "tool": tool,
        "title": title,
        "detail": detail,
        "kind": "question" if tool == "AskUserQuestion" else "plan" if tool == "ExitPlanMode" else "tool",
        "questions": questions_of(ti) if tool == "AskUserQuestion" else [],
        "pid": os.getpid(),
        "ts": int(STARTED * 1000),
        "expires": int((STARTED + WAIT_S) * 1000),
    }
    os.makedirs(PENDING_DIR, exist_ok=True)
    os.makedirs(RESPONSE_DIR, exist_ok=True)
    pending = os.path.join(PENDING_DIR, f"{req_id}.json")
    response = os.path.join(RESPONSE_DIR, f"{req_id}.json")

    write_json(pending, req)
    log(f"pending {req_id} {tool}")  # Never log the command itself: it can hold secrets.
    out, why = None, "timeout"
    try:
        deadline = STARTED + WAIT_S
        last_check = 0.0
        while time.time() < deadline:
            resp = read_response(response)
            if resp is not None:
                out = decision_json(resp, tool, ti)
                why = f"notch said {resp.get('decision')}"
                break
            now = time.time()
            if now - last_check >= 1.0:
                last_check = now
                if not notch_alive():
                    why = "notch stopped"
                    break
                if answered_elsewhere(sid, my_hash, req["ts"]):
                    why = "answered in the dialog"
                    break
            time.sleep(POLL_S)
    finally:
        for path in (pending, response):
            try:
                os.remove(path)
            except OSError:
                pass

    log(f"done {req_id}: {why} -> {'no decision' if out is None else out['hookSpecificOutput']['decision']['behavior']}")
    if out is not None:
        sys.stdout.write(json.dumps(out, ensure_ascii=False))
        sys.stdout.flush()


if __name__ == "__main__":
    try:
        main()
    except Exception as e:  # Never break Claude: no decision means the normal dialog still asks.
        log(f"error {type(e).__name__}: {e}")
    sys.exit(0)
