using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Liftoff.MovingObjects.Player;

internal enum MO_TriggerAction
{
    Restart = 0,
    Stop = 1
}

internal enum MO_Easing
{
    Linear = 0,
    SmoothStep = 1,
    EaseIn = 2,
    EaseOut = 3,
    EaseInOut = 4
}

// Moves an object through its keyframe steps, or spins and orbits it. Where it should be is worked
// out by Motion from the seconds since it started; this puts it there on every physics step.
internal sealed class AnimationPlayer : MonoBehaviour, IMotionPlayer
{
    private Vector3 _initPosition;
    private Quaternion _initRotation;
    private Rigidbody _rigidBody;

    private Motion _motion;
    private bool _running;
    private double _startTime;
    private long _jumps;

    // The pose last given to the body, and whether it's one of this run's.
    private bool _placed;
    private Vector3 _position;
    private Quaternion _rotation;

    // A Stop trigger fired while the object was at rest: the start that follows must not undo it.
    private bool _stopped;

    public MO_AnimationOptions options;
    public List<MO_Animation> steps;
    public bool waitForTrigger;

    // Seed for options.randomizePhase. Set from the blueprint's instanceID (see Plugin.AddAnimation),
    // which is authored once and saved into the track file — so every client that loads the track
    // derives the same offset for the same object, and a spectator's scattered field of objects
    // matches the pilot's. Left 0 by the editor's scrub player, which never randomizes.
    public int phaseSeed;

    // In flight, objects start together at the end of a drone reset (MotionClock). The old editor's
    // preview copies start themselves.
    public bool startsItself = true;

    public bool WaitsForTrigger => waitForTrigger;
    public bool Running => _running;
    public double StartTime => _startTime;
    public long Jumps => _jumps;

    private void Start()
    {
        EnsureInitialized();

        if (startsItself && !waitForTrigger && !_running)
            Begin(Time.timeAsDouble);
    }

    // Idempotent one-time setup (kinematic body, initial pose). Whatever needs it first calls it: a
    // reset, a trigger or the editor's scrubber can all come before Unity calls Start.
    private void EnsureInitialized()
    {
        if (_rigidBody != null)
            return;

        _initPosition = transform.position;
        _initRotation = transform.rotation;

        _rigidBody = gameObject.AddComponent<Rigidbody>();
        _rigidBody.isKinematic = true;
    }

    private Motion BuildMotion(MotionSettings settings)
    {
        var motionSteps = (steps ?? new List<MO_Animation>()).Where(step => step != null).Select(step => new MotionStep
        {
            Pose = PoseOf(Finite(step.position), Quaternion.Euler(Finite(step.rotation))),
            Time = step.time,
            Delay = step.delay
        }).ToList();
        return new Motion(PoseOf(_initPosition, _initRotation), motionSteps, settings, phaseSeed);
    }

    private MotionSettings Settings()
    {
        return new MotionSettings
        {
            Warmup = options.animationWarmupDelay,
            Repeats = options.animationRepeats,
            Easing = options.easingMode,
            PingPong = options.pingPong,
            TeleportToStart = options.teleportToStart,
            PhaseOffset = options.phaseOffset,
            RandomizePhase = options.randomizePhase,
            Spinner = options.spinnerEnabled,
            SpinAxis = MotionVector.Of(options.spinAxis.x, options.spinAxis.y, options.spinAxis.z),
            SpinSpeed = options.spinSpeed,
            Orbit = options.orbitEnabled,
            OrbitAxis = MotionVector.Of(options.orbitAxis.x, options.orbitAxis.y, options.orbitAxis.z),
            OrbitRadius = options.orbitRadius,
            OrbitSpeed = options.orbitSpeed,
            OrbitFacePath = options.orbitFacePath
        };
    }

    // Editor timeline scrubber: pose the object at a normalized [0,1] point along one pass of its
    // steps, so a mapper can find the exact frame a platform blocks a gap.
    public void SampleAt(float normalizedTime)
    {
        EnsureInitialized();
        var pass = BuildMotion(new MotionSettings { Easing = options.easingMode, Repeats = 1 });
        var pose = pass.Sample(Mathf.Clamp01(normalizedTime) * pass.LoopDuration, out _);
        _rigidBody.MovePosition(PositionOf(pose));
        _rigidBody.MoveRotation(RotationOf(pose));
    }

    // Back to the placed pose, and hold there.
    public void Rest()
    {
        EnsureInitialized();
        _running = false;
        _stopped = false;
        Snap();
    }

    // From the placed pose, with the clock at 0 at startTime.
    public void Begin(double startTime)
    {
        EnsureInitialized();
        if (_stopped)
            return;

        _motion = BuildMotion(Settings());
        Snap();
        _startTime = startTime;
        _jumps = 0;
        _running = true;
    }

    public void Trigger()
    {
        switch ((MO_TriggerAction)options.triggerAction)
        {
            case MO_TriggerAction.Stop:
                // Halt where it is, without going back to the start pose, until the next reset.
                _running = false;
                _stopped = true;
                break;
            default: // Restart (also covers any unknown value)
                _stopped = false;
                Begin(Time.timeAsDouble);
                break;
        }
    }

    private void FixedUpdate()
    {
        if (!_running || _rigidBody == null)
            return;

        // Where it is at the end of this physics step.
        var pose = _motion.Sample(Time.fixedTimeAsDouble + Time.fixedDeltaTime - _startTime, out var jumps);
        var position = PositionOf(pose);
        var rotation = RotationOf(pose);

        // Moved, so the body has a speed and pushes a drone it meets; except the first time and when
        // it jumps, where it's put straight there. Moving it across a jump would have it sweep the
        // whole way in one step, and fling whatever it met at the far end.
        if (!_placed || jumps != _jumps)
        {
            _rigidBody.position = position;
            _rigidBody.rotation = rotation;
        }
        else if (!position.Equals(_position) || !rotation.Equals(_rotation))
        {
            _rigidBody.MovePosition(position);
            _rigidBody.MoveRotation(rotation);
        }

        _placed = true;
        _jumps = jumps;
        _position = position;
        _rotation = rotation;
    }

    // Snap the transform directly, not just the rigidbody. Setting position/rotation on a kinematic
    // Rigidbody is deferred to the next physics step, so anything reading the transform this frame
    // would still see the old pose.
    private void Snap()
    {
        _placed = false;
        transform.SetPositionAndRotation(_initPosition, _initRotation);
        _rigidBody.position = _initPosition;
        _rigidBody.rotation = _initRotation;
    }

    public void OnDestroy()
    {
        if (_rigidBody == null)
            return;
        _running = false;
        Snap();
        Destroy(_rigidBody);
    }

    private static Vector3 Finite(SerializableVector3 v)
    {
        return new Vector3((float)Motion.Finite(v.x), (float)Motion.Finite(v.y), (float)Motion.Finite(v.z));
    }

    private static MotionPose PoseOf(Vector3 position, Quaternion rotation)
    {
        return new MotionPose(position.x, position.y, position.z, rotation.x, rotation.y, rotation.z, rotation.w);
    }

    private static Vector3 PositionOf(MotionPose pose)
    {
        return new Vector3((float)pose.X, (float)pose.Y, (float)pose.Z);
    }

    private static Quaternion RotationOf(MotionPose pose)
    {
        return new Quaternion((float)pose.Qx, (float)pose.Qy, (float)pose.Qz, (float)pose.Qw);
    }
}
