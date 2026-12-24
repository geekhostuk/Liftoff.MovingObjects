using Liftoff.MovingObjects.Utils;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Liftoff.MovingObjects.Player;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

namespace Liftoff.MovingObjects;

internal class TriggerName : MonoBehaviour
{
    public string triggerName;

    // Where the item comes in the track, for "first" and "second" among items with the same name.
    public TrackOrder order;
}

internal class TriggerBehavior : MonoBehaviour
{
    private static readonly ManualLogSource Log =
        Logger.CreateLogSource($"{PluginInfo.PLUGIN_NAME}.{nameof(TriggerBehavior)}");

    private AnimationPlayer[] _animationPlayers;
    private PhysicsPlayer[] _physicsPlayers;
    private Transform[] _teleportTargets;

    private Vector3 _teleportPos;
    private Quaternion _teleportRot;
    private Vector3 _teleportVel;
    private bool _teleportApplyMotion;
    private Rigidbody _teleportDrone;

    private Collider[] _colliders;
    private int _droneLayer;

    // One firing a pass, and the drone whose pass it was.
    private readonly TriggerGate _gate = new TriggerGate();
    private Rigidbody _firedBy;
    private bool _firedWithoutBody;

    // The reach of a drone nothing has measured.
    private const float UnknownReach = 0.3f;

    public bool Armed => _gate.Armed;

    // How many times it has fired since the track loaded.
    public int Fired { get; private set; }

    public float? triggerMaxSpeed;
    public float? triggerMinSpeed;
    public string triggerTarget;
    public bool triggerTeleport;
    public bool seamlessTeleport;
    public float exitSpeed;

    public bool triggerOnce;
    public float triggerCooldown;
    public bool sequentialTargets;

    public bool boostEnabled;
    public float speedMultiplier;
    public float targetSpeed;

    public bool windEnabled;
    public SerializableVector3 forceVector;
    public int forceMode;
    public bool forceLocalSpace;

    public bool routeBySpeed;
    public float routeSpeedThreshold;

    public bool playSoundOnTrigger;
    private Component[] _soundTriggers;

    // The native sound item (TrackItemPlaySoundTrigger in 1.x, TrackItemSoundTrigger in 2.0) and its
    // PlaySoundFile, driven by reflection (see GameCompat).
    private static readonly MethodInfo PlaySoundMethod = GameCompat.PlaySoundFile;

    private bool _hasFiredOnce;
    private float _cooldownUntil;
    private int _sequentialIndex;

    private void Start()
    {
        _droneLayer = LayerMask.NameToLayer("Drone");
        _colliders = GetComponents<Collider>();

        var targetTriggers = FindObjectsByType<TriggerName>(FindObjectsSortMode.None)
            .Where(t => string.Equals(t.triggerName, triggerTarget)).OrderBy(t => t.order).ToArray();
        if (triggerTeleport)
            _teleportTargets = targetTriggers.Select(t => t.transform).ToArray();
        _animationPlayers = targetTriggers.Select(t => t.GetComponent<AnimationPlayer>()).Where(p => p != null)
            .ToArray();
        _physicsPlayers = targetTriggers.Select(t => t.GetComponent<PhysicsPlayer>()).Where(p => p != null).ToArray();

        // Sound-on-trigger reuses the same name matching: give a native TrackItemPlaySoundTrigger
        // a trigger Name equal to this entrance's Target and its configured sound plays on pass.
        if (playSoundOnTrigger && GameCompat.SoundTrigger != null)
            _soundTriggers = targetTriggers.Select(t => t.GetComponent(GameCompat.SoundTrigger))
                .Where(p => p != null).ToArray();

        Log.LogDebug(
            $"Detected {_animationPlayers.Length} animations and {_physicsPlayers.Length} physics for '{triggerTarget}' trigger");
    }

    private static float MpsToKph(float kps)
    {
        return kps * 3.6f;
    }

    // Shared by the normal OnTriggerEnter path and the swept fast-pass path. Returns true if
    // the pass actually triggered (i.e. it was not rejected by the speed gate).
    private bool HandlePass(Rigidbody body)
    {
        // One-shot / cooldown gating. triggerOnce fires only the first pass per flight (re-armed
        // on drone reset via ResetState); triggerCooldown rate-limits re-firing.
        if (triggerOnce && _hasFiredOnce)
            return false;
        if (triggerCooldown > 0f && Time.time < _cooldownUntil)
            return false;

        var speed = -1f;
        if (body != null)
        {
            speed = MpsToKph(body.velocity.magnitude);
            if (speed < triggerMinSpeed)
            {
                Log.LogDebug($"Trigger ignored {body}, speed {speed} < {triggerMinSpeed}");
                return false;
            }

            if (speed > triggerMaxSpeed)
            {
                Log.LogDebug($"Trigger ignored {body}, speed {speed} > {triggerMaxSpeed}");
                return false;
            }
        }

        _gate.Fire();
        _firedBy = body;
        _firedWithoutBody = body == null;
        Fired++;
        _hasFiredOnce = true;
        if (triggerCooldown > 0f)
            _cooldownUntil = Time.time + triggerCooldown;

        Log.LogDebug($"Triggered by {body}, speed {speed}");
        foreach (var player in _animationPlayers)
        {
            Log.LogDebug($"Triggered animation: {player} from '{triggerTarget}'");
            Try("start or stop an animation", player.Trigger);
        }

        foreach (var player in _physicsPlayers)
        {
            Log.LogDebug($"Triggered physics: {player} from '{triggerTarget}'");
            Try("start an object's physics", player.Trigger);
        }

        if (_teleportTargets != null && _teleportTargets.Length > 0 && body != null && _teleportDrone == null)
            Try("teleport the drone", () => QueueTeleport(body, speed));

        if (boostEnabled && body != null)
            ApplyBoost(body);

        if (playSoundOnTrigger && _soundTriggers != null && PlaySoundMethod != null)
            foreach (var sound in _soundTriggers)
                if (sound != null)
                    Try("play a sound", () => PlaySoundMethod.Invoke(sound, null));

        return true;
    }

    // Each thing a trigger does stands alone: a target that fails is named in the log, and the rest
    // still happen.
    private void Try(string what, System.Action act)
    {
        try
        {
            act();
        }
        catch (System.Exception ex)
        {
            Log.LogError($"Trigger '{triggerTarget}' could not {what}: {ex}");
        }
    }

    // Boost / brake gate: rescale the drone's speed in place (no teleport) on pass. An absolute
    // targetSpeed (km/h) wins when set; otherwise a multiplier scales the current speed. Direction
    // is preserved. Reuses the same km/h convention as the seamless-teleport exitSpeed remap.
    private void ApplyBoost(Rigidbody body)
    {
        var velocity = body.velocity;
        if (targetSpeed > 0f)
        {
            var speedMps = targetSpeed / 3.6f;
            velocity = velocity.sqrMagnitude > 1e-6f
                ? velocity.normalized * speedMps
                : transform.forward * speedMps;
        }
        else if (speedMultiplier > 0f)
        {
            velocity *= speedMultiplier;
        }

        body.velocity = velocity;
    }

    // Picks a destination marker and computes where/how the drone should arrive. For a plain
    // teleport that is just the destination position, leaving velocity and orientation alone
    // (legacy behaviour). For a seamless ("portal") teleport we re-express the drone's entry
    // velocity and orientation in the destination's frame, so it exits along the destination's
    // facing carrying its momentum — optionally rescaled to exitSpeed (km/h; 0 = keep speed).
    private void QueueTeleport(Rigidbody body, float speed)
    {
        var target = SelectTarget(speed);

        _teleportDrone = body;
        _teleportPos = target.position;
        _teleportApplyMotion = false;

        if (!seamlessTeleport)
            return;

        var src = transform.parent != null ? transform.parent : transform;
        var entryToExit = target.rotation * Quaternion.Inverse(src.rotation);

        // Re-express the drone's entry offset in the destination's frame so it exits at the same
        // spot within the portal it entered. The offset is measured about src.position (not
        // transform.position) to match the frame entryToExit is defined about — otherwise a
        // parented trigger rotates the offset about the wrong pivot and lands off-target.
        _teleportPos = target.position + entryToExit * (body.position - src.position);

        var exitVel = entryToExit * body.velocity;
        if (exitSpeed > 0f)
        {
            var speedMps = exitSpeed / 3.6f;
            exitVel = exitVel.sqrMagnitude > 1e-6f ? exitVel.normalized * speedMps : target.forward * speedMps;
        }

        _teleportVel = exitVel;
        _teleportRot = entryToExit * body.rotation;
        _teleportApplyMotion = true;
    }

    // Choose which exit marker (when several share the target name) the drone teleports to.
    // Sequential cycles through them in order for predictable multi-exit routing; otherwise a
    // random one is picked (scatter portal).
    private Transform SelectTarget(float speed)
    {
        if (_teleportTargets.Length == 1)
            return _teleportTargets[0];

        // Speed-based routing: below the threshold take the first marker, at/above it the second
        // (skill-gated shortcut). Falls back gracefully when only one marker is authored.
        if (routeBySpeed)
        {
            var index = speed >= routeSpeedThreshold ? Mathf.Min(1, _teleportTargets.Length - 1) : 0;
            return _teleportTargets[index];
        }

        if (sequentialTargets)
            return _teleportTargets[_sequentialIndex++ % _teleportTargets.Length];

        return _teleportTargets[Random.Range(0, _teleportTargets.Length)];
    }

    public void OnTriggerEnter(Collider other)
    {
        if (other.gameObject.layer != _droneLayer || !_gate.Armed)
            return;

        HandlePass(other.attachedRigidbody);
    }

    public void OnTriggerExit(Collider other)
    {
        // Only for a drone with no body to follow; FixedUpdate watches the others.
        if (_firedWithoutBody && other.gameObject.layer == _droneLayer)
        {
            _firedWithoutBody = false;
            _gate.Rearm();
        }
    }

    // Wind / force volume: apply a continuous force to the drone every physics step it overlaps
    // the volume (updrafts, wind tunnels, push/pull zones). Acceleration mode is mass-independent;
    // Force mode scales with the drone's mass.
    public void OnTriggerStay(Collider other)
    {
        if (!windEnabled || other.gameObject.layer != _droneLayer)
            return;

        var body = other.attachedRigidbody;
        if (body == null)
            return;

        var force = new Vector3(forceVector.x, forceVector.y, forceVector.z);
        if (forceLocalSpace)
            force = transform.TransformDirection(force);

        body.AddForce(force, forceMode == 1 ? ForceMode.Acceleration : ForceMode.Force);
    }

    // Anti-tunneling: OnTriggerEnter only fires when the drone overlaps a collider on some
    // physics step. A fast drone can jump entirely past a (thin) trigger between two steps, so
    // the event never fires. Here we sweep the drone's path (previous->current position this
    // step) against our own collider(s); if the segment crosses one, the drone went through it
    // regardless of speed. The drone never being "inside" on any step is exactly the slow-case
    // OnTriggerEnter still covers, so the two paths together cover every speed. TriggerGate keeps
    // the two from both firing on one pass.
    private void FixedUpdate()
    {
        if (_colliders == null)
            return;

        // The step it's ready again in isn't swept: that stretch is the tail of the pass that fired it.
        if (!_gate.Armed)
        {
            WatchForClear();
            return;
        }

        foreach (var drone in DroneTrajectory.Active)
        {
            if (drone == null || drone.Body == null)
                continue;

            drone.SampleNow();
            var prev = drone.PreviousPosition;
            var seg = drone.CurrentPosition - prev;
            var dist = seg.magnitude;
            if (dist < 1e-4f)
                continue;

            var ray = new Ray(prev, seg / dist);
            var crossed = false;
            foreach (var col in _colliders)
                if (col != null && col.Raycast(ray, out _, dist))
                {
                    crossed = true;
                    break;
                }

            if (crossed && HandlePass(drone.Body))
                break;
        }
    }

    // Ready again once the drone that fired it is clear of it, or gone.
    private void WatchForClear()
    {
        // Nothing to watch: OnTriggerExit makes it ready again.
        if (_firedWithoutBody)
            return;

        if (_firedBy == null)
        {
            _gate.Rearm();
            return;
        }

        var drone = _firedBy.GetComponent<DroneTrajectory>();
        var reach = drone != null ? drone.Reach : UnknownReach;
        _gate.Observe(DistanceTo(_firedBy.position), reach);
    }

    // How far a point is from the nearest of this trigger's volumes: 0 inside one.
    private float DistanceTo(Vector3 point)
    {
        var nearest = float.PositiveInfinity;
        foreach (var col in _colliders)
        {
            if (col == null || !col.enabled)
                continue;
            // ClosestPoint can't be asked of a mesh that isn't convex.
            var closest = col is MeshCollider { convex: false } ? col.bounds.ClosestPoint(point) : col.ClosestPoint(point);
            nearest = Mathf.Min(nearest, Vector3.Distance(closest, point));
        }

        return nearest;
    }

    private void LateUpdate()
    {
        if (_teleportDrone == null)
            return;

        _teleportDrone.position = _teleportPos;
        if (_teleportApplyMotion)
        {
            _teleportDrone.rotation = _teleportRot;
            _teleportDrone.velocity = _teleportVel;
        }

        // The drone just jumped across the map. Collapse its swept-trajectory sample to the
        // destination so the next physics step doesn't read an entrance->exit segment and let the
        // anti-tunneling check re-fire a trigger (which would teleport/re-rotate it again).
        var trajectory = _teleportDrone.GetComponent<DroneTrajectory>();
        if (trajectory != null)
            trajectory.ResetTrajectory();

        _teleportDrone = null;
    }

    // Re-arm per-flight trigger state (one-shot / cooldown). Called from the drone-reset hook so a
    // one-shot gate fires again on the next flight without a scene reload.
    public void ResetState()
    {
        _gate.Rearm();
        _firedBy = null;
        _firedWithoutBody = false;
        _hasFiredOnce = false;
        _cooldownUntil = 0f;
        _sequentialIndex = 0;
    }
}
