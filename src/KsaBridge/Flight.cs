using System.Globalization;
using System.Text.Json.Nodes;
using Brutal.Numerics;
using HarmonyLib;
using KSA;

namespace KsaBridge;

/// <summary>
/// Where a craft is and how it flies, for <c>telemetry</c> and the other commands. The geometry is ProcAeroParts'
/// (HeadingHold.Tick and GearScenario.Height), lifted here so it works for any craft:
///   - north is the planet's +Z laid flat, east is north x up, up is away from the planet's centre;
///   - the height over the ground is over the terrain, or over the sea's surface where that is higher (over the sea
///     the terrain height is the seabed's: 2026-12-01, an air start "1500 m up" off Kenya stood 100 m over the water);
///     a registered "deck_m" (ProcAeroParts: a pad's deck or a runway under the craft) is taken off it;
///   - the craft's nose and top come from a registered axes provider (ProcAeroParts' cockpits), else from the game's
///     helm, the control part's +X forward and -Z up (WingFlight's own fallback).
/// </summary>
internal static class Flight
{
    private const double D = 180.0 / Math.PI;

    private static readonly AccessTools.FieldRef<Vehicle, ManualControlInputs> Inputs =
        AccessTools.FieldRefAccess<Vehicle, ManualControlInputs>("_manualControlInputs");

    /// <summary>The pilot's controls as the game holds them (engine switch, throttle, attitude keys).</summary>
    public static ref ManualControlInputs Controls(Vehicle v) => ref Inputs(v);

    public static Vehicle Controlled() =>
        Program.ControlledVehicle ?? throw new InvalidOperationException(Universe.CurrentSystem is null ? "the game has not loaded a world yet" : "no craft is under control");

    public static Vehicle? Find(string id) =>
        Universe.CurrentSystem?.All.TryGet(id, out Astronomical? a) == true ? a as Vehicle : null;

    /// <summary>The craft named by args["craft"] (its vehicle id), or the controlled one.</summary>
    public static Vehicle Target(JsonObject args)
    {
        string? id = Args.Str(args, "craft");
        if (id is null) return Controlled();
        return Find(id) ?? throw new InvalidOperationException($"no craft '{id}' in the world");
    }

    public static Celestial Home() =>
        (Universe.CurrentSystem ?? throw new InvalidOperationException("the game has not loaded a world yet")).HomeBody as Celestial
        ?? throw new InvalidOperationException("the system has no home body");

    /// <summary>The craft's body frame to the planet's inertial frame (CCI).</summary>
    private static doubleQuat BodyToCci(Vehicle v, Celestial body) => doubleQuat.Concatenate(v.Body2Cce, body.GetCci2Cce().Inverse());

    /// <summary>Nose and top in the body frame.</summary>
    public static (double3 Nose, double3 Top) Axes(Vehicle v)
    {
        try
        {
            if (Bridge.AxesProvider?.Invoke(v) is { Length: 6 } a)
            {
                double3 nose = new(a[0], a[1], a[2]), top = new(a[3], a[4], a[5]);
                if (nose.Length() > 0.5 && top.Length() > 0.5)
                {
                    top = top.Normalized();
                    nose -= double3.Dot(nose, top) * top;
                    if (nose.Length() > 1e-6) return (nose.Normalized(), top);
                }
            }
        }
        catch (Exception e) { Log.Error($"axes provider: {e.Message}"); Bridge.AxesProvider = null; }
        doubleQuat helm = v.Helm2Body;
        return (double3.UnitX.Transform(helm), (-double3.UnitZ).Transform(helm));
    }

    /// <summary>Height over what is under the craft: terrain or sea surface, less a registered deck. NaN off a planet.</summary>
    public static double Height(Vehicle v)
    {
        if (v.Orbit.Parent is not Celestial body) return double.NaN;
        double3 cci = v.Orbit.StateVectors.PositionCci;
        double ground = Math.Max(body.MeanRadius + body.GetTerrainHeightFromDirCci(cci.Normalized()), v.PhysicsEnvironment.OceanRadius);
        return cci.Length() - ground - (Deck(v) ?? 0.0);
    }

    /// <summary>The registered "deck_m" for this craft, or null.</summary>
    public static double? Deck(Vehicle v)
    {
        foreach (var (name, provider) in Bridge.Telemetry)
        {
            if (name != "deck_m") continue;
            try { return provider(v) is JsonValue j && j.TryGetValue(out double d) ? d : null; }
            catch { return null; }
        }
        return null;
    }

    /// <summary>The whole telemetry answer for a craft.</summary>
    public static JsonObject Telemetry(Vehicle v)
    {
        var o = new JsonObject
        {
            ["craft"] = v.Id,
            ["controlled"] = ReferenceEquals(v, Program.ControlledVehicle),
            ["situation"] = v.Situation.ToString(),
            ["parent"] = (v.Orbit.Parent as Astronomical)?.Id,
            ["time_s"] = R(Universe.GetElapsedSeconds(), 1),
            ["warp"] = Universe.GetSimulationSpeed(),
            ["parts"] = v.Parts.Parts.Length,
            ["mass_kg"] = R(v.TotalMass, 1),
            ["propellant_kg"] = R(v.PropellantMass, 1),
            ["assist"] = v.FlightComputer.AttitudeMode.ToString(),
        };
        ref ManualControlInputs input = ref Inputs(v);
        o["engines_on"] = input.EngineOn;
        o["throttle"] = R(input.EngineThrottle, 3);

        if (v.Orbit.Parent is Celestial body)
        {
            doubleQuat toCcf = body.GetCci2Ccf();
            double3 posCci = v.Orbit.StateVectors.PositionCci;
            double3 pos = posCci.Transform(toCcf), vel = v.GetSurfaceVelocityCci().Transform(toCcf);
            double3 up = pos.Normalized();
            double3 north = double3.UnitZ - double3.Dot(double3.UnitZ, up) * up;
            north = north.Length() > 1e-6 ? north.Normalized() : double3.Cross(up, double3.UnitX).Normalized();
            double3 east = double3.Cross(north, up);
            double speed = vel.Length(), vn = double3.Dot(vel, north), ve = double3.Dot(vel, east), vz = double3.Dot(vel, up);
            double groundSpeed = Math.Sqrt(vn * vn + ve * ve);

            double terrain = body.GetTerrainHeightFromDirCci(posCci.Normalized());
            double ocean = v.PhysicsEnvironment.OceanRadius;
            bool overSea = ocean > body.MeanRadius + terrain;
            double? deck = Deck(v);
            o["lat"] = R(Celestial.GetLatitudeFromCcf(pos), 6);
            o["lon"] = R(Celestial.GetLongitudeFromCcf(pos), 6);
            o["altitude_m"] = R(pos.Length() - body.MeanRadius, 2);
            o["height_m"] = R(Height(v), 2);
            o["over"] = deck is > 0.0 ? "deck" : overSea ? "sea" : "ground";
            o["terrain_m"] = R(terrain, 2);
            if (deck is { } dk) o["deck_m"] = R(dk, 2);

            o["speed_ms"] = R(speed, 2);
            o["ground_speed_ms"] = R(groundSpeed, 2);
            o["climb_ms"] = R(vz, 2);
            double sos = v.PhysicsEnvironment.SpeedOfSound;
            o["mach"] = sos > 1.0 ? R(speed / sos, 3) : null;
            o["air_density"] = R(v.PhysicsEnvironment.AtmosphericDensity, 5);
            o["track_deg"] = groundSpeed > 0.5 ? R((Math.Atan2(ve, vn) * D + 360.0) % 360.0, 2) : null;
            o["flight_path_deg"] = R(Math.Asin(Math.Clamp(vz / Math.Max(speed, 1.0), -1.0, 1.0)) * D, 2);

            // attitude, the way HeadingHold reads it, so the two agree
            var (noseB, topB) = Axes(v);
            doubleQuat b2ccf = doubleQuat.Concatenate(BodyToCci(v, body), toCcf);
            double3 nose = noseB.Transform(b2ccf), top = topB.Transform(b2ccf);
            double3 pitchAxis = double3.Cross(noseB, topB).Transform(b2ccf);
            double lean = double3.Dot(up, pitchAxis);
            double phi = Math.Asin(Math.Clamp(lean, -1.0, 1.0));
            if (double3.Dot(up, top) <= 0.0) phi = (lean >= 0.0 ? Math.PI : -Math.PI) - phi;
            o["heading_deg"] = R((Math.Atan2(double3.Dot(nose, east), double3.Dot(nose, north)) * D + 360.0) % 360.0, 2);
            o["pitch_deg"] = R(Math.Asin(Math.Clamp(double3.Dot(nose, up), -1.0, 1.0)) * D, 2);
            o["bank_deg"] = R(-phi * D, 2);
            double3 rates = v.BodyRates;
            o["rates_dps"] = new JsonObject
            {
                ["pitch"] = R(double3.Dot(rates, double3.Cross(noseB, topB)) * D, 3),
                ["roll"] = R(double3.Dot(rates, noseB) * D, 3),
                ["yaw"] = R(double3.Dot(rates, topB) * D, 3),
            };
        }

        var extra = new JsonObject();
        foreach (var (name, provider) in Bridge.Telemetry)
        {
            try { if (provider(v) is { } node) extra[name] = node.DeepClone(); }
            catch (Exception e) { extra[name] = $"failed: {e.Message}"; }
        }
        if (extra.Count > 0) o["extra"] = extra;
        return o;
    }

    /// <summary>A place: "site:Name" (underscores for spaces), or "lat,lon" in degrees.</summary>
    public static (double Lat, double Lon, string Name) Place(string where)
    {
        Celestial home = Home();
        if (where.StartsWith("site:", StringComparison.OrdinalIgnoreCase))
        {
            string key = where[5..].Replace('_', ' ');
            if (home.GetLocation(key) is not { } site) throw new InvalidOperationException($"no launch site '{key}'");
            return (site.Latitude.ToDegrees(), site.Longitude.ToDegrees(), key);
        }
        string[] ll = where.Split(',');
        if (ll.Length < 2
            || !double.TryParse(ll[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
            || !double.TryParse(ll[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
            throw new ArgumentException($"a place is 'site:Name' or 'lat,lon', not '{where}'");
        return (lat, lon, where);
    }

    /// <summary>How high the Sun stands at a place on the home body, degrees (ProcAeroParts' GearScenario.Daylit).</summary>
    public static double SunDeg(double lat, double lon)
    {
        Celestial home = Home();
        double3 dir = home.GetDirCcfFromLatLon(lat, lon);
        // The Sun is at the middle of the system's frame: from the home body it lies opposite the body's own place.
        double height = double3.Dot(dir.Transform(home.GetCcf2Cce()), -home.GetPositionEcl().Normalized());
        return Math.Asin(Math.Clamp(height, -1.0, 1.0)) * D;
    }

    /// <summary>The craft's own place, as lat and lon on its parent.</summary>
    public static (double Lat, double Lon) LatLon(Vehicle v)
    {
        if (v.Orbit.Parent is not Celestial body) throw new InvalidOperationException("the craft is not near a planet");
        double3 pos = v.Orbit.StateVectors.PositionCci.Transform(body.GetCci2Ccf());
        return (Celestial.GetLatitudeFromCcf(pos), Celestial.GetLongitudeFromCcf(pos));
    }

    public static JsonNode? R(double x, int digits) => double.IsFinite(x) ? JsonValue.Create(Math.Round(x, digits)) : null;
}

/// <summary>Reading command arguments, with a clear message when one is the wrong kind.</summary>
internal static class Args
{
    public static string? Str(JsonObject a, string k) => a[k] switch
    {
        null => null,
        JsonValue v when v.TryGetValue(out string? s) => s,
        JsonNode n => n.ToJsonString(),
    };

    public static double? Num(JsonObject a, string k)
    {
        if (a[k] is not JsonValue v) return null;
        if (v.TryGetValue(out double d)) return d;
        if (v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        throw new ArgumentException($"'{k}' must be a number");
    }

    public static bool? Bool(JsonObject a, string k)
    {
        if (a[k] is not JsonValue v) return null;
        if (v.TryGetValue(out bool b)) return b;
        if (v.TryGetValue(out string? s)) return s is "1" or "true" or "on" or "yes" or "up";
        if (v.TryGetValue(out double d)) return d != 0.0;
        throw new ArgumentException($"'{k}' must be true or false");
    }
}
