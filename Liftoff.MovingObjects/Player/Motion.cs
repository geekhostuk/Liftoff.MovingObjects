using System;
using System.Collections.Generic;
using Liftoff.MovingObjects.Utils;

namespace Liftoff.MovingObjects.Player;

// Where a moving object is, worked out from the time alone.
//
// Up to 1.4.0 each player added up frame times as it went, and every timed step ended a frame or so
// late. The lost time never came back, so an object drifted from its authored loop, by an amount
// that depended on the frame rate. Here the pose is a function of the seconds since the motion
// started: the same at any frame rate, on every PC, however long the flight.
//
// The rules, with t the seconds since the start:
//   1. While t is under the phase offset (or its randomized share): the placed pose.
//   2. One loop is the outbound pass, then the return pass when ping-pong is on and there are at
//      least two steps.
//   3. Every outbound pass begins with the warmup wait.
//   4. A step is a jump when its time is 0 or less, or when it's the first outbound step and
//      "teleport to start" is on. It takes no time, and its delay is ignored.
//   5. Any other step waits for its delay, then moves for its time.
//   6. The return pass visits the steps before the last one, backwards, each with the time and delay
//      of the outbound hop it undoes.
//   7. The first loop starts from the placed pose, the others from where the last loop ended.
//   8. At the exact end of a wait or a move, what comes next applies: a jump due then has happened.
//   9. Repeats 0 is endless. After that many loops: the end pose. Below 0: it never moves.
//  10. A loop that takes no time rests at its end pose.
//  11. Spin and orbit turn by speed * (t - phase).
//  12. A number that isn't finite counts as 0.
//
// Pure C#, with no Unity or game type, so tools/MotionCheck runs it without the game. The JMT Track
// Builder's preview (src/sim/moSim.ts) follows the same rules, and both are checked against the same
// tools/MotionCheck/motion_cases.json: change them together. Settings are floats, as the game reads
// them from the track; the time and the sums are doubles, so two hours in, nothing has drifted.
internal sealed class Motion
{
    private struct Segment
    {
        public double Start;
        public double Duration; // 0 for a jump
        public MotionPose To;
    }

    private readonly MotionPose _init;
    private readonly MotionPose _end;
    private readonly MotionSettings _settings;
    private readonly Segment[] _segments; // one loop; a wait is the gap before the next segment
    private readonly double _loop;
    private readonly int _jumpsPerLoop;

    public Motion(MotionPose init, IReadOnlyList<MotionStep> steps, MotionSettings settings, int seed)
    {
        _init = init;
        _settings = settings;

        var phase = Math.Max(0.0, Finite(settings.PhaseOffset));
        Phase = settings.RandomizePhase ? phase * MoHash.Unit(seed) : phase;

        var segments = new List<Segment>();
        var at = Math.Max(0.0, Finite(settings.Warmup));
        for (var i = 0; i < steps.Count; i++)
            Add(segments, ref at, steps[i].Pose, steps[i].Time, steps[i].Delay, i == 0 && settings.TeleportToStart);
        if (settings.PingPong)
            for (var i = steps.Count - 2; i >= 0; i--)
                Add(segments, ref at, steps[i].Pose, steps[i + 1].Time, steps[i + 1].Delay, false);

        _segments = segments.ToArray();
        _loop = segments.Count == 0 ? 0.0 : at;
        _end = segments.Count == 0 ? init : segments[segments.Count - 1].To;
        foreach (var segment in segments)
            if (segment.Duration <= 0.0)
                _jumpsPerLoop++;
    }

    // Seconds before the motion begins.
    public double Phase { get; }

    // Seconds one loop takes; 0 when there are no steps, or none that take time.
    public double LoopDuration => _loop;

    private static void Add(List<Segment> segments, ref double at, MotionPose to, float time, float delay, bool jump)
    {
        var duration = Finite(time);
        if (jump || duration <= 0.0)
        {
            segments.Add(new Segment { Start = at, Duration = 0.0, To = to });
            return;
        }

        at += Math.Max(0.0, Finite(delay));
        segments.Add(new Segment { Start = at, Duration = duration, To = to });
        at += duration;
    }

    // The pose at t, and how many jumps have happened by then. A caller that sees the count change
    // since it last asked must place the object there, not move it: the way between isn't travelled.
    public MotionPose Sample(double t, out long jumps)
    {
        jumps = 0;
        if (!(t >= Phase))
            return _init;
        t -= Phase;

        if (_settings.Spinner || _settings.Orbit)
            return Turned(t);

        if (_segments.Length == 0 || _settings.Repeats < 0)
            return _init;
        if (_loop <= 0.0)
        {
            jumps = _jumpsPerLoop;
            return _end;
        }

        var loop = Math.Floor(t / _loop);
        if (_settings.Repeats > 0 && loop >= _settings.Repeats)
        {
            jumps = (long)_settings.Repeats * _jumpsPerLoop;
            return _end;
        }

        jumps = (long)loop * _jumpsPerLoop;
        var from = loop > 0.0 ? _end : _init;
        t -= loop * _loop;
        foreach (var segment in _segments)
        {
            if (t < segment.Start)
                return from;
            if (segment.Duration <= 0.0)
                jumps++;
            else if (t < segment.Start + segment.Duration)
                return MotionPose.Lerp(from, segment.To, Ease(_settings.Easing, (t - segment.Start) / segment.Duration));
            from = segment.To;
        }

        return from;
    }

    // Spin and orbit: endless, and neither uses the steps.
    private MotionPose Turned(double t)
    {
        var pose = _init;

        // Revolve about a centre placed so the authored position is a point on the circle (angle 0 is
        // the placed pose, so nothing jumps at the start).
        if (_settings.Orbit)
        {
            var axis = _settings.OrbitAxis.UnitOr(MotionVector.Up);
            var radial = MotionVector.Cross(axis, MotionVector.Up);
            if (radial.LengthSquared < 1e-6)
                radial = MotionVector.Cross(axis, MotionVector.Right);
            var arm = radial.UnitOr(MotionVector.Right).Times(Finite(_settings.OrbitRadius));
            var offset = MotionPose.Turn(axis, Finite(_settings.OrbitSpeed) * t).Rotate(arm);
            pose.X = _init.X - arm.X + offset.X;
            pose.Y = _init.Y - arm.Y + offset.Y;
            pose.Z = _init.Z - arm.Z + offset.Z;

            if (_settings.OrbitFacePath)
            {
                var tangent = MotionVector.Cross(axis, offset);
                if (tangent.LengthSquared > 1e-6)
                    pose = pose.Facing(tangent.UnitOr(MotionVector.Right), axis);
            }
        }

        // The spinner goes on top of whatever rotation the orbit made.
        if (_settings.Spinner)
            pose = pose.Turned(MotionPose.Turn(_settings.SpinAxis.UnitOr(MotionVector.Up), Finite(_settings.SpinSpeed) * t));

        return pose;
    }

    // Remap a 0..1 parameter through the selected easing curve (MO_Easing). Linear, the default 0, is
    // a no-op.
    internal static double Ease(int mode, double t)
    {
        switch (mode)
        {
            case 1: // SmoothStep
                return t * t * (3.0 - 2.0 * t);
            case 2: // EaseIn
                return t * t;
            case 3: // EaseOut
                return t * (2.0 - t);
            case 4: // EaseInOut
                return t < 0.5 ? 2.0 * t * t : -1.0 + (4.0 - 2.0 * t) * t;
            default:
                return t;
        }
    }

    internal static double Finite(float value) => float.IsNaN(value) || float.IsInfinity(value) ? 0.0 : value;

    // What a physics object is doing t seconds after its start: which drop it's on (0 is the first),
    // or -1 while it's held at its placed pose. A warmup once, then a delay and a drop for each cycle.
    // Without a time it drops once and is never put back; one that waits for a trigger drops once for
    // each time it's triggered.
    internal static long PhysicsDrop(double t, float warmup, float delay, float time, bool once)
    {
        t -= Math.Max(0.0, Finite(warmup));
        var wait = Math.Max(0.0, Finite(delay));
        if (!(t >= wait))
            return -1;

        var length = Finite(time);
        if (length <= 0.0)
            return 0;

        var cycle = Math.Floor(t / (wait + length));
        if (once && cycle > 0.0)
            return -1;
        return t - cycle * (wait + length) >= wait ? (long)cycle : -1;
    }
}

// What a track says about an object's motion, apart from its steps.
internal struct MotionSettings
{
    public float Warmup;
    public int Repeats;
    public int Easing;
    public bool PingPong;
    public bool TeleportToStart;
    public float PhaseOffset;
    public bool RandomizePhase;
    public bool Spinner;
    public MotionVector SpinAxis;
    public float SpinSpeed;
    public bool Orbit;
    public MotionVector OrbitAxis;
    public float OrbitRadius;
    public float OrbitSpeed;
    public bool OrbitFacePath;
}

internal struct MotionStep
{
    public MotionPose Pose;
    public float Time;
    public float Delay;
}

internal struct MotionVector
{
    public double X;
    public double Y;
    public double Z;

    public static readonly MotionVector Up = new MotionVector(0, 1, 0);
    public static readonly MotionVector Right = new MotionVector(1, 0, 0);

    public MotionVector(double x, double y, double z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    // From a track's numbers: whatever isn't finite is 0.
    public static MotionVector Of(float x, float y, float z) =>
        new MotionVector(Motion.Finite(x), Motion.Finite(y), Motion.Finite(z));

    public double LengthSquared => X * X + Y * Y + Z * Z;

    public MotionVector Times(double k) => new MotionVector(X * k, Y * k, Z * k);

    public MotionVector UnitOr(MotionVector fallback) =>
        LengthSquared < 1e-6 ? fallback : Times(1.0 / Math.Sqrt(LengthSquared));

    public static MotionVector Cross(MotionVector a, MotionVector b) =>
        new MotionVector(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}

// A position and a rotation (a quaternion, in Unity's convention).
internal struct MotionPose
{
    public double X;
    public double Y;
    public double Z;
    public double Qx;
    public double Qy;
    public double Qz;
    public double Qw;

    public MotionPose(double x, double y, double z, double qx, double qy, double qz, double qw)
    {
        X = x;
        Y = y;
        Z = z;
        Qx = qx;
        Qy = qy;
        Qz = qz;
        Qw = qw;
    }

    // Position in a straight line; rotation the short way round, as Quaternion.Lerp does. The dot
    // product is a float, as Unity's is: on a half turn it's all but zero, and its sign picks which
    // way the object goes.
    public static MotionPose Lerp(MotionPose a, MotionPose b, double k)
    {
        k = Math.Min(1.0, Math.Max(0.0, k));
        var sign = (float)(a.Qx * b.Qx + a.Qy * b.Qy + a.Qz * b.Qz + a.Qw * b.Qw) < 0f ? -1.0 : 1.0;
        var x = a.Qx + (sign * b.Qx - a.Qx) * k;
        var y = a.Qy + (sign * b.Qy - a.Qy) * k;
        var z = a.Qz + (sign * b.Qz - a.Qz) * k;
        var w = a.Qw + (sign * b.Qw - a.Qw) * k;
        var length = Math.Sqrt(x * x + y * y + z * z + w * w);
        if (length <= 0.0)
            length = 1.0;
        return new MotionPose(
            a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k, a.Z + (b.Z - a.Z) * k,
            x / length, y / length, z / length, w / length);
    }

    // The rotation of so many degrees about a unit axis (Quaternion.AngleAxis), with no position.
    public static MotionPose Turn(MotionVector axis, double degrees)
    {
        var half = degrees % 720.0 * Math.PI / 360.0;
        var s = Math.Sin(half);
        return new MotionPose(0, 0, 0, axis.X * s, axis.Y * s, axis.Z * s, Math.Cos(half));
    }

    // This pose, turned further about its own axes (Unity's rotation * turn).
    public MotionPose Turned(MotionPose turn) => new MotionPose(X, Y, Z,
        Qw * turn.Qx + Qx * turn.Qw + Qy * turn.Qz - Qz * turn.Qy,
        Qw * turn.Qy - Qx * turn.Qz + Qy * turn.Qw + Qz * turn.Qx,
        Qw * turn.Qz + Qx * turn.Qy - Qy * turn.Qx + Qz * turn.Qw,
        Qw * turn.Qw - Qx * turn.Qx - Qy * turn.Qy - Qz * turn.Qz);

    public MotionVector Rotate(MotionVector v)
    {
        var u = new MotionVector(Qx, Qy, Qz);
        var twice = MotionVector.Cross(u, v).Times(2.0);
        var more = MotionVector.Cross(u, twice);
        return new MotionVector(v.X + Qw * twice.X + more.X, v.Y + Qw * twice.Y + more.Y, v.Z + Qw * twice.Z + more.Z);
    }

    // This position, looking along a direction with a given up, both units and square to each other
    // (Quaternion.LookRotation).
    public MotionPose Facing(MotionVector forward, MotionVector up)
    {
        var right = MotionVector.Cross(up, forward);
        double x, y, z, w;
        var trace = right.X + up.Y + forward.Z;
        if (trace > 0.0)
        {
            var s = Math.Sqrt(trace + 1.0) * 2.0;
            x = (up.Z - forward.Y) / s;
            y = (forward.X - right.Z) / s;
            z = (right.Y - up.X) / s;
            w = 0.25 * s;
        }
        else if (right.X > up.Y && right.X > forward.Z)
        {
            var s = Math.Sqrt(1.0 + right.X - up.Y - forward.Z) * 2.0;
            x = 0.25 * s;
            y = (up.X + right.Y) / s;
            z = (forward.X + right.Z) / s;
            w = (up.Z - forward.Y) / s;
        }
        else if (up.Y > forward.Z)
        {
            var s = Math.Sqrt(1.0 + up.Y - right.X - forward.Z) * 2.0;
            x = (up.X + right.Y) / s;
            y = 0.25 * s;
            z = (forward.Y + up.Z) / s;
            w = (forward.X - right.Z) / s;
        }
        else
        {
            var s = Math.Sqrt(1.0 + forward.Z - right.X - up.Y) * 2.0;
            x = (forward.X + right.Z) / s;
            y = (forward.Y + up.Z) / s;
            z = 0.25 * s;
            w = (right.Y - up.X) / s;
        }

        return new MotionPose(X, Y, Z, x, y, z, w);
    }
}
