using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace Liftoff.MovingObjects.Utils;

/// <summary>
/// What differs between Liftoff 1.x and 2.0, so one build flies Moving Objects tracks on both.
/// The plugin compiles against 1.x, and nothing here names a type or member by its 1.x signature
/// where 2.0 changed it: those are looked up by name when the game is running, 1.x's name first.
/// <c>PatchHelper linkcheck</c> checks the built DLL against either game.
///
/// <list type="bullet">
/// <item>2.0 renamed its trigger items (<c>TrackItemShowTextTrigger</c> became
/// <c>TrackItemTextTrigger</c>, and so on) and dropped the old ones.</item>
/// <item><c>TrackBlueprint.instanceID</c> is a string in 2.0 (an int in 1.x).</item>
/// <item>2.0 has no <c>TrackEditor</c>: its new builder is another class, and the old one is
/// gone.</item>
/// <item>2.0 upgrades a 1.x track as it loads it, building a new blueprint for every trigger and
/// resizable checkpoint, with only the fields it knows. <see cref="KeepMoDataThroughUpgrade"/> puts
/// the mo_* fields back.</item>
/// </list>
/// </summary>
internal static class GameCompat
{
    private static readonly ManualLogSource Log = BepInEx.Logging.Logger.CreateLogSource("Liftoff.MovingObjects.GameCompat");

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>Liftoff 2.0: its trigger blueprints have a base class of their own.</summary>
    public static readonly bool Liftoff2 = AccessTools.TypeByName("TrackBlueprintTrigger") != null;

    /// <summary>The first of these game types that exists, or null.</summary>
    private static Type Find(params string[] names) =>
        names.Select(AccessTools.TypeByName).FirstOrDefault(t => t != null);

    public static readonly Type TextTrigger = Find("TrackItemShowTextTrigger", "TrackItemTextTrigger");
    public static readonly Type SoundTrigger = Find("TrackItemPlaySoundTrigger", "TrackItemSoundTrigger");

    /// <summary>Every kind of track item Moving Objects can animate or attach to, in this game.</summary>
    public static readonly Type[] TrackItemTypes = new[]
    {
        Find("TrackItemFlag"),
        Find("TrackItemKillDroneTrigger", "TrackItemKillTrigger"),
        TextTrigger,
        SoundTrigger,
        Find("TrackItemRepairPropellersTrigger", "TrackItemRepairTrigger"),
        Find("TrackItemChargeBatteryTrigger", "TrackItemChargeTrigger"),
        Find("TrackItemFlexibleCheckpointTrigger"),
    }.Where(t => t != null).ToArray();

    /// <summary>A sound trigger's PlaySoundFile: non-public in 1.x, public in 2.0.</summary>
    public static readonly MethodInfo PlaySoundFile = SoundTrigger?.GetMethod("PlaySoundFile", Any);

    private static readonly FieldInfo InstanceIdField = typeof(TrackBlueprint).GetField("instanceID", Any);

    /// <summary>An item's id as text: 1.x's integer, or 2.0's string. Empty when it has none.</summary>
    public static string InstanceId(TrackBlueprint blueprint)
    {
        var value = blueprint == null ? null : InstanceIdField?.GetValue(blueprint);
        return value switch
        {
            null => string.Empty,
            int number => number == 0 ? string.Empty : number.ToString(),
            _ => value.ToString(),
        };
    }

    /// <summary>
    /// An item's id as a seed. A 1.x track keeps its integer ids in 2.0 (as text), so those seed
    /// as the same number on both; 2.0's own ids ("VIM3NNq9qmz") are hashed, the same way on every
    /// client. 0 when the item has no id.
    /// </summary>
    public static int IdSeed(TrackBlueprint blueprint)
    {
        var id = InstanceId(blueprint);
        if (id.Length == 0)
            return 0;
        if (int.TryParse(id, out var number))
            return number;
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in id)
                hash = (hash ^ c) * 16777619;
            return hash == 0 ? 1 : hash;
        }
    }

    /// <summary>
    /// The object holding an item's trigger collider, which a portal, boost or wind volume is put
    /// on: 1.x's checkpoints have it as a child called CheckpointTrigger; 2.0's keep it in their
    /// triggerShape field. Failing both, the item's first trigger collider. Null if it has none.
    /// </summary>
    public static Transform TriggerCollider(Component item)
    {
        var named = item.transform.Find("CheckpointTrigger");
        if (named != null)
            return named;
        for (var type = item.GetType(); type != null && type != typeof(MonoBehaviour); type = type.BaseType)
        {
            if (type.GetField("triggerShape", Any | BindingFlags.DeclaredOnly)?.GetValue(item) is Component shape && shape != null)
                return shape.transform;
        }
        var collider = item.GetComponentsInChildren<Collider>(true).FirstOrDefault(c => c.isTrigger);
        if (collider != null)
            return collider.transform;
        if (_noTriggerLogged++ == 0)
            Log.LogWarning($"No trigger collider on {item.name} ({item.GetType().Name}); its trigger can't fire (logged once).");
        return null;
    }

    private static int _noTriggerLogged;

    // ── Patches by name ────────────────────────────────────────────────────

    /// <summary>
    /// Patches what 1.x and 2.0 call differently, each on its own, so one missing never stops the
    /// rest (Harmony's patch-all would give up on the lot).
    /// </summary>
    public static void Install(Harmony harmony, MethodInfo showTextPrefix, MethodInfo flagsChanged)
    {
        Try("the Show Text trigger", () =>
        {
            var enter = TextTrigger == null ? null : AccessTools.Method(TextTrigger, "OnDroneEnter");
            if (enter == null)
                throw new MissingMethodException("no OnDroneEnter on a text trigger");
            harmony.Patch(enter, prefix: new HarmonyMethod(showTextPrefix));
        });

        // 1.x's editor: every item added or removed passes through these. 2.0 has no such editor,
        // and the race build rescans the items on every reset anyway.
        var editor = AccessTools.TypeByName("TrackEditor");
        if (editor != null)
        {
            Try("TrackEditor.AssignIDToTrackItem", () =>
                harmony.Patch(AccessTools.Method(editor, "AssignIDToTrackItem"), postfix: new HarmonyMethod(flagsChanged)));
            Try("TrackEditor.RemoveTrackItem", () =>
                harmony.Patch(AccessTools.Method(editor, "RemoveTrackItem"), prefix: new HarmonyMethod(flagsChanged)));
        }

        if (Liftoff2)
            Try("keeping mo_* data through 2.0's upgrade of 1.x tracks", () => KeepMoDataThroughUpgrade(harmony));

        if (Liftoff2)
            Try("carrying mo_* data through 2.0's blueprint copies", () => KeepMoDataThroughCopies(harmony));

        Try("StaticBatchingUtility.Combine", () => harmony.Patch(
            AccessTools.Method(typeof(StaticBatchingUtility), nameof(StaticBatchingUtility.Combine), new[] { typeof(GameObject) }),
            prefix: new HarmonyMethod(typeof(GameCompat).GetMethod(nameof(KeepMovingItemsOutOfBatch), BindingFlags.Static | BindingFlags.NonPublic))));

        Log.LogInfo($"Liftoff {(Liftoff2 ? "2.0" : "1.x")}: {TrackItemTypes.Length} kinds of track item, "
                    + $"text trigger {TextTrigger?.Name ?? "missing"}, sound trigger {SoundTrigger?.Name ?? "missing"}.");
    }

    private static void Try(string what, Action patch)
    {
        try { patch(); }
        catch (Exception ex) { Log.LogWarning($"Could not patch {what}: {ex.GetBaseException().Message}"); }
    }

    // ── Liftoff 2.0's blueprint copies ─────────────────────────────────────

    /// <summary>
    /// 2.0 builds a level from copies of the track's blueprints, and every copy goes through one
    /// helper on TrackBlueprint that copies the fields it knows (item, id, collection, skin,
    /// position, rotation) onto the new blueprint, so the copies had no mo_* data: on
    /// 2026-12-01, Funhouse II's 11 portal entrances were all there in the track and none on the
    /// level. The helper is obfuscated; it's the one method declared on TrackBlueprint that returns
    /// nothing and takes a TrackBlueprint. After it, the mo_* fields are copied across too.
    /// </summary>
    private static void KeepMoDataThroughCopies(Harmony harmony)
    {
        var helpers = typeof(TrackBlueprint).GetMethods(Any | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType == typeof(void) && !m.IsStatic
                        && m.GetParameters().Length == 1
                        && m.GetParameters()[0].ParameterType == typeof(TrackBlueprint))
            .ToList();
        if (helpers.Count != 1)
            throw new MissingMethodException($"expected one copy helper on TrackBlueprint, found {helpers.Count}");
        harmony.Patch(helpers[0], postfix: new HarmonyMethod(
            typeof(GameCompat).GetMethod(nameof(CopyMoData), BindingFlags.Static | BindingFlags.NonPublic)));
        Log.LogInfo("Carrying mo_* data through 2.0's blueprint copies.");
    }

    private static void CopyMoData(TrackBlueprint __instance, TrackBlueprint __0)
    {
        if (__instance == null || __0 == null || ReferenceEquals(__instance, __0))
            return;
        foreach (var field in MoFields)
            field.SetValue(__0, field.GetValue(__instance));
    }

    // ── Static batching ────────────────────────────────────────────────────

    /// <summary>
    /// Liftoff 2.0's track loader puts every item whose prefab is static under one root and
    /// static-batches it, which bakes their meshes in place: moving such an item afterwards moves
    /// its collider but not what's drawn. Just before a root is combined, the track items under it
    /// that move (see <see cref="Moves"/>) are moved out from under it, so they're drawn on their own
    /// and their meshes go with them. Everything else is batched as before.
    /// </summary>
    private static void KeepMovingItemsOutOfBatch(GameObject staticBatchRoot)
    {
        try
        {
            if (staticBatchRoot == null || TrackItemTypes.Length == 0)
                return;
            var moved = 0;
            foreach (var type in TrackItemTypes)
            {
                foreach (var item in staticBatchRoot.GetComponentsInChildren(type, true))
                {
                    TrackBlueprint blueprint;
                    try { blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(item); }
                    catch { continue; }
                    if (!Moves(blueprint))
                        continue;
                    item.transform.SetParent(staticBatchRoot.transform.parent, true);
                    moved++;
                }
            }
            if (moved > 0)
                Log.LogInfo($"Kept {moved} moving item(s) out of the game's static batch under '{staticBatchRoot.name}'.");
        }
        catch (Exception ex)
        {
            Log.LogWarning($"Could not keep moving items out of the static batch: {ex.GetBaseException().Message}");
        }
    }

    // Whether an item moves: an animation, a spin, an orbit or physics of its own, or a place in a
    // group (which moves with its group). Batching only changes how an item is drawn, so a trigger
    // that stays put batches as before.
    private static bool Moves(TrackBlueprint blueprint)
    {
        if (blueprint == null)
            return false;
        var options = blueprint.mo_animationOptions;
        return blueprint.mo_animationSteps?.Count > 0
               || !string.IsNullOrEmpty(blueprint.mo_groupId)
               || (options != null && (options.spinnerEnabled || options.orbitEnabled || options.simulatePhysics));
    }

    // ── Liftoff 2.0's upgrade of 1.x tracks ────────────────────────────────

    private static readonly FieldInfo[] MoFields = typeof(TrackBlueprint).GetFields(Any)
        .Where(f => f.Name.StartsWith("mo_", StringComparison.Ordinal)).ToArray();

    private static FieldInfo _blueprints;

    /// <summary>
    /// 2.0's Track upgrades 1.x content as it loads: each old trigger (TrackBlueprintAction) and
    /// resizable flag (TrackBlueprintFlexibleFlag) is replaced by a new blueprint that copies only
    /// its id, collection, position, rotation and size, so a trigger's mo_triggerOptions (teleport,
    /// boost, wind…) and any animation on it were lost. The two methods that do it are obfuscated;
    /// they're the ones on Track with locals of those old types. Each is wrapped: before, every
    /// item's mo_* fields are noted; after, they're put on the new item in its place (same item,
    /// id, position and rotation: see UpgradeKey).
    /// </summary>
    private static void KeepMoDataThroughUpgrade(Harmony harmony)
    {
        var track = AccessTools.TypeByName("Track") ?? throw new TypeLoadException("Track");
        _blueprints = track.GetField("blueprints", Any) ?? throw new MissingFieldException("Track.blueprints");
        var old = new HashSet<string> { "TrackBlueprintAction", "TrackBlueprintFlexibleFlag" };

        bool Names(Type t) =>
            t != null && (old.Contains(t.Name) || (t.IsGenericType && t.GetGenericArguments().Any(Names)));

        var upgrades = track.GetMethods(Any | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType == typeof(void) && m.GetParameters().Length == 0)
            .Where(m => m.GetMethodBody()?.LocalVariables.Any(l => Names(l.LocalType)) == true)
            .ToList();
        if (upgrades.Count == 0)
            throw new MissingMethodException("no upgrade of old triggers found on Track");

        var prefix = new HarmonyMethod(typeof(GameCompat).GetMethod(nameof(NoteMoData), BindingFlags.Static | BindingFlags.NonPublic));
        var postfix = new HarmonyMethod(typeof(GameCompat).GetMethod(nameof(PutMoDataBack), BindingFlags.Static | BindingFlags.NonPublic));
        foreach (var method in upgrades)
            harmony.Patch(method, prefix, postfix);
        Log.LogInfo($"Keeping mo_* data through 2.0's upgrade of 1.x tracks ({upgrades.Count} methods).");
    }

    // What an upgraded item has in common with the one it replaced: 2.0 copies its item, id,
    // position and rotation across unchanged. The id alone isn't enough: a 1.x track can hold
    // many items whose id is 0 (1.x's "none"), which 2.0 keeps as the text "0".
    private static string UpgradeKey(TrackBlueprint b)
    {
        var p = b.position;
        var r = b.rotation;
        return FormattableString.Invariant($"{b.itemID}|{InstanceId(b)}|{p.x:R},{p.y:R},{p.z:R}|{r.x:R},{r.y:R},{r.z:R}");
    }

    private static void NoteMoData(object __instance, out Dictionary<string, TrackBlueprint> __state)
    {
        __state = null;
        if (_blueprints?.GetValue(__instance) is not List<TrackBlueprint> blueprints)
            return;
        foreach (var blueprint in blueprints)
        {
            if (blueprint == null)
                continue;
            __state ??= new Dictionary<string, TrackBlueprint>();
            __state[UpgradeKey(blueprint)] = blueprint;
        }
    }

    private static void PutMoDataBack(object __instance, Dictionary<string, TrackBlueprint> __state)
    {
        if (__state == null || _blueprints?.GetValue(__instance) is not List<TrackBlueprint> blueprints)
            return;
        var kept = 0;
        foreach (var blueprint in blueprints)
        {
            if (blueprint == null || !__state.TryGetValue(UpgradeKey(blueprint), out var was) || ReferenceEquals(was, blueprint))
                continue;
            // The new blueprint is freshly made, with no mo_* data of its own.
            foreach (var field in MoFields)
                field.SetValue(blueprint, field.GetValue(was));
            kept++;
        }
        if (kept > 0)
            Log.LogInfo($"Kept the mo_* data of {kept} upgraded item(s).");
    }
}
