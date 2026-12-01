#!/usr/bin/env python3
"""Offline tests of the KsaBridge MCP server (server.py) against a fake game.

No KSA is needed: a thread plays the game's side of the bridge, taking command files from in/ and writing answers
to out/ in a temporary folder, the way the KsaBridge mod does. The process list is faked (KSABRIDGE_FAKE_PROCS) so
nothing here ever looks at, starts or closes a real game.

    cd KsaBridge/mcp && python test_server.py
"""

from __future__ import annotations

import base64
import io
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import server  # noqa: E402


class FakeGame(threading.Thread):
    """Answers command files like the mod does. Behaviour per command:
    status    ok at once
    slow      never answered, but taken (the file is removed)
    ignored   never taken
    halfway   the answer is first written as half a file in place, then completed (a reader must not choke on it)
    screenshot  writes a 3000 x 1000 PNG into the screenshots folder and answers its path
    anything else: ok false, "unknown command" (the mod's own answer)
    """

    def __init__(self, bridge: Path, shots: Path):
        super().__init__(daemon=True)
        self.bridge, self.shots = bridge, shots
        self.stop = threading.Event()
        self.seen: list[dict] = []

    def answer(self, cid: str, body: dict) -> None:
        p = self.bridge / "out" / f"{cid}.json"
        tmp = p.with_name(p.name + ".tmp")
        tmp.write_text(json.dumps({"id": cid, **body}), encoding="utf-8")
        os.replace(tmp, p)

    def run(self) -> None:
        inbox = self.bridge / "in"
        while not self.stop.is_set():
            for f in sorted(inbox.glob("*.json")) if inbox.exists() else []:
                cmd = json.loads(f.read_text(encoding="utf-8"))
                if cmd["cmd"] == "ignored":
                    continue
                f.unlink()
                self.seen.append(cmd)
                cid, name = cmd["id"], cmd["cmd"]
                if name == "status":
                    self.answer(cid, {"ok": True, "result": {"loaded": True, "warp": 1.0, "args": cmd["args"]}})
                elif name == "slow":
                    pass
                elif name == "halfway":
                    whole = json.dumps({"id": cid, "ok": True, "result": {"n": 42}})
                    p = self.bridge / "out" / f"{cid}.json"
                    p.write_text(whole[: len(whole) // 2], encoding="utf-8")
                    time.sleep(0.4)
                    p.write_text(whole, encoding="utf-8")
                elif name == "screenshot":
                    from PIL import Image
                    self.shots.mkdir(parents=True, exist_ok=True)
                    path = self.shots / "ksa_20261201_120000_3000x1000.png"
                    im = Image.new("RGB", (3000, 1000), (20, 40, 60))
                    im.paste((255, 0, 0), (1000, 200, 1200, 400))
                    im.save(path)
                    self.answer(cid, {"ok": True, "result": {"path": str(path), "width": 3000, "height": 1000, "args": cmd["args"]}})
                else:
                    self.answer(cid, {"ok": False, "error": f"unknown command '{name}'; known: status"})
            time.sleep(0.02)


class BridgeTests(unittest.TestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        root = Path(self.tmp.name)
        self.user = root / "Kitten Space Agency"
        self.bridge = self.user / "logs" / "bridge" / "KsaBridge"
        (self.bridge / "in").mkdir(parents=True)
        (self.bridge / "out").mkdir(parents=True)
        self.env_before = {k: os.environ.get(k) for k in ("KSA_USER_DIR", "KSABRIDGE_DIR", "KSABRIDGE_FAKE_PROCS", "STARMAP_DIR")}
        os.environ["KSA_USER_DIR"] = str(self.user)
        os.environ.pop("KSABRIDGE_DIR", None)
        os.environ["KSABRIDGE_FAKE_PROCS"] = "StarMap.exe:4242"
        os.environ["STARMAP_DIR"] = str(root / "no_starmap_here")
        self.game = FakeGame(self.bridge, self.user / "exports" / "screenshots")
        self.game.start()

    def tearDown(self) -> None:
        self.game.stop.set()
        self.game.join(2)
        for k, v in self.env_before.items():
            if v is None:
                os.environ.pop(k, None)
            else:
                os.environ[k] = v
        self.tmp.cleanup()

    # ---- the bridge -----------------------------------------------------------------------------------------------

    def test_round_trip(self):
        a = server.send("status", {"x": 1}, timeout=5)
        self.assertTrue(a["ok"])
        self.assertEqual(a["result"]["args"], {"x": 1})
        self.assertEqual(list((self.bridge / "out").iterdir()), [], "the answer file is cleaned up")

    def test_timeout_taken(self):
        t0 = time.monotonic()
        with self.assertRaises(server.BridgeError) as e:
            server.send("slow", timeout=0.5)
        self.assertLess(time.monotonic() - t0, 3)
        self.assertIn("took the command", str(e.exception))
        self.assertIn("heartbeat", str(e.exception))   # KSA "runs" (faked) but no heartbeat was ever written

    def test_timeout_never_taken_is_withdrawn(self):
        with self.assertRaises(server.BridgeError) as e:
            server.send("ignored", timeout=0.4)
        self.assertIn("never took", str(e.exception))
        self.assertEqual(list((self.bridge / "in").glob("*.json")), [], "a command nobody took must not run later")

    def test_no_game_running(self):
        os.environ["KSABRIDGE_FAKE_PROCS"] = ""
        with self.assertRaises(server.BridgeError) as e:
            server.send("ignored", timeout=0.3)
        self.assertIn("no KSA is running", str(e.exception))

    def test_stale_heartbeat(self):
        hb = self.bridge / "heartbeat.json"
        hb.write_text(json.dumps({"pid": 4242, "loaded": True}), encoding="utf-8")
        old = time.time() - 60
        os.utime(hb, (old, old))
        with self.assertRaises(server.BridgeError) as e:
            server.send("slow", timeout=0.3)
        self.assertIn("old", str(e.exception))

    def test_half_written_answer(self):
        a = server.send("halfway", timeout=5)
        self.assertEqual(a["result"], {"n": 42})

    def test_unknown_command(self):
        r = server.call_tool("command", {"cmd": "fly_to_the_moon"})
        self.assertTrue(r["isError"])
        self.assertIn("unknown command 'fly_to_the_moon'", r["content"][0]["text"])

    def test_timeout_is_passed_to_the_game(self):
        server.call_tool("command", {"cmd": "status", "args": {"a": 1}, "timeout": 7})
        self.assertEqual(self.game.seen[-1]["args"], {"a": 1, "timeout": 7})

    def test_tool_timeout_becomes_error_content(self):
        r = server.call_tool("telemetry", {"timeout": 0.3})   # the fake game knows no telemetry: answers unknown
        self.assertTrue(r["isError"])
        r = server.call_tool("command", {"cmd": "slow", "timeout": 0.2})
        self.assertTrue(r["isError"])
        self.assertIn("no answer to 'slow'", r["content"][0]["text"])

    # ---- pictures ---------------------------------------------------------------------------------------------------

    def test_screenshot_inline_and_scaled(self):
        r = server.call_tool("screenshot", {"azimuth": 0.8})
        self.assertFalse(r.get("isError"), r)
        self.assertEqual(self.game.seen[-1]["args"], {"azimuth": 0.8})
        info = json.loads(r["content"][0]["text"])
        img = r["content"][1]
        self.assertEqual(img["type"], "image")
        self.assertEqual(img["mimeType"], "image/png")
        from PIL import Image
        im = Image.open(io.BytesIO(base64.b64decode(img["data"])))
        self.assertEqual(im.size, (1600, 533))
        self.assertEqual(info["full_size"], [3000, 1000])

    def test_screenshot_crop(self):
        r = server.call_tool("screenshot", {"crop": [1000, 200, 1200, 400]})
        from PIL import Image
        im = Image.open(io.BytesIO(base64.b64decode(r["content"][1]["data"]))).convert("RGB")
        self.assertEqual(im.size, (200, 200))
        self.assertEqual(im.getpixel((100, 100)), (255, 0, 0))

    def test_picture_only_from_the_screenshots_folder(self):
        server.call_tool("screenshot", {})
        ok = server.call_tool("picture", {"path": "ksa_20261201_120000_3000x1000.png", "max_width": 300})
        self.assertFalse(ok.get("isError"), ok)
        bad = server.call_tool("picture", {"path": str(Path(self.tmp.name) / "elsewhere.png")})
        self.assertTrue(bad["isError"])
        bad2 = server.call_tool("picture", {"path": "../../settings.toml"})
        self.assertTrue(bad2["isError"])

    # ---- launch, quit, settings ---------------------------------------------------------------------------------------

    def test_launch_refuses_when_a_game_runs(self):
        r = server.call_tool("launch", {})
        self.assertTrue(r["isError"])
        self.assertIn("NOT started by launch", r["content"][0]["text"])

    def test_quit_leaves_other_games_alone(self):
        r = server.call_tool("quit", {})
        self.assertFalse(r.get("isError"))
        self.assertIn("left alone: StarMap.exe 4242", r["content"][0]["text"])

    def test_launch_settings(self):
        before = ('width = 5120\nheight = 1440\nmode = "Borderless"\nvsync = true\nterrainShadowMapSize = 8192\n'
                  'cascadedShadowMapSize = 4096\nLightAtlasShadowMapSize = 4096\nwelcomePopup = true\nmasterVolume = 100\n'
                  'checkForUpdates = true\n# width = 7 stays a comment\n')
        after = server.launch_settings(before, sound=False, full=False)
        for line in ("width = 1920", "height = 1080", 'mode = "Windowed"', "vsync = false", "terrainShadowMapSize = 2048",
                     "cascadedShadowMapSize = 2048", "LightAtlasShadowMapSize = 2048", "welcomePopup = false",
                     "masterVolume = 0", "checkForUpdates = false", "# width = 7 stays a comment"):
            self.assertIn(line + "\n", after)
        loud_full = server.launch_settings(before, sound=True, full=True)
        self.assertIn("masterVolume = 100\n", loud_full)
        self.assertIn("width = 5120\n", loud_full)
        self.assertIn("vsync = false\n", loud_full)

    def test_restore_settings(self):
        sf = self.user / "settings.toml"
        sf.write_bytes(b"width = 1920\r\n")
        server.settings_backup().write_bytes(b"width = 5120\r\n")
        self.assertTrue(server.restore_settings())
        self.assertEqual(sf.read_bytes(), b"width = 5120\r\n")
        self.assertFalse(server.settings_backup().exists())
        self.assertFalse(server.restore_settings())

    def test_status_without_a_game(self):
        os.environ["KSABRIDGE_FAKE_PROCS"] = ""
        t0 = time.monotonic()
        r = server.call_tool("status", {})
        self.assertLess(time.monotonic() - t0, 1)
        self.assertFalse(json.loads(r["content"][0]["text"])["running"])

    def test_cli_args(self):
        self.assertEqual(server.parse_cli_args(["a=1", "b=true", "c=site:X", "d=[1,2]", "e=-4.5,40.5"]),
                         {"a": 1, "b": True, "c": "site:X", "d": [1, 2], "e": "-4.5,40.5"})
        self.assertEqual(server.parse_cli_args(['{"x": 2}']), {"x": 2})

    # ---- MCP over stdio ---------------------------------------------------------------------------------------------

    def test_mcp_stdio(self):
        msgs = [
            {"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "t", "version": "0"}}},
            {"jsonrpc": "2.0", "method": "notifications/initialized"},
            {"jsonrpc": "2.0", "id": 2, "method": "tools/list"},
            {"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {"name": "command", "arguments": {"cmd": "status"}}},
            {"jsonrpc": "2.0", "id": 4, "method": "nonsense"},
            {"jsonrpc": "2.0", "id": 5, "method": "ping"},
        ]
        p = subprocess.run([sys.executable, str(HERE / "server.py")], input="\n".join(json.dumps(m) for m in msgs) + "\n",
                           capture_output=True, text=True, timeout=30, env=os.environ.copy(), encoding="utf-8")
        out = [json.loads(l) for l in p.stdout.splitlines() if l.strip()]
        self.assertEqual([o["id"] for o in out], [1, 2, 3, 4, 5], p.stderr)
        self.assertEqual(out[0]["result"]["protocolVersion"], "2025-06-18")
        names = {t["name"] for t in out[1]["result"]["tools"]}
        for n in ("status", "telemetry", "spawn", "screenshot", "warp", "launch", "quit", "hold", "scenario", "command"):
            self.assertIn(n, names)
        for t in out[1]["result"]["tools"]:
            self.assertEqual(t["inputSchema"]["type"], "object")
        self.assertTrue(json.loads(out[2]["result"]["content"][0]["text"])["loaded"])
        self.assertEqual(out[3]["error"]["code"], -32601)
        self.assertEqual(out[4]["result"], {})


if __name__ == "__main__":
    unittest.main(verbosity=2)
