"""Finds the Claude Code CLI on this PC and asks it whether it is logged in."""
import json
import os
import shutil
import subprocess
from pathlib import Path

NO_WINDOW = 0x08000000


def clean_env() -> dict:
    """Environment for a Claude child: its own login, not the session this process may be nested in."""
    return {k: v for k, v in os.environ.items()
            if not k.startswith(("ANTHROPIC_", "CLAUDE_CODE_", "CLAUDECODE"))}


def find_cli() -> str | None:
    """Path of claude: the user's own install first, then the copy inside the SDK package (source runs)."""
    home = Path.home()
    for p in (shutil.which("claude"),
              home / ".local" / "bin" / "claude.exe",
              home / ".claude" / "local" / "claude.exe",
              Path(os.environ.get("APPDATA", "")) / "npm" / "claude.cmd"):
        if p and Path(p).is_file():
            return str(p)
    try:
        import claude_agent_sdk
        p = Path(claude_agent_sdk.__file__).parent / "_bundled" / "claude.exe"
        if p.is_file():
            return str(p)
    except Exception:
        pass
    return None


def _run(cli, *args, timeout=20):
    return subprocess.run([cli, *args], capture_output=True, text=True, timeout=timeout, env=clean_env(),
                          encoding="utf-8", errors="replace", creationflags=NO_WINDOW, stdin=subprocess.DEVNULL)


def status() -> dict:
    """{"found", "path", "version", "logged_in", "error"}: can this PC run a Claude session right now."""
    cli = find_cli()
    out = {"found": bool(cli), "path": cli, "version": "", "logged_in": False, "error": ""}
    if not cli:
        return out
    try:
        r = _run(cli, "--version")
        if r.returncode != 0:
            out["error"] = (r.stderr or r.stdout).strip()[:200] or "claude --version failed"
            return out
        out["version"] = r.stdout.strip().split()[0] if r.stdout.strip() else ""
        r = _run(cli, "auth", "status")
        try:
            out["logged_in"] = bool(json.loads(r.stdout).get("loggedIn"))
        except Exception:
            out["logged_in"] = r.returncode == 0 and "false" not in r.stdout.lower()
    except Exception as e:
        out["error"] = str(e)[:200]
    return out
