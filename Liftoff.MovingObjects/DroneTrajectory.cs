using System.Collections.Generic;
using UnityEngine;

namespace Liftoff.MovingObjects;

// Attached to each drone rigidbody. Records the drone's position at the start of each physics
// step, whichever script asks first (see SampleNow). TriggerBehavior uses the previous->current segment to sweep-test against trigger volumes,
// which catches fast passes that tunnel straight through a trigger between two physics steps and
// would otherwise never raise OnTriggerEnter.
//
// It deliberately leaves the rigidbody's collisionDetectionMode alone. Up to 1.3.11 it forced
// ContinuousSpeculative every step, on every track. Speculative contacts make "ghost collisions":
// a fast drone bounces off colliders it only passes close to, such as a gate edge. It also changed
// how the drone collides for everyone with the mod, even on tracks with nothing of ours in them.
// Speculative detection doesn't raise trigger events for a pass it predicts, so the swept check
// was always what kept triggers reliable.
internal class DroneTrajectory : MonoBehaviour
{
    // All currently-enabled drone samplers. Maintained via OnEnable/OnDisable so it never
    // holds destroyed drones (the game spawns a fresh drone object on every reset).
    internal static readonly List<DroneTrajectory> Active = new();

    private Rigidbody _body;
    private double _sampledAt = double.NegativeInfinity;
    private float _reach = -1f;

    public Rigidbody Body => _body;
    public Vector3 PreviousPosition { get; private set; }
    public Vector3 CurrentPosition { get; private set; }

    // How far any part of the drone reaches from its middle, whichever way round it is. Kept to what a
    // drone can be, in case something on it has a collider far bigger than it is.
    public float Reach => _reach >= 0f ? _reach : _reach = Mathf.Clamp(MeasureReach(), 0.05f, 1f);

    private float MeasureReach()
    {
        var reach = 0f;
        var droneLayer = LayerMask.NameToLayer("Drone");
        foreach (var part in GetComponentsInChildren<Collider>())
            if (part.enabled && part.gameObject.layer == droneLayer)
                reach = Mathf.Max(reach,
                    Vector3.Distance(part.bounds.center, transform.position) + part.bounds.extents.magnitude);
        return reach;
    }

    private void Awake()
    {
        _body = GetComponent<Rigidbody>();
        CurrentPosition = PreviousPosition = _body != null ? _body.position : transform.position;
    }

    private void OnEnable()
    {
        if (!Active.Contains(this))
            Active.Add(this);
    }

    // Collapse the recorded trajectory to a single point. Called after a teleport moves the drone:
    // without this the next physics step samples a previous->current segment that spans the whole
    // teleport jump (entrance to exit), which the swept trigger check in TriggerBehavior would treat
    // as a real fast pass and spuriously re-fire triggers (re-teleporting / re-rotating the drone).
    public void ResetTrajectory()
    {
        CurrentPosition = PreviousPosition = _body != null ? _body.position : transform.position;
    }

    private void OnDisable()
    {
        Active.Remove(this);
    }

    private void FixedUpdate()
    {
        SampleNow();
    }

    // Record where the drone is, once per physics step however often it's called. The triggers call it
    // before they look at the path, so what they see doesn't depend on which script Unity runs first:
    // before, half of them could be looking at the step before.
    public void SampleNow()
    {
        var now = Time.fixedTimeAsDouble;
        if (_sampledAt >= now)
            return;

        if (_body == null)
        {
            _body = GetComponent<Rigidbody>();
            if (_body == null)
                return;
        }

        // Positions read in FixedUpdate are the start-of-step positions (integration happens after
        // all FixedUpdates), so consecutive samples form the drone's actual path between steps.
        PreviousPosition = CurrentPosition;
        CurrentPosition = _body.position;
        _sampledAt = now;
    }
}
