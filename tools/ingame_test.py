#!/usr/bin/env python3
"""The in-game acceptance run for KsaBridge (PLAN.md, "Testing"), in ONE launch (each launch slows the owner's PC).

    cd KsaBridge && python tools/ingame_test.py            # launches, runs, quits
    python tools/ingame_test.py --keep                     # leave the game running afterwards

It refuses if any KSA is already running (it may be the owner's). Steps, each timed and checked:
launch; status; commands (ProcAeroParts' hold, gear, stick, scenario registered); crafts; spawn
Showcase_Concordia_005 in the air over the sea at -4.5,40.5 (flat, nothing to hit), 1500 m up at 120 m/s, engines
lit, gear up; telemetry (its height must agree with the heading hold's own height, the formula GearScenario.Height
uses); warp 10; hold on (heading 90, level); telemetry again; camera; a screenshot returned inline; log_tail;
warp back to 1; quit, and no game of ours left running.

Pictures are saved to the scratch folder given by --out (default: the system temp folder), never opened.
Prints PASS or FAIL per step and a verdict; exit code 0 only if every step passed.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent / "mcp"))
import server  # noqa: E402

results: list[tuple[str, bool, str]] = []


def step(name: str, tool: str, args: dict | None = None, check=None) -> dict | None:
    t0 = time.monotonic()
    r = server.call_tool(tool, dict(args or {}))
    dt = time.monotonic() - t0
    text = r["content"][0]["text"] if r.get("content") else ""
    ok = not r.get("isError")
    data = None
    if ok:
        try:
            data = json.loads(text)
        except ValueError:
            data = {"text": text}
        if check is not None:
            try:
                why = check(data, r)
            except Exception as e:  # a check that cannot read the answer is a failure
                why = f"check failed: {e}"
            if why:
                ok, text = False, f"{why}\n{text}"
    results.append((name, ok, text))
    first = text.splitlines()[0] if text else ""
    print(f"{'PASS' if ok else 'FAIL'} {name} ({dt:.1f} s){'' if ok else ': ' + text[:1500]}", flush=True)
    if ok:
        print("   " + json.dumps(data)[:600], flush=True)
    return data if ok else None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--keep", action="store_true", help="leave the game running at the end")
    ap.add_argument("--no-launch", action="store_true", help="use a game launch started earlier (never somebody else's)")
    ap.add_argument("--out", default=os.environ.get("TEMP") or "/tmp", help="where to save the pictures")
    a = ap.parse_args()
    out = Path(a.out)

    if not a.no_launch:
        if server.game_processes():
            print("FAIL a KSA is already running; not touching it")
            return 1
        if step("launch", "launch", {"timeout": 400}) is None:
            return finish(a)

    step("status", "status", check=lambda d, r: None if d.get("loaded") else "no world loaded")
    step("commands", "commands", check=lambda d, r: None if {"hold", "gear", "stick", "scenario", "telemetry", "spawn"} <= {c["cmd"] for c in d["commands"]}
         and next(c for c in d["commands"] if c["cmd"] == "stick")["from"] == "ProcAeroParts" else "ProcAeroParts' commands missing")
    step("crafts", "crafts", check=lambda d, r: None if "Showcase_Concordia_005" in d["library"] else "no Showcase_Concordia_005 in the library")
    # an unknown command must come back as an error, quickly
    t0 = time.monotonic()
    r = server.call_tool("command", {"cmd": "no_such_thing"})
    ok = bool(r.get("isError")) and "unknown command" in r["content"][0]["text"] and time.monotonic() - t0 < 5
    results.append(("unknown command refused", ok, r["content"][0]["text"]))
    print(f"{'PASS' if ok else 'FAIL'} unknown command refused: {r['content'][0]['text'][:200]}", flush=True)

    step("daylight at the test place", "daylight", {"at": "-4.5,40.5"},
         check=lambda d, r: None if d.get("daylight") else f"the Sun is still {d.get('sun_deg')} deg up")
    sp = step("spawn in the air over the sea", "spawn", {"craft": "Showcase_Concordia_005", "at": "-4.5,40.5", "height": 1500, "speed": 120,
                                                          "throttle": 1, "stage": True, "gear": "up", "replace": True},
              check=lambda d, r: None if d.get("over") == "sea" and 1200 < d.get("height_m", 0) < 1800 else f"height {d.get('height_m')} over {d.get('over')}")
    if sp is None:
        return finish(a)
    time.sleep(3)

    def heights_agree(d, r):
        hold = d.get("extra", {}).get("hold")
        if not hold:
            return "no hold extra in telemetry"
        diff = abs(d["height_m"] - hold["agl_m"])
        return None if diff < 5.0 else f"telemetry {d['height_m']} m against the hold's {hold['agl_m']} m"
    step("telemetry", "telemetry", check=heights_agree)
    step("warp 10", "warp", {"speed": 10}, check=lambda d, r: None if abs(d["now"] - 10) < 0.01 else f"warp is {d['now']}")
    step("hold heading 90, level", "hold", {"on": True, "heading": 90, "climb": 0, "wait": 15},
         check=lambda d, r: None if d.get("applied") else f"not applied: {d.get('note')}")
    time.sleep(10)
    step("telemetry under the hold", "telemetry", check=lambda d, r: None if d["extra"]["hold"]["flying"] else "hold not flying")
    step("camera", "camera", {"azimuth": 0.8, "elevation": -0.15, "distance": 2.0})
    r = server.call_tool("screenshot", {"max_width": 1200})
    ok = not r.get("isError") and len(r["content"]) > 1 and r["content"][1]["type"] == "image"
    if ok:
        pic = out / "ksabridge_ingame_shot.png"
        pic.write_bytes(base64.b64decode(r["content"][1]["data"]))
        print(f"PASS screenshot inline: {r['content'][0]['text'][:300]}\n   saved as sent to {pic}", flush=True)
    else:
        print(f"FAIL screenshot: {r['content'][0]['text'][:800]}", flush=True)
    results.append(("screenshot", ok, r["content"][0]["text"]))
    step("stick (half a second of right roll)", "stick", {"roll": 0.5, "seconds": 0.5})
    step("engines", "engines", {"throttle": 0.8})
    step("log_tail", "log_tail", {"mod": "KsaBridge", "lines": 5})
    step("warp 1", "warp", {"speed": 1})
    step("telemetry after the stick", "telemetry",
         check=lambda d, r: None if abs(d["bank_deg"]) < 60 else f"bank {d['bank_deg']} deg after half a game second of half stick")
    step("gear read", "gear", {}, check=lambda d, r: None if d["units"] > 0 and d["wanted_up"] == d["units"] else "gear not all up after spawn gear=up")
    step("log_tail of the game's own log", "log_tail", {"mod": "game", "lines": 3})

    # on the ground, on a runway: the height must be over the runway's deck, not the terrain under it
    step("remove the flyer", "remove", {"craft": "Showcase_Concordia_005"})
    step("spawn on the runway", "spawn", {"craft": "Showcase_Concordia_005", "at": "site:Kilimanjaro_Runway", "gear": "down"})
    time.sleep(8)
    step("telemetry on the runway", "telemetry",
         check=lambda d, r: None if d.get("over") == "deck" and abs(d["height_m"]) < 8 and d["speed_ms"] < 1.0 else
         f"over {d.get('over')}, {d.get('height_m')} m, {d.get('speed_ms')} m/s")
    step("camera held", "camera", {"azimuth": 2.4, "elevation": -0.1, "distance": 1.5, "hold": True})
    r = server.call_tool("screenshot", {"max_width": 1200, "hud": True})
    ok = not r.get("isError") and len(r["content"]) > 1
    if ok:
        pic = out / "ksabridge_ingame_runway.png"
        pic.write_bytes(base64.b64decode(r["content"][1]["data"]))
    print(f"{'PASS' if ok else 'FAIL'} screenshot on the runway{' saved to ' + str(pic) if ok else ': ' + r['content'][0]['text'][:500]}", flush=True)
    results.append(("screenshot on the runway", ok, r["content"][0]["text"]))
    step("camera released", "camera", {"release": True, "settle": 0})

    # a ProcAeroParts test mode run in this same game: put down and settled on the runway
    step("remove before the scenario", "remove", {"craft": "Showcase_Concordia_005"})
    step("scenario spawn mode", "scenario", {"craft": "Showcase_Concordia_005", "at": "site:Kilimanjaro_Runway", "mode": "spawn", "timeout": 300},
         check=lambda d, r: None if d["verdict"] == "PASS" else "verdict " + d["verdict"])
    step("hold off afterwards", "hold", {"on": False}, check=lambda d, r: None if d["mode"] == "rate" else "still heading")
    return finish(a)


def finish(a) -> int:
    if not a.keep and not a.no_launch:
        step("quit", "quit")
        time.sleep(2)
        mine = server.launched_pid()
        results.append(("no game of ours left running", mine is None, ""))
        print(f"{'PASS' if mine is None else 'FAIL'} no game of ours left running", flush=True)
    bad = [n for n, ok, _ in results if not ok]
    print(f"VERDICT {'PASS' if not bad else 'FAIL'} ({len(results) - len(bad)} of {len(results)} steps passed{'; failed: ' + ', '.join(bad) if bad else ''})")
    return 0 if not bad else 1


if __name__ == "__main__":
    sys.exit(main())
