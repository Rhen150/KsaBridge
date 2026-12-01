# KsaBridge

By Rhen (GitHub [Rhen150](https://github.com/Rhen150)).

An MCP server for Kitten Space Agency: lets an agent (Claude Code, or any MCP client) drive a game that is
already running. Spawn a craft, set the warp, read the flight, aim the camera and take a picture, switch a
mod's autopilot on, run a mod's in-game tests, all without restarting the game.

Two pieces:

1. **The KsaBridge mod** (`src/KsaBridge`, C#, a StarMap code mod). Once a frame it looks for command files in
   `%USERPROFILE%\Documents\My Games\Kitten Space Agency\logs\bridge\KsaBridge\in\`, runs them, and writes the
   answers to `...\out\`. It also writes `heartbeat.json` there once a second.
2. **The MCP server** (`mcp/server.py`, Python 3.10+, standard library plus Pillow for pictures). It turns those
   commands into MCP tools, and adds `launch`, `quit` and `picture`, which live only on this side.

No network port: the two talk through a folder, so nothing needs opening in the firewall and it works from WSL.
Commands are named, never code: the mod has no eval and loads no scripts.

## Install

Needs the .NET 10 SDK, StarMap in `%USERPROFILE%\Tools\StarMap`, KSA in `C:\Program Files\Kitten Space Agency`
(override with `-p:KsaDir=` and `-p:StarMapDir=`), and Python with Pillow (`pip install pillow`).

    cd %USERPROFILE%\Documents\1d_personal_projects\KSA_Modding\KsaBridge
    bash tools/deploy_ksa.sh          # builds, copies into mods\KsaBridge, enables it in manifest.toml
    claude mcp add -s user ksa -- python %USERPROFILE%\Documents\1d_personal_projects\KSA_Modding\KsaBridge\mcp\server.py

The deploy script refuses while KSA runs (the game locks the DLL and rewrites its manifest).

## Tools

| Tool | Does |
|---|---|
| `status` | whether the game runs and has a world loaded, the controlled craft, warp, game time (answers at once when no game runs) |
| `commands` | every command the bridge knows, including those other mods registered |
| `crafts` | the vehicle library's craft ids, and the craft in the world |
| `telemetry` | lat/lon, height over ground or sea (less a runway deck), speed, Mach, climb, track, heading, pitch, bank, body rates, engines and throttle, mass, propellant, parts, warp, and mods' extras |
| `warp` | set the simulation speed |
| `engines` | engines on/off, throttle, fire the next stage once |
| `stick` | hold pitch, roll, yaw for some seconds |
| `camera` | aim the camera (azimuth, elevation, distance in craft radii, a part to centre on) and wait for it to settle; `hold` keeps it there |
| `screenshot` | take a picture with the game's own command, returned inline (scaled to 1600 px wide, optionally cropped first) |
| `picture` | look again at a picture already in the screenshots folder, cropped (no game needed) |
| `spawn` | put a library craft down at `site:Name` or `lat,lon`, on the ground or in the air (`height` over ground or sea, `speed` along the nose), pilot seated, engines, stage, gear |
| `remove` | take a craft out of the world |
| `daylight` | warp on until the Sun is up at a place |
| `log_tail` | the last lines of a mod's log (or the game's, `mod=game`) matching a pattern |
| `launch` | start KSA through StarMap, with test settings for that launch only (see below); waits for the world to load |
| `quit` | close the game `launch` started, by its process id; never any other |
| `command` | any command by name, for ones other mods registered |

With ProcAeroParts installed, it registers four more, and extra telemetry (gear, the heading hold, jets, the
runway deck under the craft, and its cockpit's axes so heading, pitch and bank read as its autopilot reads them):

| Tool | Does |
|---|---|
| `hold` | the heading hold: `on` (HEADING or RATE), `heading` and `climb` in degrees |
| `gear` | landing gear up or down |
| `stick` | replaces the built-in: proportional on the wings' surfaces as well as on the attitude keys |
| `scenario` | runs one of ProcAeroParts' in-game test modes (`GearScenario`) in the running game and answers its SCENARIO lines and PASS/FAIL |

### Camera numbers

`elevation` is in radians and **positive looks up from below**: 0.1 or less for a side view, negative to look
down. `distance` is in units of the craft's own mean radius, not metres: 0.5 is the nearest, 0.9 shows the whole
craft, 12 shows only scenery. The camera's spring takes about 1.5 s to settle; `camera` and `screenshot` wait for it.

### Launch settings

`launch` makes the changes ProcAeroParts' `tools/scenario_ksa.sh` makes for a test: no vsync, no welcome popup,
no update check, sound muted (`sound: true` keeps it), a 1920 x 1080 window and quarter-size shadow maps
(`full: true` keeps the display settings). The original `settings.toml` is kept in the bridge folder and put
back as soon as the game has read it, and again on `quit`. A server that died mid-launch puts it back when it
next starts, if no game is running.

`launch` refuses if any KSA is running, and `quit` closes only the process `launch` started (its id is kept in
`launched.json` in the bridge folder, so a restarted server still knows it).

## From a shell

    cd %USERPROFILE%\Documents\1d_personal_projects\KSA_Modding\KsaBridge\mcp
    python server.py cli list
    python server.py cli status
    python server.py cli spawn craft=Showcase_Concordia_005 at=-4.5,40.5 height=1500 speed=120 throttle=1 stage=true gear=up
    python server.py cli telemetry
    python server.py cli screenshot azimuth=0.8 elevation=-0.15 distance=0.9

Values are read as JSON where they parse (`1`, `true`, `[1,2]`), as text otherwise. A picture is saved to the
temp folder and its path printed.

## Tests

    cd %USERPROFILE%\Documents\1d_personal_projects\KSA_Modding\KsaBridge
    python mcp/test_server.py        # offline: a fake game in a temp folder; timeouts, half-written answers, unknown commands, pictures, MCP over stdio
    python tools/ingame_test.py      # one launch: spawn in the air, telemetry, warp, hold, camera, picture, quit

## For mod authors: adding commands

Find the bridge by name and register through reflection, so your mod needs KsaBridge neither to build nor to run
(ProcAeroParts does this in `src/ProcAeroParts.Ksa/Ksa/BridgeCommands.cs`):

```csharp
Type? bridge = AppDomain.CurrentDomain.GetAssemblies()
    .FirstOrDefault(a => a.GetName().Name == "KsaBridge")?.GetType("KsaBridge.Bridge");
bridge?.GetMethod("Register", new[] { typeof(string), typeof(Func<JsonObject, JsonObject>), typeof(string) })
      ?.Invoke(null, new object[] { "mycmd", (Func<JsonObject, JsonObject>)(args => new JsonObject { ["ok"] = 1 }), "what it does" });
```

| Method | For |
|---|---|
| `Register(string cmd, Func<JsonObject, JsonObject> handler, string description)` | a command that answers at once; throw to fail |
| `RegisterLong(string cmd, Func<JsonObject, Func<JsonObject?>> start, Action cancel, string description, double timeoutS)` | a command over several frames: `start` returns a poll function called once a frame, null until done; `cancel` runs if it times out |
| `RegisterTelemetry(string name, Func<object, JsonNode?> provider)` | an extra `telemetry` field; the object is the `KSA.Vehicle`. A field named `deck_m` is also taken off the height |
| `RegisterAxes(Func<object, double[]?> provider)` | the craft's nose and top in its body frame, `{nx, ny, nz, tx, ty, tz}` |

All run on the game's main thread. A mod's command of the same name as a built-in replaces it.

## Protocol

Command, in `in\<id>.json` (write `<id>.json.tmp`, then rename): `{"id": "...", "cmd": "...", "args": {...}}`.
Answer, in `out\<id>.json`: `{"id": "...", "ok": true|false, "result": {...}, "error": "..."}`. The mod takes
the oldest command file first, at most one new command a frame, and deletes it once taken. Any command takes
`args.timeout` (seconds). Command files older than ten minutes are dropped when the game starts.

## Credits

The design (a file bridge, JSON-RPC over stdio, pictures inline, a `cli` mode) follows the MCP server in
LaurensDeV/KSAMultiplayer (`tools/ksa-mcp/server.py`, MIT license). No code was copied from it.
