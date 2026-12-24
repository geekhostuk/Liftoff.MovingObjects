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
//
// In a group it goes on the root, which is the object Unity tells about a contact, and the items it is
// for are named to it (see HazardRules).
internal class HazardContact : MonoBehaviour
{
    private static readonly ManualLogSource Log =
        Logger.CreateLogSource($"{PluginInfo.PLUGIN_NAME}.{nameof(HazardContact)}");

    private static readonly MethodInfo CrashMethod = typeof(FlightManager)
        .GetMethod("CrashDrone", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private int _droneLayer;

    // The items of its group that kill, when it isn't the whole object.
    private Transform[] _members;

    // The trigger volumes that kill, and whether there are any that don't.
    private bool _someDontKill;
    private Collider[] _hazards = System.Array.Empty<Collider>();

    private readonly HazardHit _hit = new HazardHit();

    // How many times it has crashed the drone since the track loaded.
    public int Kills { get; private set; }

    // Makes a hazard of an object: all of it, or only the items named. Called on every reset, and puts
    // one component on it however often.
    public static void Put(GameObject target, IEnumerable<Transform> members = null)
    {
        var hazard = target.GetComponent<HazardContact>();
        if (hazard == null)
            hazard = target.AddComponent<HazardContact>();
        hazard.SetUp(members?.ToArray());
    }

    private void SetUp(Transform[] members)
    {
        _droneLayer = LayerMask.NameToLayer("Drone");
        _members = members;
        _hit.Reset();

        // Failing this, every trigger counts as contact, as it did up to 1.4.0. In a group that would
        // be the triggers of items that aren't hazards too, so there none does.
        try
        {
            FindTriggers();
        }
        catch (System.Exception ex)
        {
            _hazards = System.Array.Empty<Collider>();
            _someDontKill = members != null;
            Log.LogWarning($"Could not tell the triggers of {ItemName.Of(this)} apart: {ex.Message}");
        }
    }

    private void FindTriggers()
    {
        var checkpoints = new HashSet<Collider>();
        foreach (var checkpoint in GameCompat.RaceCheckpoint == null
                     ? System.Array.Empty<Component>()
                     : GetComponentsInChildren(GameCompat.RaceCheckpoint, true))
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
        _hazards = triggers.Where(c => HazardRules.TriggerKills(OfHazard(c), checkpoints.Contains(c))).ToArray();
        _someDontKill = _hazards.Length < triggers.Length;
    }

    // Whether a collider belongs to what kills.
    private bool OfHazard(Collider part)
    {
        return _members == null
               || part != null && _members.Any(member => member != null && part.transform.IsChildOf(member));
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (_members == null || HitsMember(collision))
            TryKill(collision.gameObject);
    }

    // A drone that lands on a harmless item of the group and slides onto a hazard.
    private void OnCollisionStay(Collision collision)
    {
        if (_members != null && HitsMember(collision))
            TryKill(collision.gameObject);
    }

    private bool HitsMember(Collision collision)
    {
        if (collision.gameObject.layer != _droneLayer)
            return false;

        for (var i = 0; i < collision.contactCount; i++)
        {
            // This object's side of the contact. The other is the drone's, which is under no item.
            var contact = collision.GetContact(i);
            if (OfHazard(contact.thisCollider) || OfHazard(contact.otherCollider))
                return true;
        }

        return false;
    }

    private void OnTriggerEnter(Collider other)
    {
        if (HazardRules.EntryKills(_someDontKill, _hazards.Any(hazard => Touching(hazard, other))))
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
        if (flightManager == null || !_hit.Touch(Time.fixedTimeAsDouble))
            return;

        Kills++;
        CrashMethod.Invoke(flightManager, null);
    }
}
