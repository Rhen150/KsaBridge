# KsaBridge: an MCP server for Kitten Space Agency (plan for a build session)

Written 2026-12-01 at the owner's request ("can you make a plan for another agent session to build it?"),
after a search found no standalone MCP mod for KSA. Read this whole file, then `..\CLAUDE.md` (the KSA_Modding
working notes), before writing any code.

## What it is for

Today an agent drives KSA one launch at a time: it writes a test request into
`%USERPROFILE%\Documents\My Games\Kitten Space Agency\logs\procaeroparts_scenario.txt`, starts the game with
`ProcAeroParts\tools\scenario_ksa.sh`, waits, and reads the log and the screenshots afterwards. Every question
costs a launch (two to five minutes, and the owner's PC slows while it runs).

KsaBridge lets an agent talk to a game that is already running: spawn a craft, set warp, read the flight, take a
picture, switch ProcAeroParts' heading hold on, run one of the existing test modes, all without restarting. It is
two pieces:

1. **A StarMap mod** (C#, `KsaBridge`) that watches a folder for command files and writes answers.
2. **An MCP server** (Python, stdlib only, plus Pillow for pictures) that turns those commands into MCP tools for
   Claude Code.

## Prior art: borrow the design, not the code base

`LaurensDeV/KSAMultiplayer` (GitHub, MIT license) has `tools/ksa-mcp/server.py` (about 26 KB): an MCP server over
that multiplayer mod's own file bridge (`src/Mod/Bridge.cs`). Its tools are for the multiplayer mod (join a
server, fly a named craft, step the shared world, photograph it), so it cannot be used without that whole mod,
but its design is the one to follow:

- Commands are JSON files in `<KSA user dir>/Logs/bridge/<ModName>/in`, answers in `.../out`. No network port,
  works across WSL, nothing to open in the firewall.
- The MCP side is JSON-RPC over stdin and stdout, one message a line, stdlib only.
- Pictures come back inline as MCP image content, scaled down first.
- A `cli` subcommand runs one tool from a shell, for testing without an MCP client.

MIT allows copying with the notice kept. If any of its code is copied, keep its copyright line in a
`THIRD-PARTY-NOTICES.txt` and say so in the README. A friendly note to its author when KsaBridge is published is
a courtesy, not a requirement.

## Layout

    KSA_Modding\KsaBridge\
      PLAN.md                     this file
      README.md                   what it is, how to install, the tool list
      src\KsaBridge\              the StarMap mod (net10.0, Harmony), modelled on ProcAeroParts.Ksa's csproj
      mcp\server.py               the MCP server
      mcp\test_server.py          offline tests of the server against a fake bridge folder
      tools\deploy_ksa.sh         build and copy into mods\KsaBridge (refuse while KSA runs, as the others do)

Mod folder in the game: `%USERPROFILE%\Documents\My Games\Kitten Space Agency\mods\KsaBridge` with `mod.toml`
(see ProcAeroParts' for the format: KSA reads it as a content mod, StarMap as a code mod) and an entry in
`...\Kitten Space Agency\manifest.toml`.

## The game side (src\KsaBridge)

- **Polling.** Once a frame on the main thread (the same hook ProcAeroParts uses for its GUI, `OnAfterGui` in
  `ProcAeroPartsMod.cs`), look for `in\*.json`, oldest first, at most one new command started a frame. Each file is
  `{"id": "...", "cmd": "...", "args": {...}}`; the answer is `out\<id>.json`:
  `{"id": "...", "ok": true|false, "result": {...}, "error": "..."}`. Write to a temp name and rename, so the MCP
  side never reads half a file. Delete the command file once taken.
- **Long commands** (wait for a craft to settle, fly a test stage) are state machines ticked each frame, the way
  `GearScenario.Tick` works, and answer when they finish or time out.
- **Handlers are a table**, `Dictionary<string, Func<JsonObject, Task-like state>>`, so other mods can add their own
  (next point).
- **Other mods register commands without a hard dependency.** KsaBridge exposes
  `public static void Register(string cmd, Func<JsonObject, JsonObject> handler)`. ProcAeroParts calls it by
  reflection if KsaBridge is loaded (look the type up by name, as LaunchCatapult reads `GearParts.AllStowed` by
  name), so neither mod needs the other to build or to run.
- **Never run arbitrary code** sent from outside: no eval, no script loading. Only named commands.

### Commands, first version

Most of the game code for these already exists in `ProcAeroParts\src\ProcAeroParts.Ksa\Ksa\GearScenario.cs`:
lift it into KsaBridge (generic parts) or register it from ProcAeroParts (aircraft parts).

| Command | Does | Existing code to reuse |
|---|---|---|
| `status` | game loaded or not, controlled craft, warp, the time | `Program.ControlledVehicle`, `Universe.GetSimulationSpeed` |
| `crafts` | the vehicle library's craft ids | `VehicleSaves.Refresh`, `VehicleSaves.AsSpan` |
| `spawn` | put a craft down: a launch site (`site:Kilimanjaro_Runway`), `lat,lon`, or in the air (height over ground or sea, speed along the nose) | `GearScenario.SpawnCraft` (it has the air start and the sea-surface fix of 2026-12-01: over the sea the terrain height is the seabed's) |
| `telemetry` | position, height over ground or sea, speed, Mach, climb, heading, pitch, bank, body rates, throttle, fuel, gear, warp, parts count | `HeadingHold.Tick`'s geometry block, `GearScenario.Height`, `JetParts.Describe` |
| `warp` | set the simulation speed | `Universe.SetSimulationSpeed(x, alert: false)` |
| `engines` | engines on or off, throttle; fire the next stage | `WingFlight.Engines`, `v.Parts.SequenceList.ActivateNextSequence` (fire once: pressing it repeatedly staged Concordia_005 apart) |
| `stick` | hold pitch, roll, yaw for N seconds | `WingFlight.TestCommand`, cleared after |
| `camera` | azimuth, elevation, distance, the part to centre on | `Program.GetOrbitController().View` (see `..\CLAUDE.md`: elevation positive looks up from below; distance is in craft radii) |
| `screenshot` | take one, return its path (the MCP side scales it and returns it inline) | `AccessTools.Method(typeof(Program), "Screenshot").Invoke(null, new object[] { 1, "ui" or "" })`, at most one a second |
| `log_tail` | the last lines of a mod's log matching a pattern | read `logs\<Mod>.log` |
| `daylight` | warp until the Sun is up at a place | `GearScenario.Daylit` |

Registered by ProcAeroParts:

| Command | Does |
|---|---|
| `hold` | HEADING on or off; heading, climb (`HeadingHold.Heading`, `HeadingDeg`, `ClimbDeg`); returns `Flying`, `Why`, `NowHeadingDeg`, `NowClimbDeg`, `NowBankDeg`, `Easing` |
| `scenario` | run one of `GearScenario`'s test modes in the running game (`hdghold`, `airhold`, `pulse`, ...) and answer with its PASS or FAIL lines. Needs `GearScenario` to accept a start from a command, not only from the file at launch. |
| `gear` | gear up or down (`GearParts.Set`) |

## The MCP side (mcp\server.py)

- MCP over stdio: `initialize`, `tools/list`, `tools/call`. One tool per command, with a JSON schema for its
  arguments, plus `launch` and `quit` that live only here.
- `launch`: start `%USERPROFILE%\Tools\StarMap\StarMap.exe` and remember its process id. Before starting, check no
  KSA is running (the owner may be playing). Write the game's `settings.toml` changes the test script makes (a
  1920 x 1080 window, `configOnStart = false` so the startup configuration window does not appear) and restore the
  file when the game closes, as `scenario_ksa.sh` does. Read that script for the list; **do not edit it**.
- `quit`: close only the process `launch` started, by its id. Never another KSA.
- `send(cmd, args, timeout)`: write the command file, poll for the answer, return it; on timeout say so and say
  whether the game is still running.
- Pictures: open with Pillow, crop or scale to at most 1600 px wide, return as base64 PNG image content. Never open
  a picture on the screen while the game runs (owner's rule).
- `cli` mode as in the prior art, for shell use and tests.
- Register with Claude Code: `claude mcp add ksa -- python <path>\mcp\server.py`.

## Build order

1. The mod with `status`, `telemetry`, `screenshot`, `warp`; the server with those plus `launch` and `quit`.
   Prove the round trip with `server.py cli status` against a running game.
2. `spawn` (with the air start), `engines`, `stick`, `camera`, `crafts`, `log_tail`, `daylight`.
3. The ProcAeroParts registrations: `hold`, `gear`, then `scenario` (the largest: `GearScenario` must take a
   start request at any time and report back through the bridge as well as its log).
4. README, install script, offline tests.
5. Later, kFS (below).

## Testing

- Offline first: `mcp\test_server.py` runs the server against a temp folder with a fake game that answers command
  files, covering timeouts, a half-written answer, and an unknown command. Build the mod with the .NET 10 SDK:
  `export PATH="$USERPROFILE/.dotnet:$PATH"` (the default `dotnet` is 9).
- In the game: one launch for a whole batch (owner's rule: each launch slows the PC). Script it: launch, spawn
  `Showcase_Concordia_005` in the air over the sea at `-4.5,40.5` (flat, nothing to hit), read telemetry, set warp
  10, turn the hold on, take a picture, quit. Acceptance: every command answers within its timeout, the picture
  arrives inline, telemetry heights agree with `GearScenario.Height`, and `quit` leaves no KSA running.

## Rules that apply (from the owner's instructions)

- Never write the owner's real name anywhere, nor their account name or email in anything published. Strip
  `C:\Users\<name>\` paths from published files (`%USERPROFILE%`). Git identity is the configured default; never
  set another. Commit or push only when the owner asks; before any push, grep the diff for the name, account name
  and email and say what was found.
- No Qwen.
- Never close a KSA session the agent did not start. The deploy scripts refuse while KSA runs.
- Do not edit `ProcAeroParts\tools\scenario_ksa.sh`.
- Replies short and plain, full absolute paths the first time; code comments and docs thorough.
- A `/goal` means the owner is away: do not wait for them, keep working, report at the end.

## Later: kFS (Kitten Flight System)

kFS is the game's own programming system: vehicle code in assembly, C or Python (Python is translated to C),
talking to the vehicle through publish/subscribe message buses. It is off unless the game starts with the
environment variable `KFS_PROTOTYPE=1` (or the `kfs` console command), and its interfaces are not stable yet.
The decompiled code is in `..\reference\ksa-game-assemblies\current\src\KSA\KSA.Kfs\` (start with
`KfsConsoleCommands.cs`); there is a page at kittenspaceagency.wiki.gg/wiki/Kitten_Flight_System.

Possible tools once the base works: `kfs_compile` (source to a program, with the compiler's errors), `kfs_load`
and `kfs_run` on the controlled craft, `kfs_read` and `kfs_write` on a message bus. Expect them to break with
game updates; keep them in their own file so the rest does not.
