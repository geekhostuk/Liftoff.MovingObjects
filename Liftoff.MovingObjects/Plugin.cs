using System.Linq;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Liftoff.MovingObjects.Multiplayer;
using Liftoff.MovingObjects.Player;
using Liftoff.MovingObjects.Utils;
using UnityEngine;

namespace Liftoff.MovingObjects;

[BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
public sealed partial class Plugin : BaseUnityPlugin
{
    private static readonly ManualLogSource Log =
        BepInEx.Logging.Logger.CreateLogSource($"{PluginInfo.PLUGIN_NAME}.{nameof(Plugin)}");

    // Forward-compatibility gate. Tracks are stamped on save with the minimum mod version required
    // to play them correctly (mo_minModVersion). At flight time we refuse to animate a track that
    // needs a newer build than the one installed, so it fails as a clean "objects sit still — update
    // your mod" state rather than a confusing half-working animation.
    //
    // MinCompatibleVersion is the value stamped into freshly-saved tracks. Bump it ONLY when a
    // release changes/adds behaviour such that an older mod would mis-play a track authored with it;
    // do NOT bump it for editor-only or bugfix releases. It is deliberately separate from (and lags)
    // PLUGIN_VERSION so non-breaking version bumps don't needlessly block older mods.
    //
    // NOTE: this only protects builds that contain this gate code (this release onward). Mods already
    // shipped without it will ignore the stamp and animate regardless — it cannot be applied
    // retroactively.
    internal static readonly System.Version MinCompatibleVersion = new System.Version("1.3.6");
    private static readonly System.Version RunningVersion = new System.Version(PluginInfo.PLUGIN_VERSION);

    // Guards the "track needs a newer mod" warning so it logs once per blocked track, not every reset.
    private static System.Version _lastVersionBlockLogged;

    private Harmony _harmony;

    // Multiplayer spectator sync — implemented in Multiplayer/SpectatorSync.cs, which resyncs off the
    // game's own RPCPlayerReset [PunRPC]. This used to watch the game log for "Attached spectator
    // camera to"; that marker fires when the spectator camera attaches (i.e. on a target switch), not
    // when the watched pilot resets, so it missed most resets. On by default (see Config.Bind).
    private static ConfigEntry<bool> _spectatorSyncEnabled;

    private void Awake()
    {
#if MO_RACE
        Log.LogInfo($"{PluginInfo.PLUGIN_NAME} {PluginInfo.PLUGIN_VERSION} (race only, no track editor) loaded");
#else
        Log.LogInfo($"{PluginInfo.PLUGIN_NAME} {PluginInfo.PLUGIN_VERSION} loaded");
#endif

        try { DontDestroyOnLoad(gameObject); }
        catch (System.Exception ex) { Log.LogWarning($"DontDestroyOnLoad failed: {ex.Message}"); }

        try { _harmony = Harmony.CreateAndPatchAll(typeof(Plugin)); }
        catch (System.Exception ex) { Log.LogError($"Harmony.CreateAndPatchAll failed: {ex}"); }

        // What Liftoff 1.x and 2.0 call differently is patched by name, each on its own (GameCompat).
        try
        {
            _harmony ??= new Harmony(PluginInfo.PLUGIN_GUID);
            GameCompat.Install(_harmony,
                AccessTools.Method(typeof(Plugin), nameof(ShowTextOnDroneEnter)),
                AccessTools.Method(typeof(Plugin), nameof(InvalidateFlags)));
        }
        catch (System.Exception ex) { Log.LogError($"GameCompat.Install failed: {ex}"); }

        // On by default. The section/key differ from the old "[Experimental] SpectatorAnimationSync"
        // deliberately: a previous build wrote that key as false into everyone's config, and merely
        // flipping this default would leave those installs off — a fresh config path makes the new
        // default apply to everyone. Still a toggle so it can be disabled if a session misbehaves.
        _spectatorSyncEnabled = Config.Bind(
            "Multiplayer", "SpectatorAnimationSync", true,
            "When spectating another pilot in multiplayer, re-sync moving-object animations each time "
            + "the spectated pilot resets, so their objects line up with what the pilot sees. "
            + "Best-effort; network latency can still cause brief clipping. On by default; set to "
            + "false to disable. Takes effect on the next game start.");

        try { SpectatorSync.Install(_harmony, _spectatorSyncEnabled.Value); }
        catch (System.Exception ex) { Log.LogError($"SpectatorSync.Install failed: {ex}"); }

#if !MO_RACE
        LoadEditorAssets();
#endif
    }


    private void OnDestroy()
    {
        // Intentionally NOT calling _harmony.UnpatchSelf() / _assetBundle.Unload() here.
        // The current game build destroys this MonoBehaviour very early (during the
        // bootstrap-scene unload, well before flight). Tearing down the Harmony patches
        // and asset bundle at that point silently disabled the entire mod for the rest
        // of the session. The patches are static and continue functioning without us;
        // the asset bundle is referenced by editor windows attached on demand.
    }

    // A blueprint carries MovingObjects config if it has animation options/steps, trigger options,
    // or a group id — mirrors the null-checks InjectPlayers uses.
    private static bool HasMoContent(TrackBlueprint blueprint)
    {
        return blueprint != null
               && (blueprint.mo_animationOptions != null
                   || blueprint.mo_triggerOptions != null
                   || blueprint.mo_animationSteps?.Count > 0
                   || !string.IsNullOrEmpty(blueprint.mo_groupId));
    }

    // Highest mo_minModVersion stamped across the track's items, or null if none is stamped
    // (older/un-stamped tracks — always treated as compatible). Unparseable stamps are ignored.
    private static System.Version RequiredVersion(IEnumerable<Component> flags)
    {
        System.Version required = null;
        foreach (var flag in flags)
        {
            var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(flag);
            var stamp = blueprint?.mo_minModVersion;
            if (string.IsNullOrEmpty(stamp) || !System.Version.TryParse(stamp, out var version))
                continue;
            if (required == null || version > required)
                required = version;
        }

        return required;
    }

    // Customizable Show-Text display time. Liftoff's native show-text trigger flashes its message for
    // a fixed ~1s with no exposed duration knob (the display is driven by an obfuscated runtime
    // manager whose show method takes only the text). When an author sets mo_textDisplayTime > 0 we
    // take over the display: render the same message ourselves for that duration (ShowTextOverlay) and
    // skip the game's default show. Left at 0, the game's default behaviour is untouched. Patched by
    // name only — there is a single OnDroneEnter overload, and its drone parameter is an obfuscated
    // (unnameable) type. Wrapped defensively: on any failure we fall back to the game's own display.
    // Patched by name (GameCompat): the item is TrackItemShowTextTrigger in 1.x and
    // TrackItemTextTrigger in 2.0, where the text is on the blueprint, not a separate action.
    private static bool ShowTextOnDroneEnter(Component __instance)
    {
        try
        {
            var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(__instance);
            var seconds = blueprint?.mo_textDisplayTime ?? 0f;
            if (seconds <= 0f)
                return true; // no custom duration → let the game show its default message

            var text = blueprint.GetType().GetField("displayText")?.GetValue(blueprint) as string;
            if (string.IsNullOrEmpty(text))
                text = ReflectionUtils.GetPrivateFieldValueByType<ShowTextTrackItemAction>(__instance)?.displayText;
            if (string.IsNullOrEmpty(text))
                return true;

            ShowTextOverlay.Instance.Show(text, seconds);
            return false; // we rendered it ourselves; skip the game's default show
        }
        catch (System.Exception ex)
        {
            Log.LogWarning($"Show-Text custom duration failed, using game default: {ex.Message}");
            return true;
        }
    }

    // Flag-cache chokepoints. Every add and remove of a track item passes through these two, so they
    // keep EditorUtils.FindAllFlags honest in both builds; the editor's undo capture hooks the same
    // methods separately (Plugin.Editor.cs).
    // Patched by name on 1.x's TrackEditor (GameCompat): 2.0 has none, and the race build rescans
    // the items on every reset anyway.
    private static void InvalidateFlags() => EditorUtils.InvalidateFlagsCache();

    // Drone-reset hooks were originally a Harmony patch on FlightManager.ResetDroneRoutine.
    // That coroutine still exists in the current Assembly-CSharp.dll but is dead code: the
    // refactored flight manager drives reset through Reset() / IDroneResetHandle and raises
    // the parameterless Action events below instead. We subscribe to those events from a
    // postfix on FlightManager.Start, which is reliably called once per flight session.
    private static FlightManager _hookedFlightManager;

    // Exposed so HazardContact can crash the drone via the active flight manager.
    internal static FlightManager HookedFlightManager => _hookedFlightManager;

    [HarmonyPostfix]
    [HarmonyPatch(typeof(FlightManager), "Start")]
    private static void OnFlightManagerStart(FlightManager __instance)
    {
        if (_hookedFlightManager == __instance)
            return;
        _hookedFlightManager = __instance;
        __instance.onDroneResetStart += OnDroneResetStart;
        __instance.onDroneResetDone += OnDroneResetDone;

        // Report the physics step actually in force during flight. Trigger/checkpoint
        // detection is capped at this rate (see TriggerBehavior), so knowing it explains
        // detection granularity. Logged here rather than at plugin load because the menu
        // scene may run a different fixedDeltaTime than flight.
        Log.LogInfo(
            $"Physics step: fixedDeltaTime={Time.fixedDeltaTime:F5}s ({1f / Time.fixedDeltaTime:F1} Hz)");
    }

    // Spectator sync re-runs the local reset path when the pilot being watched resets (see
    // Multiplayer/SpectatorSync.cs). Exposed rather than duplicated: both are idempotent and must
    // stay behaviourally identical to a real local reset.
    internal static void RunDroneResetStart() => OnDroneResetStart();

    internal static void RunDroneResetDone() => OnDroneResetDone();

    private static void OnDroneResetStart()
    {
        foreach (var p in FindObjectsOfType<AnimationPlayer>())
        {
            p.enabled = false;
            p.Restart();
        }
        foreach (var p in FindObjectsOfType<PhysicsPlayer>())
        {
            p.enabled = false;
            p.Restart();
        }

        // Re-arm per-flight trigger state (one-shot gates, cooldowns, sequential counters).
        foreach (var t in FindObjectsOfType<TriggerBehavior>())
            t.ResetState();
    }

    private static void OnDroneResetDone()
    {
        // Run injection on every drone-reset-done. The Add* / GroupFlags helpers
        // below are individually idempotent (each checks for the component or
        // group GameObject it would create and bails out if it's already there),
        // so this is cheap on subsequent resets and only does real work when the
        // track has changed and new flag GameObjects are present.
        //
        // Rescan rather than trust the flag cache. Loading a track for flight doesn't necessarily pass
        // through the editor's add/remove chokepoints, so a cache built on the previous track (or
        // empty from the menu) would leave the new track's objects standing still.
        EditorUtils.InvalidateFlagsCache();
        var flags = EditorUtils.FindAllFlags();

        // Forward-compatibility gate: if this track was authored with a newer, potentially breaking
        // mod build than the one installed, don't inject any players — leave every object static
        // rather than mis-play a partial animation. Un-stamped/older tracks return null and run
        // normally.
        var required = RequiredVersion(flags);
        if (required != null && RunningVersion < required)
        {
            if (!required.Equals(_lastVersionBlockLogged))
            {
                Log.LogWarning(
                    $"This track needs {PluginInfo.PLUGIN_NAME} {required} or newer, but "
                    + $"{PluginInfo.PLUGIN_VERSION} is installed — moving-object animation disabled. "
                    + "Please update the mod.");
                _lastVersionBlockLogged = required;
            }
            return;
        }
        _lastVersionBlockLogged = null;

        var groupRoots = ComputeGroupRoots(flags);
        GroupFlags(flags, groupRoots);
        InjectPlayers(flags, groupRoots);

        foreach (var p in FindObjectsOfType<AnimationPlayer>()) p.enabled = true;
        foreach (var p in FindObjectsOfType<PhysicsPlayer>()) p.enabled = true;

        AttachDroneTrajectories();
    }

    // Triggers (see TriggerBehavior) are detected via OnTriggerEnter, which only fires
    // when the drone overlaps the trigger collider on some FixedUpdate step. A fast
    // enough drone can tunnel completely through the volume between two physics steps
    // and the trigger (e.g. teleport) never fires. So each drone gets a DroneTrajectory
    // that samples its path every step, and TriggerBehavior sweeps that path against its
    // own colliders. Attaching is idempotent (one component per drone object); the game
    // spawns a fresh drone on every reset, which is why this runs on every reset. Drones
    // are identified the same way TriggerBehavior does: by the "Drone" layer plus an
    // attached rigidbody.
    private static void AttachDroneTrajectories()
    {
        var droneLayer = LayerMask.NameToLayer("Drone");
        if (droneLayer < 0)
            return;

        var seen = new HashSet<Rigidbody>();
        foreach (var collider in FindObjectsOfType<Collider>())
        {
            if (collider.gameObject.layer != droneLayer)
                continue;

            var body = collider.attachedRigidbody;
            if (body == null || !seen.Add(body))
                continue;

            if (body.GetComponent<DroneTrajectory>() != null)
                continue;

            body.gameObject.AddComponent<DroneTrajectory>();
            Log.LogDebug($"Attached trajectory sampler to drone rigidbody '{body.name}'");
        }
    }

    private static void AddPhysics(TrackBlueprint blueprint, Component flag, bool waitForTrigger)
    {
        if (flag.gameObject.GetComponent<PhysicsPlayer>() != null)
            return;

        Log.LogInfo($"Item with physics detected: {blueprint}, {flag}");

        var player = flag.gameObject.AddComponent<PhysicsPlayer>();
        player.options = blueprint.mo_animationOptions;
        player.waitForTrigger = waitForTrigger;

        // Only the group root (the flag carrying mo_animationOptions) reaches here, so it gets the
        // single Rigidbody. GroupFlags has already transform-parented the other members underneath
        // it, so they act as compound colliders of that one body — no nested rigidbodies. Prepare
        // every collider in the assembly so the whole group collides, not just the root.
        if (!string.IsNullOrEmpty(blueprint.mo_groupId))
        {
            foreach (var groupCollider in flag.GetComponentsInChildren<Collider>(true))
                PreparePhysicsCollider(groupCollider);
            return;
        }

        PreparePhysicsCollider(flag.GetComponentInChildren<Collider>());
    }

    // A collider that belongs to a moving object's dynamic (non-kinematic) Rigidbody has two
    // requirements the placed decorative item doesn't meet on its own:
    //  - it must be enabled (placed items often ship with their collider off), and
    //  - a MeshCollider must be convex. Unity silently drops a non-convex MeshCollider from a
    //    non-kinematic Rigidbody, so the body falls through surfaces or slides instead of rolling.
    //    Convex-hulling each half-sphere mesh is what lets a grouped sphere roll as one ball.
    private static void PreparePhysicsCollider(Collider collider)
    {
        if (collider == null)
            return;

        if (collider is MeshCollider meshCollider)
            meshCollider.convex = true;

        if (!collider.enabled)
        {
            collider.enabled = true;
            collider.gameObject.layer = LayerMask.NameToLayer("Ghost");
        }
    }

    private static void AddAnimation(TrackBlueprint blueprint, Component flag, bool waitForTrigger)
    {
        if (flag.gameObject.GetComponent<AnimationPlayer>() != null)
            return;

        Log.LogInfo($"Item with animation detected: {blueprint}, {flag}");

        var player = flag.gameObject.AddComponent<AnimationPlayer>();
        // A spinner/orbit-only object may carry no step list; the player iterates steps on init.
        player.steps = blueprint.mo_animationSteps ?? new List<MO_Animation>();
        player.options = blueprint.mo_animationOptions;

        player.phaseSeed = PhaseSeed(blueprint);

        var action = (MO_TriggerAction)blueprint.mo_animationOptions.triggerAction;
        // Stop-mode targets run from load so the trigger has something to halt; Restart-mode
        // targets stay dormant until triggered.
        player.waitForTrigger = waitForTrigger && action != MO_TriggerAction.Stop;
    }

    // Per-object seed for the randomized phase offset. It must be identical on every client that
    // loads this track, or a spectator's objects can never match the pilot's.
    //
    // instanceID is the natural key: the editor assigns it once (LastInstanceId + 1) and it is
    // serialized into the track XML, so it survives a save/load round-trip identically everywhere.
    // The authored position is the fallback for anything that never got one (0 is the unset value —
    // real ids start at 1). Position is quantized to 1mm first: it is stored as a float and a track
    // file round-trips through text, so hashing the raw bits would risk two clients disagreeing on
    // the last digit and desyncing the very objects this is meant to align.
    // (2.0's instanceID is a string: a 1.x track's ids read as the same numbers, and 2.0's own are
    // hashed. See GameCompat.IdSeed.)
    internal static int PhaseSeed(TrackBlueprint blueprint)
    {
        var seed = GameCompat.IdSeed(blueprint);
        if (seed != 0)
            return seed;

        var pos = blueprint.position;
        var x = Mathf.RoundToInt(pos.x * 1000f);
        var y = Mathf.RoundToInt(pos.y * 1000f);
        var z = Mathf.RoundToInt(pos.z * 1000f);
        return unchecked((x * 73856093) ^ (y * 19349663) ^ (z * 83492791));
    }

    private static bool AddTrigger(TrackBlueprint blueprint, Component flag)
    {
        var options = blueprint.mo_triggerOptions;

        var waitForTrigger = !string.IsNullOrEmpty(options.triggerName);

        var existingName = flag.gameObject.GetComponent<TriggerName>();
        if (waitForTrigger && existingName == null)
        {
            flag.gameObject.AddComponent<TriggerName>().triggerName = options.triggerName;
            Log.LogInfo($"Item with trigger detected: {options.triggerTarget}/{options.triggerName}, {flag}");
        }

        // A trigger behaviour is needed for a teleport/animation target OR for a standalone
        // in-place effect (boost/brake gate, wind volume) that has no target.
        if (!string.IsNullOrEmpty(options.triggerTarget) || options.boostEnabled || options.windEnabled)
        {
            var checkpointTrigger = GameCompat.TriggerCollider(flag);
            if (checkpointTrigger != null && checkpointTrigger.gameObject.GetComponent<TriggerBehavior>() == null)
            {
                var trigger = checkpointTrigger.gameObject.AddComponent<TriggerBehavior>();
                trigger.triggerTarget = options.triggerTarget;
                if (options.triggerMinSpeed > 0)
                    trigger.triggerMinSpeed = options.triggerMinSpeed;
                if (options.triggerMaxSpeed > 0)
                    trigger.triggerMaxSpeed = options.triggerMaxSpeed;
                trigger.triggerTeleport = options.triggerTeleport;
                trigger.seamlessTeleport = options.seamlessTeleport;
                trigger.exitSpeed = options.exitSpeed;
                trigger.triggerOnce = options.triggerOnce;
                trigger.triggerCooldown = options.triggerCooldown;
                trigger.sequentialTargets = options.sequentialTargets;
                trigger.boostEnabled = options.boostEnabled;
                trigger.speedMultiplier = options.speedMultiplier;
                trigger.targetSpeed = options.targetSpeed;
                trigger.windEnabled = options.windEnabled;
                trigger.forceVector = options.forceVector;
                trigger.forceMode = options.forceMode;
                trigger.forceLocalSpace = options.forceLocalSpace;
                trigger.routeBySpeed = options.routeBySpeed;
                trigger.routeSpeedThreshold = options.routeSpeedThreshold;
                trigger.playSoundOnTrigger = options.playSoundOnTrigger;
            }
        }

        return waitForTrigger;
    }

    private static void InjectPlayers(IEnumerable<Component> flags, Dictionary<string, GameObject> groupRoots)
    {
        foreach (var flag in flags)
        {
            var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(flag);

            var waitForTrigger = false;
            if (blueprint?.mo_triggerOptions != null)
                waitForTrigger = AddTrigger(blueprint, flag);

            // In a group, only the elected root drives motion; the other members are transform-parented
            // under it by GroupFlags and ride along as its compound body. Give every member its own
            // player and each gets its own kinematic Rigidbody, all of them driving the shared body
            // pose toward their own captured _initPosition — they fight and the group locks up. That is
            // exactly why honk's fan (shaft + 4 blades, all five carrying animation config) span in
            // preview, which uses a single follow-driver, yet froze in flight. So skip the motion
            // player for non-root grouped members. Triggers and hazard-on-contact don't add a
            // competing body, so they still apply per member.
            var isNonRootGroupMember =
                !string.IsNullOrEmpty(blueprint?.mo_groupId)
                && groupRoots.TryGetValue(blueprint.mo_groupId, out var root)
                && root != flag.gameObject;

            if (!isNonRootGroupMember)
            {
                if (blueprint?.mo_animationOptions?.simulatePhysics == true)
                    AddPhysics(blueprint, flag, waitForTrigger);
                // Continuous modes (spinner / orbit) run without a step list, so gate on them too —
                // otherwise a spinner-only object gets no AnimationPlayer and never rotates in flight
                // (it still previews in the editor, which attaches a player unconditionally).
                else if (blueprint?.mo_animationSteps?.Count > 0
                         || blueprint?.mo_animationOptions?.spinnerEnabled == true
                         || blueprint?.mo_animationOptions?.orbitEnabled == true)
                    AddAnimation(blueprint, flag, waitForTrigger);
            }

            // Hazard-on-contact turns the moving object into a drone-killer (idempotent).
            if (blueprint?.mo_animationOptions?.killOnContact == true &&
                flag.gameObject.GetComponent<HazardContact>() == null)
                flag.gameObject.AddComponent<HazardContact>();
        }
    }

    // One motion driver per group: the elected member is the root that GroupFlags parents the others
    // under and that InjectPlayers gives the single player. The driver MUST be a member that actually
    // carries motion, i.e. one InjectPlayers will really give a player to (physics / spinner / orbit /
    // keyframe steps). Electing merely "the first member with non-null options" was the bug behind
    // honk's frozen chamber: a group built from copies (copy/paste/stamp deep-clone the whole blueprint,
    // MO config included) can carry a non-null but motionless mo_animationOptions on several pieces. If
    // such a motionless piece won, the root failed InjectPlayers' gate and got no player, while the real
    // spinner/step member was skipped as a non-root member — so the group stood still in flight though
    // every piece previewed fine (the editor drives the selected member directly). Prefer a motion-
    // carrying member; fall back to any non-null-options member so motionless groups behave as before.
    // First-in-stable-order within each tier keeps the choice deterministic across resets, so the same
    // member wins every reset and GroupFlags' idempotent "already grouped?" check stays valid.
    //
    // NOTE: this is still ONE driver per group. Two members with different motions (e.g. a spinner on
    // one piece and a 90-degree step door on another) cannot both play in flight — only the elected
    // root moves. Independent motions need to live in separate groups (or stay ungrouped).
    private static Dictionary<string, GameObject> ComputeGroupRoots(IEnumerable<Component> flags)
    {
        var roots = new Dictionary<string, GameObject>();
        var rootHasMotion = new Dictionary<string, bool>();

        foreach (var flag in flags)
        {
            var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(flag);
            if (string.IsNullOrEmpty(blueprint?.mo_groupId) || blueprint.mo_animationOptions == null)
                continue;

            var groupId = blueprint.mo_groupId;
            var hasMotion = HasMotion(blueprint);

            // First member seeds a provisional root; a later motion-carrying member upgrades a
            // motionless provisional root (but never displaces an already motion-carrying one).
            if (!roots.ContainsKey(groupId))
            {
                roots[groupId] = flag.gameObject;
                rootHasMotion[groupId] = hasMotion;
            }
            else if (hasMotion && !rootHasMotion[groupId])
            {
                roots[groupId] = flag.gameObject;
                rootHasMotion[groupId] = true;
            }
        }

        return roots;
    }

    // A group member drives motion in flight only if InjectPlayers would give it a player: a physics
    // body, or an animation (continuous spinner / orbit, or a keyframe step list). Mirrors the gate in
    // InjectPlayers exactly so the elected root is guaranteed to receive a player.
    private static bool HasMotion(TrackBlueprint blueprint)
    {
        var options = blueprint.mo_animationOptions;
        if (options == null)
            return false;
        return options.simulatePhysics
               || options.spinnerEnabled
               || options.orbitEnabled
               || blueprint.mo_animationSteps?.Count > 0;
    }

    private static void GroupFlags(IEnumerable<Component> flags, Dictionary<string, GameObject> rootObjects)
    {
        var groups = new Dictionary<string, List<GameObject>>();

        foreach (var flag in flags)
        {
            var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(flag);
            if (string.IsNullOrEmpty(blueprint?.mo_groupId))
                continue;

            var groupId = blueprint.mo_groupId;
            if (groups.TryGetValue(groupId, out var list))
                list.Add(flag.gameObject);
            else
                groups[groupId] = new List<GameObject> { flag.gameObject };
        }

        foreach (var (groupId, gameObjects) in groups)
        {
            if (gameObjects.Count == 1 || !rootObjects.ContainsKey(groupId))
                continue;

            var rootObj = rootObjects[groupId];

            var groupName = "MO_Group_" + groupId;
            // Idempotency: if this group GameObject already exists under the
            // root, the flags are already parented and there is nothing to do.
            // We can't use GameObject.Find here because group names recur across
            // levels; check the current root's children directly.
            if (rootObj.transform.Find(groupName) != null)
                continue;

            var groupObject = new GameObject(groupName);
            groupObject.transform.parent = rootObj.transform;
            groupObject.transform.position = rootObj.transform.position;
            groupObject.transform.rotation = rootObj.transform.rotation;

            foreach (var o in gameObjects)
            {
                // Skip the root itself: it is the parent of groupObject, so reparenting it under
                // groupObject would ask Unity to make it its own descendant (a transform cycle).
                if (o == rootObj)
                    continue;
                o.transform.parent = groupObject.transform;
            }
        }
    }
}
