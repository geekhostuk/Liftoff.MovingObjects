namespace Liftoff.MovingObjects;

// Which part of a moving object kills, and when. No Unity type in here: tools/MotionCheck checks it.
//
// Unity tells the object with the Rigidbody about a contact, and in a group that is the root. Up to
// 1.5.0 the hazard was put on the grouped item itself, which is hardly ever told, so a kill gate that
// only rode along in a group killed nobody.
internal static class HazardRules
{
    internal enum Place
    {
        None,

        // On the item, for everything that is part of it.
        Item,

        // On its group's root, for this item's own colliders among all the group's.
        Root
    }

    // carried: it is under a group root that moves, so the root has the body.
    public static Place PlaceFor(bool kills, bool carried, bool rootKills)
    {
        if (!kills)
            return Place.None;
        if (!carried)
            return Place.Item;
        // A root that kills does so with the whole group, this item included.
        return rootKills ? Place.None : Place.Root;
    }

    // An opening the drone is meant to fly through isn't contact, nor is anything of an item in the
    // group that isn't a hazard.
    public static bool TriggerKills(bool ofHazard, bool checkpoint) => ofHazard && !checkpoint;

    // Unity says what came into a trigger, not which of the body's triggers it came into. That has to
    // be worked out only when some of them don't kill.
    public static bool EntryKills(bool someDontKill, bool touchingOneThatKills) => !someDontKill || touchingOneThatKills;
}

// One kill for each time the drone hits a hazard, however many of their colliders meet and for however
// long they stay in contact.
internal sealed class HazardHit
{
    // Out of contact for this long, the next touch is another hit.
    public const double Apart = 0.5;

    private double _lastTouch = double.NegativeInfinity;

    // The drone is touching the hazard at this time (seconds). True when that is a new hit.
    public bool Touch(double now)
    {
        var isNew = now - _lastTouch > Apart || now < _lastTouch;
        _lastTouch = now;
        return isNew;
    }

    // A new drone: its first touch counts, however soon.
    public void Reset()
    {
        _lastTouch = double.NegativeInfinity;
    }
}
