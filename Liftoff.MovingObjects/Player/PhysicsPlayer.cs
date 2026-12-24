using UnityEngine;

namespace Liftoff.MovingObjects.Player;

// Drops or launches an object under physics, and puts it back. When it's held and when it's loose is
// worked out by Motion.PhysicsDrop from the seconds since it started; what it does while loose is the
// game's physics.
internal sealed class PhysicsPlayer : MonoBehaviour, IMotionPlayer
{
    private Vector3 _initPosition;
    private Quaternion _initRotation;
    private Rigidbody _rigidBody;

    private bool _running;
    private double _startTime;
    private long _drop = -1; // the drop it's on, -1 while it's held

    public MO_AnimationOptions options;
    public bool waitForTrigger;

    // As AnimationPlayer's.
    public bool startsItself = true;

    public bool WaitsForTrigger => waitForTrigger;
    public bool Running => _running;
    public double StartTime => _startTime;
    public long Drop => _drop;

    private void Start()
    {
        EnsureInitialized();

        if (startsItself && !waitForTrigger && !_running)
            Begin(Time.timeAsDouble);
    }

    // Idempotent: a reset or a trigger can come before Unity calls Start.
    private void EnsureInitialized()
    {
        if (_rigidBody != null)
            return;

        _initPosition = transform.position;
        _initRotation = transform.rotation;

        _rigidBody = gameObject.AddComponent<Rigidbody>();
        // mass defaults to float.MaxValue so the drone can't shove the object; an author-set mass
        // (> 0) opts into a movable body.
        _rigidBody.mass = options.mass > 0 ? options.mass : float.MaxValue;
        _rigidBody.isKinematic = true;

        // Drag overrides only apply when set (> 0) so Unity's defaults (0 linear, 0.05 angular)
        // are preserved for existing maps.
        if (options.linearDrag > 0)
            _rigidBody.drag = options.linearDrag;
        if (options.angularDrag > 0)
            _rigidBody.angularDrag = options.angularDrag;

        // When overriding gravity we drive it ourselves in FixedUpdate (see below) so a scale of
        // 0 (float in place), < 1 (floaty), > 1 (heavy) or < 0 (anti-gravity) all work.
        if (options.overrideGravity)
            _rigidBody.useGravity = false;
    }

    private void FixedUpdate()
    {
        if (_rigidBody == null)
            return;

        if (_running)
        {
            var drop = Motion.PhysicsDrop(Time.fixedTimeAsDouble - _startTime, options.simulatePhysicsWarmupDelay,
                options.simulatePhysicsDelay, options.simulatePhysicsTime, waitForTrigger);
            if (drop != _drop)
            {
                PutBack();
                _drop = drop;
                if (drop >= 0)
                {
                    _rigidBody.isKinematic = false;
                    ApplyLaunch();
                }
            }
        }

        // Acceleration mode is mass-independent, so custom gravity still works with the huge
        // default mass.
        if (options.overrideGravity && !_rigidBody.isKinematic)
            _rigidBody.AddForce(Physics.gravity * options.gravityScale, ForceMode.Acceleration);
    }

    // Applied the instant the body goes dynamic (forces are ignored while kinematic). Both vectors
    // are in the object's local space, so a launch "up" or "forward" tracks the object's rotation: the
    // placed one, which it was just put back to.
    private void ApplyLaunch()
    {
        var impulse = ToVector3(options.launchImpulse);
        if (impulse.sqrMagnitude > 1e-6f)
            _rigidBody.AddForce(_initRotation * impulse, ForceMode.Impulse);

        var torque = ToVector3(options.launchTorque);
        if (torque.sqrMagnitude > 1e-6f)
            _rigidBody.AddTorque(_initRotation * torque, ForceMode.Impulse);
    }

    private static Vector3 ToVector3(SerializableVector3 v)
    {
        return new Vector3(v.x, v.y, v.z);
    }

    private void PutBack()
    {
        // A kinematic body has no speed to set: Unity warns about trying.
        if (!_rigidBody.isKinematic)
        {
            _rigidBody.velocity = Vector3.zero;
            _rigidBody.angularVelocity = Vector3.zero;
            _rigidBody.isKinematic = true;
        }

        _drop = -1;
        transform.SetPositionAndRotation(_initPosition, _initRotation);
        _rigidBody.position = _initPosition;
        _rigidBody.rotation = _initRotation;
    }

    // Back to the placed pose, and hold there.
    public void Rest()
    {
        EnsureInitialized();
        _running = false;
        PutBack();
    }

    // From the placed pose, with the clock at 0 at startTime.
    public void Begin(double startTime)
    {
        Rest();
        _startTime = startTime;
        _running = true;
    }

    public void Trigger()
    {
        Begin(Time.timeAsDouble);
    }

    public void OnDestroy()
    {
        if (_rigidBody == null)
            return;
        _running = false;
        PutBack();
        Destroy(_rigidBody);
    }
}
