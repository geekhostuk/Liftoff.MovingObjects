using System;
using UnityEngine;

namespace Liftoff.MovingObjects.Utils;

// How the log names a track item, so a mapper can find it: its type and its id in the track.
internal static class ItemName
{
    public static string Of(TrackBlueprint blueprint) => $"item '{blueprint.itemID}' #{GameCompat.InstanceId(blueprint)}";

    // For a component on the item. Never throws: it's used while reporting something that did.
    public static string Of(Component component)
    {
        try
        {
            if (component == null)
                return "a destroyed item";
            foreach (var type in GameCompat.TrackItemTypes)
            {
                var item = component.GetComponent(type);
                if (item != null)
                    return Of(ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(item));
            }

            return $"'{component.name}'";
        }
        catch (Exception)
        {
            return "an unknown item";
        }
    }
}
