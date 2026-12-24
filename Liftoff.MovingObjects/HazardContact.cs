using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using Liftoff.MovingObjects.Utils;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

namespace Liftoff.MovingObjects;

// Attached to an animated/physics object when killOnContact is set. Crashes the drone when it
// touches the object, turning moving platforms (swinging blades, crushing walls) into genuine
// hazards rather than scenery. Uses the game's FlightManager.CrashDrone, which is non-public and
// so driven by reflection.
//
// A checkpoint's own trigger, the opening the drone is meant to fly through, isn't contact: up to
// 1.4.0 a moving gate with this on crashed every drone that flew it cleanly. Hitting its frame still
// does.
internal class HazardContact : MonoBehaviour
{
    private static readonly ManualLogSource Log =
        Logger.CreateLogSource($"{PluginInfo.PLUGIN_NAME}.{nameof(HazardContact)}");

    private static readonly MethodInfo CrashMethod = typeof(FlightManager)
        .GetMethod("CrashDrone", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private int _droneLayer;

    // This object's trigger volumes: whether it has a checkpoint's, and any others.
    private bool _hasCheckpoint;
    private Collider[] _hazards = System.Array.Empty<Collider>();

    // How many times it has crashed the drone since the track loaded.
    public int Kills { get; private set; }

    private void Start()
    {
        _droneLayer = LayerMask.NameToLayer("Drone");

        // Failing this, every trigger counts as contact, as it did up to 1.4.0.
        try
        {
            FindTriggers();
        }
        catch (System.Exception ex)
        {
            _hasCheckpoint = false;
            Log.LogWarning($"Could not tell the triggers of {ItemName.Of(this)} apart: {ex.Message}");
        }
    }

    private void FindTriggers()
    {
        if (GameCompat.RaceCheckpoint == null)
            return;

        var checkpoints = new HashSet<Collider>();
        foreach (var checkpoint in GetComponentsInChildren(GameCompat.RaceCheckpoint, true))
        {
            checkpoints.UnionWith(checkpoint.GetComponents<Collider>());

            // Where a portal or boost would go on the same item, in case the game keeps the trigger
            // on another object than the checkpoint.
            var item = EditorUtils.FindFlagInParent(checkpoint.gameObject);
            var trigger = item == null ? null : GameCompat.TriggerCollider(item);
            if (trigger != null)
                checkpoints.UnionWith(trigger.GetComponents<Collider>());
        }

        var triggers = GetComponentsInChildren<Collider>(true).Where(c => c.isTrigger).ToArray();
        _hasCheckpoint = triggers.Any(checkpoints.Contains);
        _hazards = triggers.Where(c => !checkpoints.Contains(c)).ToArray();
    }

    private void OnCollisionEnter(Collision collision)
    {
        TryKill(collision.gameObject);
    }

    private void OnTriggerEnter(Collider other)
    {
        // Unity says what came in, not which of this object's triggers it came into.
        if (_hasCheckpoint && !_hazards.Any(hazard => Touching(hazard, other)))
            return;

        TryKill(other.gameObject);
    }

    private static bool Touching(Collider hazard, Collider other)
    {
        if (hazard == null || !hazard.enabled || !hazard.gameObject.activeInHierarchy)
            return false;

        return Physics.ComputePenetration(
            hazard, hazard.transform.position, hazard.transform.rotation,
            other, other.transform.position, other.transform.rotation, out _, out _);
    }

    private void TryKill(GameObject other)
    {
        if (other.layer != _droneLayer || CrashMethod == null)
            return;

        var flightManager = Plugin.HookedFlightManager != null
            ? Plugin.HookedFlightManager
            : FindObjectOfType<FlightManager>();
        if (flightManager == null)
            return;

        Kills++;
        CrashMethod.Invoke(flightManager, null);
    }
}
