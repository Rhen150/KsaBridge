using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using StarMap.API;

namespace KsaBridge;

/// <summary>
/// KsaBridge: lets an agent outside the game talk to a running KSA through a folder (PLAN.md).
///
/// The protocol. The MCP server (mcp/server.py) writes a command file into
/// <c>My Games\Kitten Space Agency\logs\bridge\KsaBridge\in\</c>, whole, by writing a temporary name and renaming it:
/// <c>{"id": "...", "cmd": "...", "args": {...}}</c>. Once a frame, on the main thread, this mod takes the oldest
/// command file there (at most one new command a frame), deletes it, and starts the command. The answer goes to
/// <c>out\&lt;id&gt;.json</c>, also written under a temporary name and renamed:
/// <c>{"id": "...", "ok": true|false, "result": {...}, "error": "..."}</c>.
///
/// Commands are named, never code: there is no eval and no script loading, only the handlers in the table below.
/// A command either answers at once or is a job, ticked once a frame until it answers or its time runs out (the
/// way ProcAeroParts' GearScenario.Tick runs its tests). Several jobs may run at once.
///
/// Other mods add commands without a hard dependency: they look this type up by name
/// (<c>Type.GetType("KsaBridge.Bridge, KsaBridge")</c>) and call <see cref="Register(string, Func{JsonObject, JsonObject}, string)"/>
/// and the others by reflection, so neither mod needs the other to build or to run. The delegates use only types
/// from the .NET library (System.Text.Json.Nodes) and object, so reflection can bind them.
///
/// A heartbeat file (<c>heartbeat.json</c>, once a second) tells the server the game is up and the bridge alive.
/// </summary>
[StarMapMod]
public sealed class BridgeMod
{
    [StarMapAllModsLoaded]
    public void OnAllModsLoaded()
    {
        Log.Info($"KsaBridge {typeof(BridgeMod).Assembly.GetName().Version} loading; bridge folder {Paths.BridgeDir}");
        try
        {
            Directory.CreateDirectory(Paths.InDir);
            Directory.CreateDirectory(Paths.OutDir);
            // Commands left from an earlier session must not run now (a stick held, a craft spawned). Anything sent
            // while the game was loading is kept: the server sends its first command as soon as it has launched the game.
            foreach (string f in Directory.GetFiles(Paths.InDir))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(10)) { File.Delete(f); Log.Info($"stale command dropped: {Path.GetFileName(f)}"); }
            foreach (string f in Directory.GetFiles(Paths.OutDir))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromHours(1)) File.Delete(f);
            Commands.RegisterBuiltIns();
        }
        catch (Exception e)
        {
            Log.Error($"loading failed: {e}");
        }
    }

    [StarMapAfterGui]
    public void OnAfterGui(double dt)
    {
        try { Bridge.Frame(); }
        catch (Exception e) { Bridge.FrameFailed(e); }
    }

    [StarMapUnload]
    public void OnUnload()
    {
        Bridge.Shutdown();
    }
}

/// <summary>
/// The command table and the per-frame loop. The public members are the API other mods call (by reflection).
/// </summary>
public static class Bridge
{
    /// <summary>A running command: ticked once a frame until it gives its answer (non-null) or throws.</summary>
    internal interface IJob
    {
        /// <summary>Null while still running; the result when done. Throws to fail.</summary>
        JsonObject? Tick();
        /// <summary>Called when the job's time runs out or the game closes: let go of anything it holds (a stick, a camera).</summary>
        void Cancel();
    }

    private sealed record Entry(string Description, double DefaultTimeoutS, Func<JsonObject, IJob> Start, string Owner);

    private sealed class Running
    {
        public required string Id, Cmd;
        public required IJob Job;
        public required double DeadlineS;
    }

    private static readonly Dictionary<string, Entry> Table = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, Func<object, JsonNode?>> TelemetryProviders = new(StringComparer.Ordinal);
    private static readonly List<Running> Jobs = new();
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static double _lastBeat = double.NegativeInfinity;
    private static int _frameErrors;

    /// <summary>Seconds since the mod loaded, real time (not game time: a warp must not run a timeout out early).</summary>
    internal static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>For the axes of a craft: nose and top in the craft's body frame, or null to use the game's helm (see Flight.Axes).</summary>
    internal static Func<object, double[]?>? AxesProvider;

    // ---------------------------------------------------------------------------------------------------------------
    // The API for other mods. Called by reflection: keep the names and the parameter types as they are.
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>A command that answers at once. The handler gets the command's args (never null) and returns its result; it throws to fail.</summary>
    public static void Register(string cmd, Func<JsonObject, JsonObject> handler) => Register(cmd, handler, "");

    /// <summary>As <see cref="Register(string, Func{JsonObject, JsonObject})"/>, with a line saying what it does (the <c>commands</c> command lists it).</summary>
    public static void Register(string cmd, Func<JsonObject, JsonObject> handler, string description) =>
        Add(cmd, new Entry(description, 10.0, a => new InstantJob(handler(a)), OwnerOf(handler)));

    /// <summary>
    /// A command that runs over several frames. <paramref name="start"/> gets the args and returns a poll function,
    /// called once a frame from the next frame on: it returns null while the command runs and the result when it is
    /// done, and throws to fail. <paramref name="defaultTimeoutS"/> is how long it may run unless the args carry a
    /// "timeout" (seconds). When the time runs out the poll function is called no more.
    /// </summary>
    public static void RegisterLong(string cmd, Func<JsonObject, Func<JsonObject?>> start, string description, double defaultTimeoutS) =>
        Add(cmd, new Entry(description, defaultTimeoutS, a => new PollJob(start(a), null), OwnerOf(start)));

    /// <summary>As <see cref="RegisterLong(string, Func{JsonObject, Func{JsonObject?}}, string, double)"/>, with a function called if the command is cut short (timeout or the game closing).</summary>
    public static void RegisterLong(string cmd, Func<JsonObject, Func<JsonObject?>> start, Action cancel, string description, double defaultTimeoutS) =>
        Add(cmd, new Entry(description, defaultTimeoutS, a => new PollJob(start(a), cancel), OwnerOf(start)));

    /// <summary>
    /// An extra field in the <c>telemetry</c> answer: the provider is called with the craft (a KSA.Vehicle, as object)
    /// and returns a JSON value, or null to leave the field out. A provider named "deck_m" is also taken off the
    /// height over the ground (a craft on a pad's deck or a runway is that much lower than the terrain says).
    /// </summary>
    public static void RegisterTelemetry(string name, Func<object, JsonNode?> provider)
    {
        TelemetryProviders[name] = provider;
        Log.Info($"telemetry field '{name}' registered by {OwnerOf(provider)}");
    }

    /// <summary>
    /// The craft's own axes, for heading, pitch and bank: the provider is called with the craft (a KSA.Vehicle) and
    /// returns {noseX, noseY, noseZ, topX, topY, topZ} in the craft's body frame, or null to fall back on the game's
    /// helm (the control part's +X forward, -Z up). ProcAeroParts registers its cockpits' axes here.
    /// </summary>
    public static void RegisterAxes(Func<object, double[]?> provider)
    {
        AxesProvider = provider;
        Log.Info($"craft axes registered by {OwnerOf(provider)}");
    }

    /// <summary>Whether a command of this name is in the table (for mods that want to know before they register).</summary>
    public static bool Has(string cmd) => Table.ContainsKey(cmd);

    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The bridge's own commands. A mod that loaded first may already have put its own under the same name (ProcAeroParts'
    /// stick, which also moves wing surfaces): that one is kept, since a mod registers a command to improve on the built-in.
    /// </summary>
    internal static void AddInternal(string cmd, string description, double defaultTimeoutS, Func<JsonObject, IJob> start)
    {
        if (Table.TryGetValue(cmd, out Entry? there)) { Log.Info($"command '{cmd}': {there.Owner}'s kept over the built-in"); return; }
        Add(cmd, new Entry(description, defaultTimeoutS, start, "KsaBridge"));
    }

    private static void Add(string cmd, Entry e)
    {
        if (string.IsNullOrWhiteSpace(cmd)) throw new ArgumentException("a command needs a name");
        if (Table.TryGetValue(cmd, out Entry? old))
            Log.Info($"command '{cmd}' ({old.Owner}) replaced by {e.Owner}'s");
        else
            Log.Info($"command '{cmd}' registered by {e.Owner}");
        Table[cmd] = e;
    }

    private static string OwnerOf(Delegate d) => d.Method.DeclaringType?.Assembly.GetName().Name ?? "?";

    internal static IEnumerable<(string Name, string Description, double TimeoutS, string Owner)> List() =>
        Table.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => (k.Key, k.Value.Description, k.Value.DefaultTimeoutS, k.Value.Owner));

    internal static IEnumerable<KeyValuePair<string, Func<object, JsonNode?>>> Telemetry => TelemetryProviders;

    /// <summary>Runs another command's handler from inside a command (spawn's "gear" uses the registered gear command). Instant commands only.</summary>
    internal static JsonObject? CallInstant(string cmd, JsonObject args)
    {
        if (!Table.TryGetValue(cmd, out Entry? e)) return null;
        IJob job = e.Start(args);
        return job.Tick() ?? throw new InvalidOperationException($"'{cmd}' does not answer at once");
    }

    internal static int RunningCount => Jobs.Count;

    // ---------------------------------------------------------------------------------------------------------------
    // The loop.
    // ---------------------------------------------------------------------------------------------------------------

    internal static void Frame()
    {
        double now = Now;
        if (now - _lastBeat >= 1.0) { _lastBeat = now; Heartbeat(); }
        if (KSA.Universe.CurrentSystem is not null) Commands.HeldCamera();

        for (int i = 0; i < Jobs.Count; i++)
        {
            Running r = Jobs[i];
            JsonObject? result;
            try
            {
                if (now > r.DeadlineS)
                {
                    SafeCancel(r);
                    Answer(r.Id, false, null, $"'{r.Cmd}' timed out after {r.DeadlineS - StartedAt(r):F0} s");
                    Jobs.RemoveAt(i--);
                    continue;
                }
                result = r.Job.Tick();
            }
            catch (Exception e)
            {
                SafeCancel(r);
                Answer(r.Id, false, null, Message(e));
                Jobs.RemoveAt(i--);
                continue;
            }
            if (result is null) continue;
            Answer(r.Id, true, result, null);
            Jobs.RemoveAt(i--);
        }

        TakeOne(now);
    }

    private static readonly Dictionary<Running, double> Started = new();
    private static double StartedAt(Running r) => Started.TryGetValue(r, out double t) ? t : 0.0;

    private static void SafeCancel(Running r)
    {
        try { r.Job.Cancel(); }
        catch (Exception e) { Log.Error($"'{r.Cmd}' cancel failed: {e.Message}"); }
        Started.Remove(r);
    }

    /// <summary>Takes the oldest command file and starts it. One a frame.</summary>
    private static void TakeOne(double now)
    {
        if (!Directory.Exists(Paths.InDir)) return;
        string? file = null;
        DateTime oldest = DateTime.MaxValue;
        foreach (string f in Directory.EnumerateFiles(Paths.InDir, "*.json"))
        {
            if (!f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;   // never a "<id>.json.tmp" still being written
            DateTime w = File.GetLastWriteTimeUtc(f);
            if (w < oldest || (w == oldest && string.CompareOrdinal(f, file) < 0)) { oldest = w; file = f; }
        }
        if (file is null) return;

        string fallbackId = Path.GetFileNameWithoutExtension(file);
        string text;
        try { text = File.ReadAllText(file); }
        catch (IOException) { return; }   // still being written or locked: next frame

        JsonObject? cmd;
        try { cmd = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException)
        {
            // The server writes whole files by renaming them, so a broken one is either somebody else's half-written
            // file (give it two seconds) or simply broken.
            if (DateTime.UtcNow - oldest < TimeSpan.FromSeconds(2)) return;
            cmd = null;
        }
        try { File.Delete(file); }
        catch (IOException) { return; }

        if (cmd is null) { Answer(fallbackId, false, null, "the command file is not a JSON object"); return; }
        string id = Clean(cmd["id"]?.GetValue<string>() ?? fallbackId);
        string name = (cmd["cmd"] as JsonValue)?.ToString() ?? "";
        JsonObject args = cmd["args"] as JsonObject ?? new JsonObject();
        if (!Table.TryGetValue(name, out Entry? entry))
        {
            Answer(id, false, null, $"unknown command '{name}'; known: {string.Join(", ", Table.Keys.OrderBy(k => k, StringComparer.Ordinal))}");
            return;
        }
        double timeout = entry.DefaultTimeoutS;
        if (args["timeout"] is JsonValue tv && tv.TryGetValue(out double t) && t > 0.0) timeout = t;
        IJob job;
        try { job = entry.Start(args); }
        catch (Exception e) { Answer(id, false, null, Message(e)); return; }
        var r = new Running { Id = id, Cmd = name, Job = job, DeadlineS = now + timeout };
        Started[r] = now;
        // An instant command answers in this same frame.
        try
        {
            if (job.Tick() is { } result) { Started.Remove(r); Answer(id, true, result, null); return; }
        }
        catch (Exception e) { SafeCancel(r); Answer(id, false, null, Message(e)); return; }
        Jobs.Add(r);
    }

    private static string Message(Exception e)
    {
        Exception inner = e is System.Reflection.TargetInvocationException { InnerException: { } x } ? x : e;
        return inner is InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException
            ? inner.Message
            : $"{inner.GetType().Name}: {inner.Message}";
    }

    /// <summary>Ids become file names: letters, digits, '-' and '_' only.</summary>
    private static string Clean(string id)
    {
        var s = new string(id.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').Take(80).ToArray());
        return s.Length > 0 ? s : "noid";
    }

    private static void Answer(string id, bool ok, JsonObject? result, string? error)
    {
        var o = new JsonObject { ["id"] = id, ["ok"] = ok };
        if (result is not null) o["result"] = result;
        if (error is not null) o["error"] = error;
        WriteWhole(Path.Combine(Paths.OutDir, id + ".json"), o.ToJsonString());
        if (!ok) Log.Info($"'{id}' failed: {error}");
    }

    /// <summary>Writes a file so a reader never sees half of it: a temporary name first, then a rename over the real one.</summary>
    internal static void WriteWhole(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    private static void Heartbeat()
    {
        try
        {
            bool loaded = KSA.Universe.CurrentSystem is not null;
            var o = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["loaded"] = loaded,
                ["running"] = Jobs.Count,
                ["version"] = typeof(Bridge).Assembly.GetName().Version?.ToString(),
            };
            WriteWhole(Path.Combine(Paths.BridgeDir, "heartbeat.json"), o.ToJsonString());
        }
        catch (Exception e) { if (_frameErrors++ < 5) Log.Error($"heartbeat: {e.Message}"); }
    }

    internal static void FrameFailed(Exception e)
    {
        if (_frameErrors++ < 20) Log.Error($"frame: {e}");
    }

    internal static void Shutdown()
    {
        foreach (Running r in Jobs)
        {
            SafeCancel(r);
            try { Answer(r.Id, false, null, "the game is closing"); } catch { }
        }
        Jobs.Clear();
        try { File.Delete(Path.Combine(Paths.BridgeDir, "heartbeat.json")); } catch { }
    }

    private sealed class InstantJob(JsonObject result) : IJob
    {
        public JsonObject? Tick() => result;
        public void Cancel() { }
    }

    private sealed class PollJob(Func<JsonObject?> poll, Action? cancel) : IJob
    {
        private bool _first = true;
        public JsonObject? Tick()
        {
            // a long command is started in one frame and polled from the next: what it set up has a frame to act
            if (_first) { _first = false; return null; }
            return poll();
        }
        public void Cancel() => cancel?.Invoke();
    }
}
