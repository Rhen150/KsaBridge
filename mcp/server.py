#!/usr/bin/env python3
"""KsaBridge MCP server: Model Context Protocol tools for a running Kitten Space Agency.

The game side is the KsaBridge StarMap mod (../src/KsaBridge). The two talk through a folder, no network port:

    <KSA user dir>/logs/bridge/KsaBridge/in/<id>.json    commands, written here: {"id", "cmd", "args"}
    <KSA user dir>/logs/bridge/KsaBridge/out/<id>.json   answers, written by the game: {"id", "ok", "result", "error"}
    <KSA user dir>/logs/bridge/KsaBridge/heartbeat.json  rewritten by the game once a second while it runs

Both sides write a temporary name and rename it, so neither ever reads half a file. The design follows the MCP
server of LaurensDeV/KSAMultiplayer (tools/ksa-mcp/server.py, MIT): a file bridge, JSON-RPC over stdin and stdout
with one message a line, pictures returned inline, and a `cli` subcommand. No code was copied from it.

MCP side: stdlib only, plus Pillow for pictures. Register with Claude Code:

    claude mcp add ksa -- python <path to this file>

From a shell, one tool at a time (no MCP client needed):

    python server.py cli status
    python server.py cli spawn craft=Showcase_Concordia_005 at=-4.5,40.5 height=1500 speed=120 throttle=1 stage=true
    python server.py cli screenshot azimuth=0.8 elevation=0.1 distance=0.9

`launch` starts the game (refusing if any KSA is running: it may be the owner's), `quit` closes only the game
`launch` started, by its process id. Pictures are never opened on the screen (the owner's rule while a game runs).
"""

from __future__ import annotations

import base64
import io
import json
import os
import random
import re
import subprocess
import sys
import time
from pathlib import Path
from typing import Any, Callable

SERVER_NAME = "ksabridge"
SERVER_VERSION = "0.1.0"
PROTOCOLS = ("2025-06-18", "2025-03-26", "2024-11-05")

# ---------------------------------------------------------------------------------------------------------------------
# Places
# ---------------------------------------------------------------------------------------------------------------------


def _home() -> Path:
    return Path(os.environ.get("USERPROFILE") or Path.home())


def user_dir() -> Path:
    """%USERPROFILE%\\Documents\\My Games\\Kitten Space Agency (KSA_USER_DIR overrides it, as in the deploy scripts)."""
    d = os.environ.get("KSA_USER_DIR")
    return Path(d) if d else _home() / "Documents" / "My Games" / "Kitten Space Agency"


def bridge_dir() -> Path:
    d = os.environ.get("KSABRIDGE_DIR")
    return Path(d) if d else user_dir() / "logs" / "bridge" / "KsaBridge"


def starmap_dir() -> Path:
    d = os.environ.get("STARMAP_DIR")
    return Path(d) if d else _home() / "Tools" / "StarMap"


def screenshot_dir() -> Path:
    return user_dir() / "exports" / "screenshots"


# ---------------------------------------------------------------------------------------------------------------------
# Processes
# ---------------------------------------------------------------------------------------------------------------------

GAME_IMAGES = ("StarMap.exe", "KSA.exe")


def _tasklist() -> list[tuple[str, int]]:
    """(image name, pid) of every running KSA or StarMap. Overridable for the tests with KSABRIDGE_FAKE_PROCS."""
    fake = os.environ.get("KSABRIDGE_FAKE_PROCS")
    if fake is not None:
        out = []
        for item in filter(None, fake.split(",")):
            name, _, pid = item.partition(":")
            out.append((name, int(pid or 0)))
        return out
    exe = "tasklist" if os.name == "nt" else "tasklist.exe"
    found: list[tuple[str, int]] = []
    for image in GAME_IMAGES:
        try:
            r = subprocess.run([exe, "/FI", f"IMAGENAME eq {image}", "/FO", "CSV", "/NH"],
                               capture_output=True, text=True, timeout=15)
        except (OSError, subprocess.TimeoutExpired):
            continue
        for line in r.stdout.splitlines():
            cells = [c.strip('"') for c in line.split('","')]
            if len(cells) >= 2 and cells[0].lower() == image.lower():
                try:
                    found.append((cells[0], int(cells[1])))
                except ValueError:
                    pass
    return found


def game_processes() -> list[tuple[str, int]]:
    return _tasklist()


def _launched_file() -> Path:
    return bridge_dir() / "launched.json"


def launched_pid() -> int | None:
    """The process id `launch` started, if that process is still a running game."""
    try:
        pid = int(json.loads(_launched_file().read_text(encoding="utf-8"))["pid"])
    except (OSError, ValueError, KeyError, TypeError):
        return None
    return pid if any(p == pid for _, p in game_processes()) else None


# ---------------------------------------------------------------------------------------------------------------------
# The game's settings for a launch (from ProcAeroParts/tools/scenario_ksa.sh, which is not edited)
# ---------------------------------------------------------------------------------------------------------------------


def settings_file() -> Path:
    return user_dir() / "settings.toml"


def settings_backup() -> Path:
    return bridge_dir() / "settings.before_launch.toml"


def launch_settings(text: str, sound: bool, full: bool) -> str:
    """The changes scenario_ksa.sh makes for a test launch: no vsync, no welcome popup, no update check; silent unless
    `sound`; a 1920 x 1080 window and quarter-size shadow maps unless `full` (the game takes 12 GB of the graphics card
    at the owner's full-screen settings, and with other programs open it ran at a quarter speed). Also turns off the
    startup configuration window, where the settings file has that key."""
    subs = [
        (r"^vsync = true", "vsync = false"),
        (r"^welcomePopup = true", "welcomePopup = false"),
        (r"^checkForUpdates = true", "checkForUpdates = false"),
        (r"^configOnStart = true", "configOnStart = false"),
    ]
    if not sound:
        subs.append((r"^masterVolume = .*", "masterVolume = 0"))
    if not full:
        subs += [
            (r"^width = .*", "width = 1920"),
            (r"^height = .*", "height = 1080"),
            (r'^mode = "Borderless"', 'mode = "Windowed"'),
            (r"^terrainShadowMapSize = .*", "terrainShadowMapSize = 2048"),
            (r"^cascadedShadowMapSize = .*", "cascadedShadowMapSize = 2048"),
            (r"^LightAtlasShadowMapSize = .*", "LightAtlasShadowMapSize = 2048"),
        ]
    for pat, rep in subs:
        text = re.sub(pat, rep, text, flags=re.MULTILINE)
    return text


def restore_settings() -> bool:
    """Puts the owner's settings back, if a launch changed them. True if it restored something."""
    b = settings_backup()
    if not b.exists():
        return False
    data = b.read_bytes()
    settings_file().write_bytes(data)
    b.unlink()
    return True


# ---------------------------------------------------------------------------------------------------------------------
# The bridge
# ---------------------------------------------------------------------------------------------------------------------


class BridgeError(Exception):
    pass


def heartbeat() -> dict | None:
    """The game's last heartbeat, with its age in seconds ("age_s"), or None."""
    p = bridge_dir() / "heartbeat.json"
    try:
        hb = json.loads(p.read_text(encoding="utf-8"))
        hb["age_s"] = round(time.time() - p.stat().st_mtime, 1)
        return hb
    except (OSError, ValueError):
        return None


def _write_whole(path: Path, text: str) -> None:
    tmp = path.with_name(path.name + ".tmp")
    tmp.write_text(text, encoding="utf-8")
    os.replace(tmp, path)


def new_id() -> str:
    return f"{time.strftime('%H%M%S')}-{random.randrange(16**6):06x}"


def send(cmd: str, args: dict | None = None, timeout: float = 30.0, poll: float = 0.05) -> dict:
    """Writes a command, waits for its answer, returns the answer ({"id", "ok", "result"|"error"}).

    Raises BridgeError on timeout, saying whether the game took the command and whether it is still running."""
    b = bridge_dir()
    (b / "in").mkdir(parents=True, exist_ok=True)
    (b / "out").mkdir(parents=True, exist_ok=True)
    cid = new_id()
    cmd_file = b / "in" / f"{cid}.json"
    ans_file = b / "out" / f"{cid}.json"
    _write_whole(cmd_file, json.dumps({"id": cid, "cmd": cmd, "args": args or {}}))
    deadline = time.monotonic() + timeout
    while True:
        if ans_file.exists():
            try:
                answer = json.loads(ans_file.read_text(encoding="utf-8"))
            except ValueError:
                # half a file (the game renames whole files into place, so this should not happen): try again
                answer = None
            except OSError:
                answer = None
            if isinstance(answer, dict):
                try:
                    ans_file.unlink()
                except OSError:
                    pass
                return answer
        if time.monotonic() > deadline:
            break
        time.sleep(poll)
    taken = not cmd_file.exists()
    if not taken:
        try:
            cmd_file.unlink()   # never let a stale command run later
        except OSError:
            pass
    hb = heartbeat()
    procs = game_processes()
    if not procs:
        state = "no KSA is running"
    elif hb is None:
        state = "KSA is running but the bridge has never written a heartbeat (is the KsaBridge mod installed and enabled?)"
    elif hb.get("age_s", 99) > 5:
        state = f"KSA is running but the bridge's heartbeat is {hb['age_s']} s old (the game may be frozen or still loading)"
    else:
        state = "KSA is running and the bridge is alive" + ("" if hb.get("loaded") else ", but no world is loaded yet")
    raise BridgeError(f"no answer to '{cmd}' in {timeout:.0f} s; the game {'took' if taken else 'never took'} the command "
                      f"({'it may still be working on it' if taken else 'withdrawn'}); {state}")


# ---------------------------------------------------------------------------------------------------------------------
# Pictures
# ---------------------------------------------------------------------------------------------------------------------


def picture_content(path: str | Path, max_width: int = 1600, crop: list[int] | None = None) -> tuple[dict, dict]:
    """A picture as MCP image content (base64 PNG), cropped first (pixels of the full picture: left, top, right,
    bottom) and scaled to at most max_width wide. Returns (image content, info)."""
    from PIL import Image  # Pillow; imported here so the rest works without it

    with Image.open(path) as im:
        im.load()
        full = im.size
        if crop:
            if len(crop) != 4:
                raise ValueError("crop is [left, top, right, bottom] in pixels")
            l, t, r, btm = (int(x) for x in crop)
            l, t = max(0, l), max(0, t)
            r, btm = min(full[0], r), min(full[1], btm)
            if r <= l or btm <= t:
                raise ValueError(f"crop {crop} is empty inside a {full[0]} x {full[1]} picture")
            im = im.crop((l, t, r, btm))
        if im.width > max_width:
            im = im.resize((max_width, max(1, round(im.height * max_width / im.width))), Image.LANCZOS)
        if im.mode not in ("RGB", "RGBA"):
            im = im.convert("RGB")
        buf = io.BytesIO()
        im.save(buf, "PNG", optimize=True)
        info = {"path": str(path), "full_size": list(full), "sent_size": [im.width, im.height]}
    return {"type": "image", "data": base64.b64encode(buf.getvalue()).decode("ascii"), "mimeType": "image/png"}, info


# ---------------------------------------------------------------------------------------------------------------------
# Tools
# ---------------------------------------------------------------------------------------------------------------------

Num = {"type": "number"}
Bool = {"type": "boolean"}
Str = {"type": "string"}
TIMEOUT = {"type": "number", "description": "seconds to wait for the answer (the game is told the same)"}
CRAFT = {"type": "string", "description": "a craft's vehicle id in the world (default: the controlled craft)"}
CAMERA = {
    "azimuth": {"type": "number", "description": "radians round the craft"},
    "elevation": {"type": "number", "description": "radians; POSITIVE LOOKS UP FROM BELOW: 0.1 or less for a side view, negative to look down"},
    "distance": {"type": "number", "description": "in craft radii, not metres: 0.5 nearest, 0.9 the whole craft, 12 only scenery"},
    "part": {"type": "string", "description": "a part to centre on: its index, id, template id or part of its name ('' for the craft's middle)"},
}


def schema(props: dict | None = None, required: list[str] | None = None) -> dict:
    s: dict[str, Any] = {"type": "object", "properties": dict(props or {}), "additionalProperties": False}
    s["properties"]["timeout"] = TIMEOUT
    if required:
        s["required"] = required
    return s


# name -> (description, input schema, default timeout seconds)
GAME_TOOLS: dict[str, tuple[str, dict, float]] = {
    "status": ("Whether the game runs and has a world loaded, the controlled craft, warp and game time. Answers at once if no game runs.",
               schema(), 10),
    "commands": ("Every command the running game's bridge knows (KsaBridge's own and those other mods registered), with what each does.",
                 schema(), 10),
    "crafts": ("The craft ids in the vehicle library (what spawn takes) and the craft in the world.", schema(), 15),
    "telemetry": ("The craft's flight: lat/lon, height over ground or sea (less a runway deck), speed, Mach, climb, track, "
                  "heading, pitch, bank, body rates, engines and throttle, mass and propellant, parts, warp, and mods' extras "
                  "(ProcAeroParts: gear, heading hold, jets).", schema({"craft": CRAFT}), 10),
    "warp": ("Set the simulation speed (1 = real time). Answers the speed the game actually took.",
             schema({"speed": Num}, ["speed"]), 10),
    "engines": ("Engines on or off and the throttle, as the pilot's keys; optionally fire the next stage ONCE "
                "(repeated staging pulled a craft apart).",
                schema({"on": Bool, "throttle": {"type": "number", "minimum": 0, "maximum": 1}, "stage": Bool, "craft": CRAFT}), 10),
    "stick": ("Hold pitch, roll and yaw (-1 to 1) for some GAME seconds (a warp shortens them in real time), then let go. With ProcAeroParts: proportional on the "
              "wings' surfaces as well as the attitude keys.",
              schema({"pitch": Num, "roll": Num, "yaw": Num, "seconds": Num}), 30),
    "camera": ("Aim the camera at the controlled craft and wait for it to settle. hold=true keeps it there every frame "
               "until release=true.", schema({**CAMERA, "settle": Num, "hold": Bool, "release": Bool}), 30),
    "spawn": ("Put a craft from the vehicle library down: on the ground (height ~0.3) or in the air (height m over ground "
              "or sea, speed m/s along the nose). Seats a pilot, can light the engines (throttle), fire a stage, set the gear. "
              "Answers with the craft's first telemetry.",
              schema({"craft": {"type": "string", "description": "vehicle library id (see crafts)"},
                      "at": {"type": "string", "description": "'site:Kilimanjaro_Runway' or 'lat,lon'"},
                      "height": Num, "speed": Num, "throttle": Num, "stage": Bool,
                      "gear": {"type": "string", "enum": ["up", "down"]},
                      "id": {"type": "string", "description": "vehicle id in the world (default the craft name)"},
                      "replace": {"type": "boolean", "description": "take out a craft already there under that id first"},
                      "pilot": Bool}, ["craft", "at"]), 90),
    "log_tail": ("The last lines of a mod's log in the game's logs folder, optionally only those matching a regex. "
                 "mod='game' for the game's own log.",
                 schema({"mod": Str, "pattern": Str, "lines": {"type": "integer"}}), 10),
    "daylight": ("Warp on until the Sun is up (min_deg, default 6) at a place (default the controlled craft's).",
                 schema({"at": Str, "min_deg": Num, "hours": Num}), 240),
    "remove": ("Take a craft out of the world by its vehicle id.", schema({"craft": Str}, ["craft"]), 10),
    "hold": ("ProcAeroParts heading hold: on=true is HEADING (also switches the stability assist on), false is RATE; heading "
             "and climb in degrees are set once the hold has the craft (waits up to `wait` s).",
             schema({"on": Bool, "heading": Num, "climb": Num, "wait": Num}), 35),
    "gear": ("ProcAeroParts landing gear: up true/false (leave out to only read); snap puts it there at once.",
             schema({"up": Bool, "snap": Bool}), 10),
    "scenario": ("Run ProcAeroParts in-game tests (GearScenario modes: full, roll, hdghold, airhold, pulse, jets, look, ...) "
                 "in the RUNNING game, no relaunch. Answers the SCENARIO lines and PASS/FAIL. at: 'site:Name', 'lat,lon', 'pad3'.",
                 schema({"craft": Str, "mode": Str, "at": Str,
                         "tests": {"type": "array", "items": {"type": "string"}, "description": "['Craft:mode', ...] run one after another"}}), 900),
}


def _result_text(answer: dict) -> str:
    return json.dumps(answer.get("result", {}), indent=1, ensure_ascii=False)


def call_game(cmd: str, args: dict, default_timeout: float) -> dict:
    """Sends a command and turns the answer into MCP content."""
    timeout = float(args.pop("timeout", default_timeout) or default_timeout)
    game_args = dict(args)
    if timeout != default_timeout:
        game_args["timeout"] = timeout
    answer = send(cmd, game_args, timeout=timeout + 5.0)
    if not answer.get("ok"):
        return {"content": [{"type": "text", "text": f"'{cmd}' failed: {answer.get('error', '(no reason given)')}"}], "isError": True}
    return {"content": [{"type": "text", "text": _result_text(answer)}]}


def tool_status(args: dict) -> dict:
    procs = game_processes()
    if not procs:
        hb = heartbeat()
        return {"content": [{"type": "text", "text": json.dumps({"running": False, "note": "no KSA is running; launch starts one",
                                                                  "last_heartbeat_age_s": hb and hb.get("age_s")})}]}
    out = call_game("status", args, 10)
    if not out.get("isError"):
        data = json.loads(out["content"][0]["text"])
        data["running"] = True
        data["started_by_launch"] = launched_pid() is not None
        out["content"][0]["text"] = json.dumps(data, indent=1)
    return out


def tool_screenshot(args: dict) -> dict:
    max_width = int(args.pop("max_width", 1600) or 1600)
    crop = args.pop("crop", None)
    out = call_game("screenshot", args, 60)
    if out.get("isError"):
        return out
    shot = json.loads(out["content"][0]["text"])
    img, info = picture_content(shot["path"], max_width, crop)
    return {"content": [{"type": "text", "text": json.dumps({**shot, **info}, indent=1)}, img]}


def tool_picture(args: dict) -> dict:
    """An existing picture from the screenshots folder, cropped and scaled (to look closer without a new shot)."""
    path = Path(args["path"])
    folder = screenshot_dir().resolve()
    if not path.is_absolute():
        path = folder / path
    path = path.resolve()
    if folder not in path.parents:
        return {"content": [{"type": "text", "text": f"only pictures in {folder} can be read"}], "isError": True}
    img, info = picture_content(path, int(args.get("max_width", 1600) or 1600), args.get("crop"))
    return {"content": [{"type": "text", "text": json.dumps(info, indent=1)}, img]}


def tool_command(args: dict) -> dict:
    """Any command the bridge knows, by name (for commands other mods registered that have no tool here)."""
    cmd = args.get("cmd")
    if not cmd:
        return {"content": [{"type": "text", "text": "cmd is required"}], "isError": True}
    a = dict(args.get("args") or {})
    if "timeout" in args:
        a["timeout"] = args["timeout"]
    return call_game(cmd, a, 60)


def tool_launch(args: dict) -> dict:
    procs = game_processes()
    if procs:
        mine = launched_pid()
        who = "the one launch started" if mine else "NOT started by launch: it may be the owner's session, left alone"
        return {"content": [{"type": "text", "text": f"KSA is already running ({', '.join(f'{n} {p}' for n, p in procs)}; {who})."}],
                "isError": mine is None}
    exe = starmap_dir() / "StarMap.exe"
    if not exe.exists():
        return {"content": [{"type": "text", "text": f"no StarMap.exe at {exe} (set STARMAP_DIR)"}], "isError": True}
    bridge_dir().mkdir(parents=True, exist_ok=True)
    # settings for a test launch; the owner's go back as soon as the game has read them
    sf = settings_file()
    changed = False
    if sf.exists():
        if not settings_backup().exists():
            settings_backup().write_bytes(sf.read_bytes())
        before = settings_backup().read_text(encoding="utf-8")
        after = launch_settings(before, bool(args.get("sound")), bool(args.get("full")))
        sf.write_text(after, encoding="utf-8", newline="")
        changed = after != before
    try:
        old_hb = (bridge_dir() / "heartbeat.json")
        if old_hb.exists():
            old_hb.unlink()
    except OSError:
        pass
    flags = 0
    if os.name == "nt":
        flags = subprocess.DETACHED_PROCESS | subprocess.CREATE_NEW_PROCESS_GROUP  # type: ignore[attr-defined]
    proc = subprocess.Popen([str(exe)], cwd=str(starmap_dir()), stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                            stderr=subprocess.DEVNULL, creationflags=flags)
    _write_whole(_launched_file(), json.dumps({"pid": proc.pid, "started": time.time()}))
    if args.get("wait") is False:
        return {"content": [{"type": "text", "text": f"started StarMap.exe as process {proc.pid}; not waiting for it to load"}]}
    timeout = float(args.get("timeout", 300) or 300)
    t0 = time.monotonic()
    restored = False
    hb = None
    while time.monotonic() - t0 < timeout:
        time.sleep(1.0)
        if proc.poll() is not None:
            restore_settings()
            return {"content": [{"type": "text", "text": f"the game (process {proc.pid}) exited with code {proc.returncode} while loading"}], "isError": True}
        hb = heartbeat()
        if hb and hb.get("age_s", 99) < 5:
            if not restored:
                restore_settings()   # the game has read its settings by now
                restored = True
            if hb.get("loaded"):
                break
    else:
        restore_settings()
        state = "the bridge never wrote a heartbeat (is KsaBridge installed and enabled?)" if hb is None else "no world loaded yet"
        return {"content": [{"type": "text", "text": f"started process {proc.pid}, but after {timeout:.0f} s {state}"}], "isError": True}
    return {"content": [{"type": "text", "text": json.dumps({
        "pid": proc.pid, "loaded_after_s": round(time.monotonic() - t0), "test_settings": changed,
        "settings_restored": True}, indent=1)}]}


def tool_quit(args: dict) -> dict:
    pid = launched_pid()
    if pid is None:
        others = game_processes()
        try:
            _launched_file().unlink()
        except OSError:
            pass
        restored = restore_settings() if not others else False
        msg = "no game started by launch is running"
        if others:
            msg += f"; left alone: {', '.join(f'{n} {p}' for n, p in others)} (not started by launch)"
        if restored:
            msg += "; the owner's settings put back"
        return {"content": [{"type": "text", "text": msg}]}
    exe = "taskkill" if os.name == "nt" else "taskkill.exe"
    subprocess.run([exe, "/PID", str(pid), "/T", "/F"], capture_output=True, timeout=30)
    for _ in range(20):
        if not any(p == pid for _, p in game_processes()):
            break
        time.sleep(0.5)
    still = any(p == pid for _, p in game_processes())
    if not still:
        try:
            _launched_file().unlink()
        except OSError:
            pass
    restore_settings()
    hb = bridge_dir() / "heartbeat.json"
    try:
        if not still and hb.exists():
            hb.unlink()
    except OSError:
        pass
    return {"content": [{"type": "text", "text": f"closed process {pid}" if not still else f"process {pid} would not close"}],
            "isError": still}


LOCAL_TOOLS: dict[str, tuple[str, dict, Callable[[dict], dict]]] = {
    "launch": ("Start KSA through StarMap with the bridge (refuses if any KSA runs). Test settings (small window, silent) "
               "for the launch only; the owner's settings go back once the game has read them. Waits until a world is loaded.",
               {"type": "object", "properties": {"sound": Bool, "full": {"type": "boolean", "description": "keep the owner's display settings"},
                                                 "wait": Bool, "timeout": Num}, "additionalProperties": False}, tool_launch),
    "quit": ("Close the game that launch started, by its process id. Never any other KSA.",
             {"type": "object", "properties": {}, "additionalProperties": False}, tool_quit),
    "picture": ("Look again at a picture in the game's screenshots folder: crop [left, top, right, bottom] in full-size pixels, "
                "scaled to max_width. No game needed.",
                {"type": "object", "properties": {"path": Str, "crop": {"type": "array", "items": {"type": "integer"}, "minItems": 4, "maxItems": 4},
                                                  "max_width": {"type": "integer"}}, "required": ["path"], "additionalProperties": False}, tool_picture),
    "command": ("Send any command the bridge knows by name (see commands), for ones registered by other mods.",
                {"type": "object", "properties": {"cmd": Str, "args": {"type": "object"}, "timeout": TIMEOUT}, "required": ["cmd"],
                 "additionalProperties": False}, tool_command),
}

SPECIAL: dict[str, Callable[[dict], dict]] = {"status": tool_status, "screenshot": tool_screenshot}

GAME_TOOLS["screenshot"] = (
    "Take a picture with the game's own screenshot command and return it inline (scaled to max_width, optionally cropped "
    "[l, t, r, b] in full-size pixels first). Camera args aim it first. No windows or HUD unless ui / hud.",
    schema({**CAMERA, "scale": {"type": "integer", "minimum": 1, "maximum": 8}, "ui": Bool, "hud": Bool,
            "settle": Num, "max_width": {"type": "integer"},
            "crop": {"type": "array", "items": {"type": "integer"}, "minItems": 4, "maxItems": 4}}), 60)


def tool_list() -> list[dict]:
    tools = [{"name": n, "description": d, "inputSchema": s} for n, (d, s, _) in GAME_TOOLS.items()]
    tools += [{"name": n, "description": d, "inputSchema": s} for n, (d, s, _) in LOCAL_TOOLS.items()]
    return tools


def call_tool(name: str, args: dict | None) -> dict:
    args = dict(args or {})
    try:
        if name in SPECIAL:
            return SPECIAL[name](args)
        if name in LOCAL_TOOLS:
            return LOCAL_TOOLS[name][2](args)
        if name in GAME_TOOLS:
            return call_game(name, args, GAME_TOOLS[name][2])
        return {"content": [{"type": "text", "text": f"unknown tool '{name}'"}], "isError": True}
    except BridgeError as e:
        return {"content": [{"type": "text", "text": str(e)}], "isError": True}
    except Exception as e:  # a tool must answer, never take the server down
        return {"content": [{"type": "text", "text": f"{type(e).__name__}: {e}"}], "isError": True}


# ---------------------------------------------------------------------------------------------------------------------
# MCP over stdio
# ---------------------------------------------------------------------------------------------------------------------


def handle(msg: dict) -> dict | None:
    """One JSON-RPC message in, its response out (None for notifications)."""
    mid = msg.get("id")
    method = msg.get("method")
    params = msg.get("params") or {}
    if mid is None:
        return None  # notifications (notifications/initialized, cancelled): nothing to answer
    if method == "initialize":
        asked = params.get("protocolVersion")
        result = {
            "protocolVersion": asked if asked in PROTOCOLS else PROTOCOLS[0],
            "capabilities": {"tools": {"listChanged": False}},
            "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
            "instructions": "Drives a running Kitten Space Agency through the KsaBridge mod. Start with status; launch only "
                            "when no KSA runs, and quit only what launch started. Camera elevation: positive looks UP from below.",
        }
    elif method == "ping":
        result = {}
    elif method == "tools/list":
        result = {"tools": tool_list()}
    elif method == "tools/call":
        result = call_tool(params.get("name", ""), params.get("arguments"))
    else:
        return {"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": f"method not found: {method}"}}
    return {"jsonrpc": "2.0", "id": mid, "result": result}


def serve(stdin=None, stdout=None) -> None:
    stdin = stdin or sys.stdin
    stdout = stdout or sys.stdout
    # a settings file left changed by a launch whose server died: back to the owner's, if no game is using it
    try:
        if settings_backup().exists() and not game_processes():
            restore_settings()
    except OSError:
        pass
    for line in stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            resp = {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "parse error"}}
        else:
            resp = handle(msg) if isinstance(msg, dict) else {"jsonrpc": "2.0", "id": None, "error": {"code": -32600, "message": "invalid request"}}
        if resp is not None:
            stdout.write(json.dumps(resp, ensure_ascii=False) + "\n")
            stdout.flush()


# ---------------------------------------------------------------------------------------------------------------------
# cli
# ---------------------------------------------------------------------------------------------------------------------


def parse_cli_args(items: list[str]) -> dict:
    """`key=value` pairs (values read as JSON where they parse: numbers, true, [1,2]) or one JSON object."""
    if len(items) == 1 and items[0].lstrip().startswith("{"):
        return json.loads(items[0])
    out: dict[str, Any] = {}
    for it in items:
        k, sep, v = it.partition("=")
        if not sep:
            raise SystemExit(f"argument '{it}' is not key=value")
        try:
            out[k] = json.loads(v)
        except ValueError:
            out[k] = v
    return out


def cli(argv: list[str]) -> int:
    if not argv or argv[0] in ("-h", "--help", "list"):
        for t in tool_list():
            print(f"{t['name']:10} {t['description']}")
        return 0
    res = call_tool(argv[0], parse_cli_args(argv[1:]))
    for c in res.get("content", []):
        if c["type"] == "text":
            print(c["text"])
        elif c["type"] == "image":
            out = Path(os.environ.get("TEMP") or "/tmp") / f"ksabridge_{new_id()}.png"
            out.write_bytes(base64.b64decode(c["data"]))
            print(f"(picture as sent, saved to {out})")
    return 1 if res.get("isError") else 0


def main() -> int:
    # JSON-RPC is UTF-8 whatever the console's code page is
    for stream in (sys.stdin, sys.stdout):
        try:
            stream.reconfigure(encoding="utf-8")  # type: ignore[union-attr]
        except (AttributeError, ValueError):
            pass
    if len(sys.argv) > 1 and sys.argv[1] == "cli":
        return cli(sys.argv[2:])
    serve()
    return 0


if __name__ == "__main__":
    sys.exit(main())
