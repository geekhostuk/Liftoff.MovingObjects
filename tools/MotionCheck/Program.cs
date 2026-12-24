using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Liftoff.MovingObjects;
using Liftoff.MovingObjects.Player;
using Liftoff.MovingObjects.Utils;

// The mod's rules, run without the game:
//
//   dotnet run --project tools/MotionCheck
//
// Where a moving object is at a given time, when a physics object is loose, the order of a track's
// items and the seed of each, against motion_cases.json; simulated passes through a trigger; and which
// parts of a group kill. It can't check what Unity does with the poses: fly a change to the players.
internal static class Program
{
    private const double Tolerance = 1e-4;

    private static int _checks;
    private static int _failures;

    private static int Main()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "motion_cases.json");
        using var cases = JsonDocument.Parse(File.ReadAllText(path));
        var root = cases.RootElement;

        foreach (var c in root.GetProperty("motion").EnumerateArray())
            CheckMotion(c);
        foreach (var c in root.GetProperty("physics").EnumerateArray())
            CheckPhysics(c);
        foreach (var c in root.GetProperty("order").EnumerateArray())
            CheckOrder(c);
        foreach (var c in root.GetProperty("seeds").EnumerateArray())
            CheckSeed(c);
        TriggerPasses.Run();
        HazardCases.Run();

        Console.WriteLine(_failures == 0
            ? $"MotionCheck: all {_checks} checks pass"
            : $"MotionCheck: {_failures} of {_checks} checks FAILED");
        return _failures == 0 ? 0 : 1;
    }

    internal static void Check(bool ok, string what)
    {
        _checks++;
        if (ok)
            return;
        _failures++;
        Console.WriteLine($"  FAILED: {what}");
    }

    // ── motion_cases.json ──────────────────────────────────────────────────

    // A number as the game reads it from a track: a float, which can be NaN or infinite.
    private static float Number(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Number => (float)e.GetDouble(),
        JsonValueKind.String => float.Parse(e.GetString()!, CultureInfo.InvariantCulture),
        _ => 0f
    };

    private static float Get(JsonElement o, string name) => o.TryGetProperty(name, out var e) ? Number(e) : 0f;

    private static bool Flag(JsonElement o, string name) => o.TryGetProperty(name, out var e) && e.GetBoolean();

    private static float[] Triple(JsonElement o, string name) =>
        o.TryGetProperty(name, out var e) ? e.EnumerateArray().Select(Number).ToArray() : new float[3];

    private static MotionVector Vector(JsonElement o, string name)
    {
        var v = Triple(o, name);
        return MotionVector.Of(v[0], v[1], v[2]);
    }

    // A pose from a position and Unity's Euler angles, as Quaternion.Euler makes it: z, then x, then
    // y, from half angles in floats. In flight the plugin has Unity do this.
    private static MotionPose Pose(JsonElement o)
    {
        var p = Vector(o, "p");
        var r = Vector(o, "r");

        static MotionPose About(double x, double y, double z, double degrees)
        {
            var half = (float)(degrees * Math.PI / 180.0) * 0.5;
            var s = (float)Math.Sin(half);
            return new MotionPose(0, 0, 0, x * s, y * s, z * s, (float)Math.Cos(half));
        }

        var q = About(0, 1, 0, r.Y).Turned(About(1, 0, 0, r.X)).Turned(About(0, 0, 1, r.Z));
        return new MotionPose(p.X, p.Y, p.Z, q.Qx, q.Qy, q.Qz, q.Qw);
    }

    private static void CheckMotion(JsonElement c)
    {
        var name = c.GetProperty("name").GetString();
        var o = c.GetProperty("options");
        var settings = new MotionSettings
        {
            Warmup = Get(o, "animationWarmupDelay"),
            Repeats = (int)Get(o, "animationRepeats"),
            Easing = (int)Get(o, "easingMode"),
            PingPong = Flag(o, "pingPong"),
            TeleportToStart = Flag(o, "teleportToStart"),
            PhaseOffset = Get(o, "phaseOffset"),
            RandomizePhase = Flag(o, "randomizePhase"),
            Spinner = Flag(o, "spinnerEnabled"),
            SpinAxis = Vector(o, "spinAxis"),
            SpinSpeed = Get(o, "spinSpeed"),
            Orbit = Flag(o, "orbitEnabled"),
            OrbitAxis = Vector(o, "orbitAxis"),
            OrbitRadius = Get(o, "orbitRadius"),
            OrbitSpeed = Get(o, "orbitSpeed"),
            OrbitFacePath = Flag(o, "orbitFacePath")
        };
        var steps = c.GetProperty("steps").EnumerateArray()
            .Select(s => new MotionStep { Pose = Pose(s), Time = Get(s, "time"), Delay = Get(s, "delay") }).ToList();
        var init = c.TryGetProperty("init", out var i) ? Pose(i) : new MotionPose(0, 0, 0, 0, 0, 0, 1);
        var motion = new Motion(init, steps, settings, c.TryGetProperty("seed", out var seed) ? seed.GetInt32() : 0);

        foreach (var e in c.GetProperty("expect").EnumerateArray())
        {
            var t = e.GetProperty("t").GetDouble();
            var pose = motion.Sample(t, out var jumps);
            var p = Vector(e, "p");
            Check(Math.Abs(pose.X - p.X) < Tolerance && Math.Abs(pose.Y - p.Y) < Tolerance && Math.Abs(pose.Z - p.Z) < Tolerance,
                $"{name}: at {t} s it's at ({pose.X:0.####}, {pose.Y:0.####}, {pose.Z:0.####}), not ({p.X}, {p.Y}, {p.Z})");
            Check(jumps == e.GetProperty("jumps").GetInt64(), $"{name}: {jumps} jumps at {t} s, not {e.GetProperty("jumps")}");

            double[] q = null;
            if (e.TryGetProperty("q", out var raw))
                q = raw.EnumerateArray().Select(v => v.GetDouble()).ToArray();
            else if (e.TryGetProperty("r", out _))
            {
                var want = Pose(e);
                q = new[] { want.Qx, want.Qy, want.Qz, want.Qw };
            }

            if (q == null)
                continue;
            // q and -q are the same rotation.
            var got = new[] { pose.Qx, pose.Qy, pose.Qz, pose.Qw };
            var off = Math.Min(got.Zip(q, (a, b) => Math.Abs(a - b)).Max(), got.Zip(q, (a, b) => Math.Abs(a + b)).Max());
            Check(off < Tolerance, $"{name}: at {t} s it's turned ({string.Join(", ", got.Select(v => v.ToString("0.####")))}), "
                                   + $"not ({string.Join(", ", q.Select(v => v.ToString("0.####")))})");
        }
    }

    private static void CheckPhysics(JsonElement c)
    {
        foreach (var e in c.GetProperty("expect").EnumerateArray())
        {
            var t = e[0].GetDouble();
            var drop = Motion.PhysicsDrop(t, Get(c, "warmup"), Get(c, "delay"), Get(c, "time"), Flag(c, "once"));
            Check(drop == e[1].GetInt64(), $"{c.GetProperty("name")}: drop {drop} at {t} s, not {e[1]}");
        }
    }

    private static void CheckOrder(JsonElement c)
    {
        var items = c.GetProperty("items").EnumerateArray().ToList();
        // Whatever order they're found in.
        for (var turn = 0; turn < items.Count; turn++)
        {
            var got = items.Skip(turn).Concat(items.Take(turn)).OrderBy(e =>
            {
                var p = Triple(e, "p");
                return new TrackOrder(e.GetProperty("id").GetString(), p[0], p[1], p[2], e.GetProperty("item").GetString());
            }).Select(e => e.GetProperty("key").GetString());
            var want = c.GetProperty("expect").EnumerateArray().Select(e => e.GetString());
            Check(string.Join(" ", got) == string.Join(" ", want), $"{c.GetProperty("name")}: {string.Join(" ", got)}");
        }
    }

    private static void CheckSeed(JsonElement c)
    {
        var p = Triple(c, "p");
        var seed = MoHash.Seed(c.GetProperty("id").GetString(), p[0], p[1], p[2]);
        Check(seed == c.GetProperty("seed").GetInt32(), $"seed of '{c.GetProperty("id")}' at ({string.Join(", ", p)}): {seed}, not {c.GetProperty("seed")}");
    }
}

// Which item of a group kills, and once for each hit.
internal static class HazardCases
{
    public static void Run()
    {
        void Placed(bool kills, bool carried, bool rootKills, HazardRules.Place want, string what)
        {
            var got = HazardRules.PlaceFor(kills, carried, rootKills);
            Program.Check(got == want, $"{what}: {got}, not {want}");
        }
        Placed(true, false, false, HazardRules.Place.Item, "a hazard on its own, a group's root, or in a group that doesn't move");
        Placed(true, true, false, HazardRules.Place.Root, "a hazard its group carries");
        Placed(true, true, true, HazardRules.Place.None, "a hazard carried by a root that kills with all of it");
        Placed(false, true, false, HazardRules.Place.None, "a harmless item in a group");
        Placed(false, true, true, HazardRules.Place.None, "a harmless item under a root that kills");
        Placed(false, false, false, HazardRules.Place.None, "a harmless item on its own");

        Program.Check(HazardRules.TriggerKills(true, false), "a hazard's own trigger doesn't kill");
        Program.Check(!HazardRules.TriggerKills(true, true), "the opening of a kill gate kills");
        Program.Check(!HazardRules.TriggerKills(false, false), "a harmless item's trigger kills");
        Program.Check(!HazardRules.TriggerKills(false, true), "a harmless checkpoint's opening kills");
        Program.Check(HazardRules.EntryKills(false, false), "with only triggers that kill, coming into one doesn't");
        Program.Check(HazardRules.EntryKills(true, true), "coming into one that kills doesn't");
        Program.Check(!HazardRules.EntryKills(true, false), "coming into another one kills");

        // Five colliders hit at once, and the drone lies against it for ten seconds.
        var hit = new HazardHit();
        var kills = 0;
        for (var part = 0; part < 5; part++)
            if (hit.Touch(3.0))
                kills++;
        for (var t = 3.01; t < 13.0; t += 0.01)
            if (hit.Touch(t))
                kills++;
        Program.Check(kills == 1, $"{kills} kills for one hit");
        Program.Check(!hit.Touch(13.0 + HazardHit.Apart / 2), "a bounce is another hit");
        Program.Check(hit.Touch(15.0), "a second hit doesn't kill");
        hit.Reset();
        Program.Check(hit.Touch(15.01), "a new drone's first touch doesn't kill");
        Program.Check(new HazardHit().Touch(0.0), "a touch at the very start doesn't kill");
    }
}

// A drone flown through a trigger, a physics step at a time, as Unity and TriggerBehavior see it: each
// of its colliders raises an enter when it starts to overlap, and the path of its middle is swept.
internal static class TriggerPasses
{
    // Colliders along the way it flies: a body and arms, metres from its middle, each 4 cm across.
    private static readonly double[] Parts = { -0.12, -0.05, 0.0, 0.07, 0.12 };
    private const double PartRadius = 0.02;
    private const double Reach = 0.14;

    public static void Run()
    {
        var oldRuleRefired = 0;
        foreach (var thickness in new[] { 0.02, 0.1, 0.5, 5.0 })
        foreach (var step in new[] { 0.0025, 0.01, 0.02 })
        foreach (var speed in new[] { 1.0, 2.5, 5.0, 8.0, 13.0, 21.0, 34.0, 60.0 })
        for (var offset = 0.0; offset < 1.0; offset += 0.093)
        {
            var start = -3.0 - offset * speed * step;
            var what = $"{speed} m/s through {thickness} m, {step} s steps, offset {offset:0.###}";

            var one = Fly(thickness, step, start, _ => speed, 3.0 + thickness, false);
            Program.Check(one == 1, $"{one} firings for one pass: {what}");

            // Through, out the far side by a metre and a half, and back.
            var turned = false;
            var two = Fly(thickness, step, start, x =>
            {
                turned |= x > thickness + 1.5;
                return turned ? -speed : speed;
            }, double.PositiveInfinity, false);
            Program.Check(two == 2, $"{two} firings for a pass and a second one back: {what}");

            if (Fly(thickness, step, start, _ => speed, 3.0 + thickness, true) > 1)
                oldRuleRefired++;
        }

        // The simulation has to be able to show the fault this is for.
        Program.Check(oldRuleRefired > 0, "1.4.0's rule never fired twice, so these passes prove nothing");

        // Hanging about in the opening is one pass, however long, until it has left.
        var hover = 0.0;
        var hovered = Fly(0.1, 0.01, -1.0, x =>
        {
            hover += 0.01;
            return hover < 1.05 ? 1.0 : hover < 6.0 ? (Math.Sin(hover * 30.0) > 0 ? 1.0 : -1.0) : 2.0;
        }, 3.0, false);
        Program.Check(hovered == 1, $"{hovered} firings for one long hover in the trigger");
    }

    // Times it fires. The trigger is from 0 to its thickness; the flight ends past `until`, or back
    // before the start.
    private static int Fly(double thickness, double step, double x, Func<double, double> speed, double until, bool oldRule)
    {
        var gate = new TriggerGate();
        var fired = 0;
        var previous = x;
        var inside = new bool[Parts.Length];
        var first = x;

        // 1.4.0's own state.
        var triggered = false;
        var swept = false;

        for (var n = 1; n < 200000; n++)
        {
            // FixedUpdate: the stretch from the last step's position to this one's.
            var crossed = previous < 0.0 && x >= 0.0 || previous > thickness && x <= thickness;
            if (oldRule)
            {
                if (swept)
                    triggered = swept = false;
                if (!triggered && crossed)
                {
                    triggered = swept = true;
                    fired++;
                }
            }
            else if (!gate.Armed)
                gate.Observe(x < 0.0 ? -x : x > thickness ? x - thickness : 0.0, Reach);
            else if (crossed)
            {
                gate.Fire();
                fired++;
            }

            // The physics step: move, then tell of what came in and what left.
            previous = x;
            x += speed(x) * step;
            for (var i = 0; i < Parts.Length; i++)
            {
                var overlaps = x + Parts[i] + PartRadius >= 0.0 && x + Parts[i] - PartRadius <= thickness;
                if (overlaps && !inside[i] && (oldRule ? !triggered : gate.Armed))
                {
                    triggered = true;
                    gate.Fire();
                    fired++;
                }
                else if (!overlaps && inside[i])
                    triggered = false;
                inside[i] = overlaps;
            }

            if (x > until || x < first - 1.0)
                break;
        }

        return fired;
    }
}
