using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Brutal.Numerics;
using HarmonyLib;
using KSA;

namespace KsaBridge;

/// <summary>
/// The commands KsaBridge itself answers (PLAN.md, "Commands, first version"). Most of the game code is lifted
/// from ProcAeroParts' GearScenario, where it was proven in the unattended tests; the comments say where.
/// Commands for one mod's parts (ProcAeroParts: hold, gear, scenario, and a better stick for wings) are registered
/// by that mod through Bridge.Register.
/// </summary>
internal static class Commands
{
    public static void RegisterBuiltIns()
    {
        Bridge.AddInternal("status", "game loaded or not, the controlled craft, warp, the time, the bridge's own state", 10, a => Done(Status()));
        Bridge.AddInternal("commands", "every command the bridge knows, with who registered it", 10, a => Done(CommandList()));
        Bridge.AddInternal("crafts", "the craft ids in the vehicle library (what spawn takes), and the craft in the world", 10, a => Done(Crafts()));
        Bridge.AddInternal("telemetry", "position, height over ground or sea, speed, Mach, climb, heading, pitch, bank, rates, throttle, fuel, warp, parts; args: craft (default the controlled one)", 10,
            a => Done(Flight.Telemetry(Flight.Target(a))));
        Bridge.AddInternal("warp", "set the simulation speed; args: speed (1 is real time)", 10, a => Done(Warp(a)));
        Bridge.AddInternal("engines", "engines on or off and the throttle, as the pilot's keys; args: on, throttle (0-1), stage (fire the next stage once)", 10, a => Done(Engines(a)));
        Bridge.AddInternal("stick", "hold the attitude keys for some game seconds; args: pitch, roll, yaw (-1 to 1), seconds", 120, a => new StickJob(a));
        Bridge.AddInternal("camera", "aim the camera at the controlled craft; args: azimuth, elevation, distance (radians, radians, craft radii), part, settle (s), hold, release", 30, a => new CameraJob(a));
        Bridge.AddInternal("screenshot", "take a picture with the game's own command and answer its path; args: scale (1-8), ui, hud, and any camera args to aim first", 60, a => new ShotJob(a));
        Bridge.AddInternal("spawn", "put a craft from the vehicle library down: args: craft, at ('site:Name' or 'lat,lon'), height (m over ground or sea), speed (m/s along the nose), throttle, stage, gear ('up'/'down'), replace, pilot", 90, a => new SpawnJob(a));
        Bridge.AddInternal("log_tail", "the last lines of a mod's log matching a pattern; args: mod (or 'game'), pattern (regex), lines", 10, a => Done(LogTail(a)));
        Bridge.AddInternal("daylight", "warp until the Sun is up at a place; args: at ('site:Name' or 'lat,lon'; default the controlled craft), min_deg", 240, a => new DaylightJob(a));
        Bridge.AddInternal("remove", "take a craft out of the world; args: craft (its id)", 10, a => Done(Remove(a)));
    }

    private static Bridge.IJob Done(JsonObject result) => new Answered(result);

    private sealed class Answered(JsonObject r) : Bridge.IJob
    {
        public JsonObject? Tick() => r;
        public void Cancel() { }
    }

    // ---- status, commands, crafts -------------------------------------------------------------------------------

    private static JsonObject Status()
    {
        bool loaded = Universe.CurrentSystem is not null;
        var o = new JsonObject
        {
            ["bridge"] = typeof(Bridge).Assembly.GetName().Version?.ToString(),
            ["pid"] = Environment.ProcessId,
            ["loaded"] = loaded,
            ["editor"] = Program.Editor is not null,
            ["jobs_running"] = Bridge.RunningCount,
        };
        if (!loaded) return o;
        o["system"] = Universe.CurrentSystem!.Id;
        o["time_s"] = Flight.R(Universe.GetElapsedSeconds(), 1);
        o["warp"] = Universe.GetSimulationSpeed();
        Vehicle? v = Program.ControlledVehicle;
        o["controlled"] = v?.Id;
        if (v is not null)
        {
            o["situation"] = v.Situation.ToString();
            o["parent"] = (v.Orbit.Parent as Astronomical)?.Id;
        }
        return o;
    }

    private static JsonObject CommandList()
    {
        var list = new JsonArray();
        foreach (var (name, desc, timeout, owner) in Bridge.List())
            list.Add(new JsonObject { ["cmd"] = name, ["what"] = desc, ["timeout_s"] = timeout, ["from"] = owner });
        var tele = new JsonArray();
        foreach (var (name, _) in Bridge.Telemetry) tele.Add(name);
        return new JsonObject { ["commands"] = list, ["telemetry_extras"] = tele };
    }

    private static JsonObject Crafts()
    {
        VehicleSaves.Refresh();
        var lib = new JsonArray();
        foreach (VehicleSave s in VehicleSaves.AsSpan()) lib.Add(s.Id);
        var world = new JsonArray();
        if (Universe.CurrentSystem is { } sys)
            foreach (Astronomical a in sys.All.AsSpan())
                if (a is Vehicle v) world.Add(v.Id);
        return new JsonObject { ["library"] = lib, ["in_world"] = world };
    }

    // ---- warp, engines, remove -----------------------------------------------------------------------------------

    private static JsonObject Warp(JsonObject a)
    {
        if (Universe.CurrentSystem is null) throw new InvalidOperationException("the game has not loaded a world yet");
        double speed = Args.Num(a, "speed") ?? throw new ArgumentException("warp needs a speed");
        if (speed <= 0.0) throw new ArgumentException("speed must be over 0");
        double before = Universe.GetSimulationSpeed();
        Universe.SetSimulationSpeed(speed, alert: false);
        return new JsonObject { ["asked"] = speed, ["before"] = before, ["now"] = Universe.GetSimulationSpeed() };
    }

    private static JsonObject Engines(JsonObject a)
    {
        Vehicle v = Flight.Target(a);
        ref ManualControlInputs input = ref Flight.Controls(v);
        if (Args.Bool(a, "on") is { } on) input.EngineOn = on;
        if (Args.Num(a, "throttle") is { } th) input.EngineThrottle = (float)Math.Clamp(th, 0.0, 1.0);
        bool staged = false;
        // Fire the next stage once. Pressing it repeatedly staged Concordia_005 apart (ProcAeroParts, 2026-12-01).
        if (Args.Bool(a, "stage") == true) { v.Parts.SequenceList.ActivateNextSequence(v); staged = true; }
        return new JsonObject { ["craft"] = v.Id, ["engines_on"] = input.EngineOn, ["throttle"] = input.EngineThrottle, ["staged"] = staged };
    }

    private static JsonObject Remove(JsonObject a)
    {
        string id = Args.Str(a, "craft") ?? throw new ArgumentException("remove needs craft (the vehicle id)");
        Vehicle v = Flight.Find(id) ?? throw new InvalidOperationException($"no craft '{id}' in the world");
        Universe.DestroyVehicle(v);
        return new JsonObject { ["removed"] = id };
    }

    // ---- log_tail --------------------------------------------------------------------------------------------------

    private static JsonObject LogTail(JsonObject a)
    {
        string mod = Args.Str(a, "mod") ?? "KsaBridge";
        if (mod.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || mod.Contains("..")) throw new ArgumentException("mod is a log's name, like ProcAeroParts");
        string path;
        if (mod.Equals("game", StringComparison.OrdinalIgnoreCase))
        {
            // the game's own log: the newest KittenSpaceAgency.<date>.<pid>.log
            path = new DirectoryInfo(Paths.LogsDir).GetFiles("KittenSpaceAgency.*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName
                ?? throw new InvalidOperationException("no game log found");
        }
        else path = Path.Combine(Paths.LogsDir, mod + ".log");
        if (!File.Exists(path)) throw new InvalidOperationException($"no log {Path.GetFileName(path)} in the logs folder");
        int n = (int)Math.Clamp(Args.Num(a, "lines") ?? 40, 1, 500);
        Regex? re = Args.Str(a, "pattern") is { Length: > 0 } p ? new Regex(p, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)) : null;
        var keep = new Queue<string>();
        int total = 0;
        // the mods append to their logs while this reads: share the file
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs))
        {
            string? line;
            while ((line = sr.ReadLine()) is not null)
            {
                if (re is not null && !re.IsMatch(line)) continue;
                total++;
                keep.Enqueue(line);
                if (keep.Count > n) keep.Dequeue();
            }
        }
        var lines = new JsonArray();
        foreach (string l in keep) lines.Add(l);
        return new JsonObject { ["log"] = Path.GetFileName(path), ["matched"] = total, ["lines"] = lines };
    }

    // ---- stick -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The attitude keys held for some seconds, as flags (ThrusterMapFlags): what a player's W, S, A, D, Q, E do, so
    /// it steers what the keys steer (engine gimbals, RCS). Digital: a value over 0.3 either way holds that key.
    /// ProcAeroParts replaces this command with one that also moves its wings' surfaces, proportionally.
    /// The seconds are game seconds: in a 10x warp half a second of real time was five of roll, and the craft went past 100 degrees of bank.
    /// </summary>
    private sealed class StickJob : Bridge.IJob
    {
        private readonly Vehicle _v;
        private readonly ThrusterMapFlags _flags;
        private readonly double _until;

        public StickJob(JsonObject a)
        {
            _v = Flight.Target(a);
            double p = Args.Num(a, "pitch") ?? 0, r = Args.Num(a, "roll") ?? 0, y = Args.Num(a, "yaw") ?? 0;
            double secs = Math.Clamp(Args.Num(a, "seconds") ?? 1.0, 0.0, 100.0);
            ThrusterMapFlags f = ThrusterMapFlags.None;
            if (p > 0.3) f |= ThrusterMapFlags.PitchUp; else if (p < -0.3) f |= ThrusterMapFlags.PitchDown;
            if (r > 0.3) f |= ThrusterMapFlags.RollRight; else if (r < -0.3) f |= ThrusterMapFlags.RollLeft;
            if (y > 0.3) f |= ThrusterMapFlags.YawRight; else if (y < -0.3) f |= ThrusterMapFlags.YawLeft;
            _flags = f;
            _until = Universe.GetElapsedSeconds() + secs;
        }

        public JsonObject? Tick()
        {
            if (Universe.GetElapsedSeconds() < _until) { Flight.Controls(_v).ThrusterCommandFlags = _flags; return null; }
            Flight.Controls(_v).ThrusterCommandFlags = ThrusterMapFlags.None;
            return new JsonObject { ["craft"] = _v.Id, ["held"] = _flags.ToString() };
        }

        public void Cancel() => Flight.Controls(_v).ThrusterCommandFlags = ThrusterMapFlags.None;
    }

    // ---- camera ------------------------------------------------------------------------------------------------------

    /// <summary>The camera as the last "camera" command with hold set it, applied every frame until released.</summary>
    private static (double? Az, double? El, double? Dist, Part? Part)? _held;

    /// <summary>
    /// Sets the followed craft's orbit view (see ..\CLAUDE.md): azimuth round the craft, radians; elevation, radians,
    /// positive looks up from below; distance in units of the craft's mean radius (0.5 is the nearest, 0.9 the whole
    /// craft); a part to centre on. Set every frame while it settles (the camera's spring takes about 1.5 s).
    /// </summary>
    internal static void ApplyCamera(double? az, double? el, double? dist, Part? part, bool setPart)
    {
        if (Program.GetOrbitController().View is not { } view) return;
        if (az is { } a) view.Azimuth = a;
        if (el is { } e) view.Elevation = e;
        if (dist is { } d) view.DistancePower = Math.Max(0.5, d);
        if (setPart) view.OffsetPart = part;
    }

    internal static void HeldCamera()
    {
        if (_held is { } h) ApplyCamera(h.Az, h.El, h.Dist, h.Part, h.Part is not null);
    }

    private static Part? FindPart(Vehicle v, string key)
    {
        ReadOnlySpan<Part> parts = v.Parts.Parts;
        if (int.TryParse(key, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            return idx >= 0 && idx < parts.Length ? parts[idx] : throw new ArgumentException($"part {idx}: the craft has {parts.Length} parts");
        foreach (Part p in parts) if (p.Id == key) return p;
        foreach (Part p in parts) if (p.Template?.Id == key) return p;
        foreach (Part p in parts) if (p.DisplayName?.Contains(key, StringComparison.OrdinalIgnoreCase) == true) return p;
        throw new ArgumentException($"no part '{key}' on {v.Id}");
    }

    private sealed class CameraJob : Bridge.IJob
    {
        private readonly double? _az, _el, _dist;
        private readonly Part? _part;
        private readonly bool _setPart;
        private readonly double _until;

        public CameraJob(JsonObject a)
        {
            if (Args.Bool(a, "release") == true) { _held = null; _until = 0; return; }
            Vehicle v = Flight.Controlled();
            _az = Args.Num(a, "azimuth"); _el = Args.Num(a, "elevation"); _dist = Args.Num(a, "distance");
            string? part = Args.Str(a, "part");
            _setPart = part is not null;
            _part = part is { Length: > 0 } ? FindPart(v, part) : null;
            _until = Bridge.Now + Math.Clamp(Args.Num(a, "settle") ?? 1.5, 0.0, 20.0);
            _held = Args.Bool(a, "hold") == true ? (_az, _el, _dist, _part) : null;
        }

        public JsonObject? Tick()
        {
            if (Bridge.Now < _until) { ApplyCamera(_az, _el, _dist, _part, _setPart); return null; }
            var view = Program.GetOrbitController().View;
            return new JsonObject
            {
                ["azimuth"] = view?.Azimuth, ["elevation"] = view?.Elevation, ["distance"] = view?.DistancePower,
                ["part"] = view?.OffsetPart?.DisplayName, ["held"] = _held is not null,
            };
        }

        public void Cancel() { }
    }

    // ---- screenshot ------------------------------------------------------------------------------------------------

    private static double _lastShot = double.NegativeInfinity;

    /// <summary>
    /// The game's own "screenshot" terminal command (Program.Screenshot, private: scale 1-8 and flags "ui", "hud").
    /// It writes exports\screenshots\ksa_&lt;yyyyMMdd_HHmmss&gt;_&lt;w&gt;x&lt;h&gt;.png, named to the second, so at
    /// most one a second. This job aims the camera first if asked, waits for the spacing, asks for the picture, then
    /// waits for a new file to appear and stop growing, and answers its path.
    /// </summary>
    private sealed class ShotJob : Bridge.IJob
    {
        private readonly int _scale;
        private readonly string _flags;
        private readonly CameraJob? _aim;
        private readonly HashSet<string> _before;
        private double _askedAt = double.NaN;
        private string? _found;
        private long _size = -1;
        private double _sizeAt;

        public ShotJob(JsonObject a)
        {
            if (Universe.CurrentSystem is null) throw new InvalidOperationException("the game has not loaded a world yet");
            if (Program.Editor is not null) throw new InvalidOperationException("the game's screenshot command is not available in the vehicle editor");
            _scale = (int)Math.Clamp(Args.Num(a, "scale") ?? 1, 1, 8);
            var flags = new List<string>();
            if (Args.Bool(a, "ui") == true) flags.Add("ui");
            if (Args.Bool(a, "hud") == true) flags.Add("hud");
            _flags = string.Join(" ", flags);
            if (a["azimuth"] is not null || a["elevation"] is not null || a["distance"] is not null || a["part"] is not null)
                _aim = new CameraJob(a);
            Directory.CreateDirectory(Paths.ScreenshotDir);
            _before = new HashSet<string>(Directory.GetFiles(Paths.ScreenshotDir, "*.png"), StringComparer.OrdinalIgnoreCase);
        }

        public JsonObject? Tick()
        {
            double now = Bridge.Now;
            if (double.IsNaN(_askedAt))
            {
                if (_aim is not null && _aim.Tick() is null) return null;
                if (now - _lastShot < 1.2) return null;
                AccessTools.Method(typeof(Program), "Screenshot").Invoke(null, new object[] { _scale, _flags });
                _askedAt = _lastShot = now;
                return null;
            }
            if (_found is null)
            {
                foreach (string f in Directory.GetFiles(Paths.ScreenshotDir, "*.png"))
                    if (!_before.Contains(f)) { _found = f; _sizeAt = now; break; }
                if (_found is null && now - _askedAt > 20.0) throw new InvalidOperationException("the game took no picture in 20 s (see log_tail mod=game)");
                return null;
            }
            // done once the file has stopped growing for half a second
            long size;
            try { size = new FileInfo(_found).Length; } catch (IOException) { return null; }
            if (size != _size || size == 0) { _size = size; _sizeAt = now; return null; }
            if (now - _sizeAt < 0.5) return null;
            var m = Regex.Match(Path.GetFileName(_found), @"_(\d+)x(\d+)\.png$");
            return new JsonObject
            {
                ["path"] = _found,
                ["bytes"] = size,
                ["width"] = m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null,
                ["height"] = m.Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : null,
            };
        }

        public void Cancel() { }
    }

    // ---- spawn -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Puts a craft from the vehicle library down (ProcAeroParts' GearScenario.SpawnCraft, after Airships'):
    /// on the ground at a launch site or a latitude and longitude, or in the air, "height" metres over the ground or
    /// the sea and "speed" m/s along its nose (the root part's +X: level, since a craft stands +X up). Over the sea the
    /// game would put it over the seabed, so an air start is lifted by the water's depth. It answers once the craft is
    /// in the world and under control, with its first telemetry.
    /// </summary>
    private sealed class SpawnJob : Bridge.IJob
    {
        private readonly string _craft, _id;
        private readonly JsonObject _a;
        private readonly double _height, _speed;
        private readonly double _t0;
        private bool _asked;

        public SpawnJob(JsonObject a)
        {
            if (Universe.CurrentSystem is null) throw new InvalidOperationException("the game has not loaded a world yet");
            if (Program.Editor is not null) throw new InvalidOperationException("the game is in the vehicle editor");
            _a = a;
            _craft = Args.Str(a, "craft") ?? throw new ArgumentException("spawn needs craft (a vehicle library id; see crafts)");
            _id = Args.Str(a, "id") ?? _craft;
            _height = Args.Num(a, "height") ?? 0.3;
            _speed = Args.Num(a, "speed") ?? 0.0;
            _t0 = Bridge.Now;
            if (Flight.Find(_id) is { } old)
            {
                if (Args.Bool(a, "replace") != true) throw new InvalidOperationException($"a craft '{_id}' is already in the world (replace: true takes it out first)");
                Universe.DestroyVehicle(old);
            }
        }

        public JsonObject? Tick()
        {
            if (!_asked)
            {
                // a craft just destroyed under the same id must be gone before the new one is asked for
                if (Flight.Find(_id) is not null) { if (Bridge.Now - _t0 > 10.0) throw new InvalidOperationException($"the old '{_id}' would not go"); return null; }
                string at = Args.Str(_a, "at") ?? throw new ArgumentException("spawn needs at ('site:Name' or 'lat,lon')");
                var (lat, lon, _) = Flight.Place(at);
                Spawn(_craft, _id, lat, lon, _height, _speed);
                _asked = true;
                return null;
            }
            if (Flight.Find(_id) is not { } v) { if (Bridge.Now - _t0 > 60.0) throw new InvalidOperationException("the craft never appeared"); return null; }
            Program.ControlledVehicle = v;
            var notes = new JsonArray();
            if (Args.Bool(_a, "pilot") != false) notes.Add(SeatPilot(v));
            if (Args.Str(_a, "gear") is { } gear)
            {
                try
                {
                    var r = Bridge.CallInstant("gear", new JsonObject { ["up"] = gear.Equals("up", StringComparison.OrdinalIgnoreCase), ["snap"] = true });
                    notes.Add(r is null ? "gear: no mod registered a gear command" : $"gear {gear}");
                }
                catch (Exception e) { notes.Add($"gear: {e.Message}"); }
            }
            if (Args.Num(_a, "throttle") is { } th)
            {
                ref ManualControlInputs input = ref Flight.Controls(v);
                input.EngineOn = true;
                input.EngineThrottle = (float)Math.Clamp(th, 0.0, 1.0);
                notes.Add($"engines on at {th:P0}");
            }
            if (Args.Bool(_a, "stage") == true) { v.Parts.SequenceList.ActivateNextSequence(v); notes.Add("next stage fired"); }
            JsonObject t = Flight.Telemetry(v);
            t["notes"] = notes;
            return t;
        }

        public void Cancel() { }
    }

    internal static void Spawn(string craft, string id, double lat, double lon, double aglM, double speedAlongNose)
    {
        VehicleSaves.Refresh();
        VehicleSave? save = null;
        foreach (VehicleSave s in VehicleSaves.AsSpan())
            if (s.Id == craft) save = s;
        if (save is null) throw new InvalidOperationException($"no craft '{craft}' in the vehicle library (see crafts)");
        PartTree tree = save.Load(Program.MainViewport) ?? throw new InvalidOperationException("the craft failed to load");
        Celestial earth = Flight.Home();
        OffsetMassProperties mp = tree.ComputeInertMassPropertiesAsmb() + tree.ComputePropellantMassPropertiesAsmb();
        (double3 min, double3 max) = tree.ComputeBoundingBoxAsmb();
        // Vehicle +X is up: lower the box's bottom by the height to spawn at. Over the sea the game puts the craft over
        // the seabed: an air start is lifted by the water's depth (sea level taken as the mean radius here).
        double seabed = earth.GetTerrainHeightFromDirCcf(earth.GetDirCcfFromLatLon(lat, lon));
        if (aglM > 5.0 && seabed < 0.0) aglM -= seabed;
        min = new double3(min.X - aglM - 0.3, min.Y, min.Z);
        Vehicle.InitialKinematicState ks = Vehicle.GetInitialKinematicStateForLocation(
            earth, Universe.GetNextSimStep().NextTime, lat, lon, min, max, double3.Unpack(in mp.Offset), new byte4(255, 200, 0, 255));
        Orbit orbit = ks.Orbit;
        if (speedAlongNose > 0.0)
        {
            double3 noseAsmb = double3.UnitX.Transform(tree.Root.Asmb2VehicleAsmb);
            double3 noseCci = noseAsmb.Transform(ks.Body2Cce).Transform(earth.GetCci2Cce().Inverse());
            var sv = ks.Orbit.StateVectors;
            orbit = Orbit.CreateFromStateCci(earth, Universe.GetNextSimStep().NextTime, sv.PositionCci, sv.VelocityCci + noseCci.Normalized() * speedAlongNose, new byte4(255, 200, 0, 255));
        }
        InputEvents.CreateVehicleBuffer.Add(new InputEvents.CreateVehicleData
        {
            System = Universe.CurrentSystem!,
            Parent = ks.Orbit.Parent,
            Id = id,
            Body2Cce = ks.Body2Cce,
            BodyRates = ks.BodyRates,
            Orbit = orbit,
            Root = tree.Root,
        });
        Log.Info($"spawn {craft} as '{id}' at {lat:F5},{lon:F5}, {aglM:F1} m up, {speedAlongNose:F0} m/s");
    }

    /// <summary>
    /// Seats one free kitten, the way the game seats its starting crews: a spawned craft comes with every seat empty,
    /// and nobody can fly a craft with no crew (ProcAeroParts' GearScenario.SeatPilot).
    /// </summary>
    private static string SeatPilot(Vehicle v)
    {
        try
        {
            foreach (KittenRosterEntryData kitten in Universe.KittenRoster.Kittens)
            {
                if (kitten.AssignedToVehicle || kitten.Retired || kitten.Kia) continue;
                v.MarkLaunched();
                CrewSeatResult seated = v.AddCrewToFirstAvailableSeat(kitten.NameHash);
                if (seated == CrewSeatResult.Seated) { kitten.StartMission(v.Id); return $"pilot {kitten.Name} seated"; }
                return $"pilot not seated: {seated}";
            }
            return "pilot not seated: no free kitten in the roster";
        }
        catch (Exception e) { return $"pilot not seated: {e.Message}"; }
    }

    // ---- daylight ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Warps on until the Sun is up at a place (ProcAeroParts' GearScenario.Daylit): if it is under min_deg (6), the
    /// game's own warp runs the clock on 12 hours (or "hours"), back to normal speed, and it looks again, up to three
    /// times. The mods never touch the clock on their own; only a command does.
    /// </summary>
    private sealed class DaylightJob : Bridge.IJob
    {
        private readonly double _lat, _lon, _min, _hours;
        private double _warpAsked = double.NaN, _warpDone = double.NaN;
        private UniverseTime _warpTo;
        private int _warps;
        private readonly double _before;

        public DaylightJob(JsonObject a)
        {
            if (Universe.CurrentSystem is null) throw new InvalidOperationException("the game has not loaded a world yet");
            if (Args.Str(a, "at") is { } at) (_lat, _lon, _) = Flight.Place(at);
            else (_lat, _lon) = Flight.LatLon(Flight.Controlled());
            _min = Args.Num(a, "min_deg") ?? 6.0;
            _hours = Math.Clamp(Args.Num(a, "hours") ?? 12.0, 0.5, 48.0);
            _before = Flight.SunDeg(_lat, _lon);
        }

        public JsonObject? Tick()
        {
            double now = Bridge.Now;
            if (!double.IsNaN(_warpAsked))
            {
                if (double.IsNaN(_warpDone))
                {
                    if (Universe.GetElapsedTime().Seconds() < _warpTo.Seconds() - 60.0 && now - _warpAsked <= 90.0) return null;
                    _warpDone = now;
                    Universe.SetSimulationSpeed(1.0, alert: false);
                    return null;
                }
                // out of the warp gently: with long steps a craft with weak joints was shaken apart on its first frames
                if (now - _warpDone < 4.0) return null;
                _warpAsked = double.NaN; _warpDone = double.NaN;
            }
            double deg = Flight.SunDeg(_lat, _lon);
            if (deg >= _min || _warps >= 3)
                return new JsonObject { ["sun_deg"] = Flight.R(deg, 1), ["sun_deg_before"] = Flight.R(_before, 1), ["warps"] = _warps, ["daylight"] = deg >= _min };
            _warpTo = Universe.GetElapsedTime() + _hours * 3600.0;
            _warpAsked = now;
            _warps++;
            Universe.AutoWarpTo(_warpTo);
            Log.Info($"daylight: the Sun is {deg:F0} deg up at {_lat:F3},{_lon:F3}; warping {_hours:F1} h on");
            return null;
        }

        public void Cancel()
        {
            if (!double.IsNaN(_warpAsked)) Universe.SetSimulationSpeed(1.0, alert: false);
        }
    }
}
