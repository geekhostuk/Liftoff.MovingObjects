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

    // A track item with Moving Objects data, read once for each reset.
    private sealed class MoItem
    {
        public Component Flag;
        public TrackBlueprint Blueprint;
        public MO_AnimationOptions Options;
        public TrackOrder Order;

        public GameObject Object => Flag.gameObject;
        public string GroupId => Blueprint.mo_groupId;
    }

    // An item's animation options. One with steps but none (a file edited by hand, or made by another
    // tool) plays them with every option at its default: up to 1.4.0 it threw part-way through the
    // drone reset, and the drone never came back. Null for an item with neither.
    private static MO_AnimationOptions OptionsOf(TrackBlueprint blueprint)
    {
        return blueprint.mo_animationOptions
               ?? (blueprint.mo_animationSteps?.Count > 0 ? new MO_AnimationOptions() : null);
    }

    // Everything on the track with Moving Objects data, in the track's own order (TrackOrder), and the
    // highest mo_minModVersion stamped on any item: null if none is (older/un-stamped tracks — always
    // treated as compatible). Unparseable stamps are ignored.
    private static List<MoItem> ReadItems(out System.Version required)
    {
        var items = new List<MoItem>();
        System.Version highest = null;
        foreach (var flag in EditorUtils.FindAllFlags())
        {
            Try("read", flag, () =>
            {
                var blueprint = ReflectionUtils.GetPrivateFieldValueByType<TrackBlueprint>(flag);
                if (System.Version.TryParse(blueprint?.mo_minModVersion, out var version)
                    && (highest == null || version > highest))
                    highest = version;
                if (HasMoContent(blueprint))
                    items.Add(new MoItem
                    {
                        Flag = flag, Blueprint = blueprint, Options = OptionsOf(blueprint),
                        Order = GameCompat.Order(blueprint)
                    });
            });
        }

        required = highest;
        return items.OrderBy(item => item.Order).ToList();
    }

    // Everything here runs inside the game's own drone reset, and an exception that reaches it ends
    // the reset: no drone, until the track is left. So each item, and each stage, stands alone: what
    // fails is named in the log and left as it is.
    private static void Try(string what, Component item, System.Action act)
    {
        try
        {
            act();
        }
        catch (System.Exception ex)
        {
            Log.LogError($"Could not {what} {(item == null ? "the moving objects" : ItemName.Of(item))}: {ex}");
        }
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

    // The game raises these two events from its own reset coroutine (FlightManager.ResetDroneRoutine,
    // on Liftoff 1.x and 2.0): onDroneResetStart before the screen fades out and the old drone goes,
    // onDroneResetDone once the new one is built and the screen is back, just before it's armed. We
    // subscribe from a postfix on FlightManager.Start, which is reliably called once per flight
    // session.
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

    // How long this PC's last reset took, from its start to its end. 0 until it has done one.
    internal static float LastResetSeconds { get; private set; }

    private static float _resetStartedAt = float.NaN;

    private static void OnDroneResetStart()
    {
        _resetStartedAt = Time.unscaledTime;
        // Our own reset: whatever was waiting on a pilot we were watching no longer applies.
        Try("stop following the spectated pilot for", null, SpectatorSync.Cancel);
        RunDroneResetStart();
    }

    private static void OnDroneResetDone()
    {
        if (!float.IsNaN(_resetStartedAt))
            LastResetSeconds = Time.unscaledTime - _resetStartedAt;
        _resetStartedAt = float.NaN;
        RunDroneResetDone();
    }

    // Spectator sync runs these two when the pilot being watched resets (see
    // Multiplayer/SpectatorSync.cs). Exposed rather than duplicated: both are idempotent and must
    // stay behaviourally identical to a real local reset.
    //
    // The start of a reset puts every object back and holds it there; the end starts them all.
    internal static void RunDroneResetStart()
    {
        Try("put back", null, MotionClock.RestAll);

        // Re-arm per-flight trigger state (one-shot gates, cooldowns, sequential counters).
        Try("re-arm the triggers of", null, () =>
        {
            foreach (var trigger in FindObjectsOfType<TriggerBehavior>())
                Try("re-arm", trigger, trigger.ResetState);
        });
    }

    internal static void RunDroneResetDone()
    {
        Try("set up", null, SetUpItems);
        Try("start", null, MotionClock.BeginAll);
        Try("follow the drones for", null, AttachDroneTrajectories);
    }

    private static void SetUpItems()
    {
        // Run injection on every drone-reset-done. The Add* / GroupItems helpers
        // below are individually idempotent (each checks for the component or
        // group GameObject it would create and bails out if it's already there),
        // so this is cheap on subsequent resets and only does real work when the
        // track has changed and new flag GameObjects are present.
        //
        // Rescan rather than trust the flag cache. Loading a track for flight doesn't necessarily pass
        // through the editor's add/remove chokepoints, so a cache built on the previous track (or
        // empty from the menu) would leave the new track's objects standing still.
        EditorUtils.InvalidateFlagsCache();
        var items = ReadItems(out var required);

        // Forward-compatibility gate: if this track was authored with a newer, potentially breaking
        // mod build than the one installed, don't inject any players — leave every object static
        // rather than mis-play a partial animation. Un-stamped/older tracks return null and run
        // normally.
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

        var groupRoots = ComputeGroupRoots(items);
        GroupItems(items, groupRoots);
        InjectPlayers(items, groupRoots);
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

    private static void AddPhysics(MoItem item, bool waitForTrigger)
    {
        var (blueprint, flag) = (item.Blueprint, item.Flag);
        if (flag.gameObject.GetComponent<PhysicsPlayer>() != null)
            return;

        Log.LogInfo($"Item with physics detected: {blueprint}, {flag}");

        var player = flag.gameObject.AddComponent<PhysicsPlayer>();
        player.startsItself = false;
        player.options = item.Options;
        player.waitForTrigger = waitForTrigger;

        // Only the group root (the flag carrying mo_animationOptions) reaches here, so it gets the
        // single Rigidbody. GroupItems has already transform-parented the other members underneath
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

    private static void AddAnimation(MoItem item, bool waitForTrigger)
    {
        var (blueprint, flag) = (item.Blueprint, item.Flag);
        if (flag.gameObject.GetComponent<AnimationPlayer>() != null)
            return;

        Log.LogInfo($"Item with animation detected: {blueprint}, {flag}");

        var player = flag.gameObject.AddComponent<AnimationPlayer>();
        player.startsItself = false;
        // A spinner/orbit-only object may carry no step list; the player iterates steps on init.
        player.steps = blueprint.mo_animationSteps ?? new List<MO_Animation>();
        player.options = item.Options;

        player.phaseSeed = PhaseSeed(blueprint);

        var action = (MO_TriggerAction)item.Options.triggerAction;
        // Stop-mode targets run from load so the trigger has something to halt; Restart-mode
        // targets stay dormant until triggered.
        player.waitForTrigger = waitForTrigger && action != MO_TriggerAction.Stop;
    }

    // Per-object seed for the randomized phase offset. It must be identical on every client that
    // loads this track, or a spectator's objects can never match the pilot's: the item's id, which is
    // serialized into the track XML, or failing that its authored position (see MoHash.Seed).
    internal static int PhaseSeed(TrackBlueprint blueprint)
    {
        var pos = blueprint.position;
        return MoHash.Seed(GameCompat.InstanceId(blueprint), pos.x, pos.y, pos.z);
    }

    private static void AddTrigger(TrackBlueprint blueprint, Component flag)
    {
        var options = blueprint.mo_triggerOptions;

        var waitForTrigger = !string.IsNullOrEmpty(options.triggerName);

        var existingName = flag.gameObject.GetComponent<TriggerName>();
        if (waitForTrigger && existingName == null)
        {
            var name = flag.gameObject.AddComponent<TriggerName>();
            name.triggerName = options.triggerName;
            name.order = GameCompat.Order(blueprint);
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
    }

    private static void InjectPlayers(IEnumerable<MoItem> items, Dictionary<string, GameObject> groupRoots)
    {
        var itemList = items as IReadOnlyCollection<MoItem> ?? items.ToList();
        // The objects that kill by themselves, and the roots that do it for items of their group.
        var killers = new HashSet<GameObject>(itemList.Where(item => item.Options?.killOnContact == true).Select(item => item.Object));
        var moving = new HashSet<GameObject>(itemList.Where(HasMotion).Select(item => item.Object));
        var killingMembers = new Dictionary<GameObject, List<MoItem>>();

        foreach (var item in itemList)
        {
            // Its trigger, its motion and its hazard, each whether or not the others could be set up.
            var waitForTrigger = !string.IsNullOrEmpty(item.Blueprint.mo_triggerOptions?.triggerName);
            if (item.Blueprint.mo_triggerOptions != null)
                Try("set up the trigger of", item.Flag, () => AddTrigger(item.Blueprint, item.Flag));

            // In a group, only the elected root drives motion; the other members are transform-parented
            // under it by GroupItems and ride along as its compound body. Give every member its own
            // player and each gets its own kinematic Rigidbody, all of them driving the shared body
            // pose toward their own captured _initPosition — they fight and the group locks up. That is
            // exactly why honk's fan (shaft + 4 blades, all five carrying animation config) span in
            // preview, which uses a single follow-driver, yet froze in flight. So skip the motion
            // player for non-root grouped members. Triggers don't add a competing body, so they still
            // apply per member; a hazard goes on the root, which has the body (see below).
            GameObject root = null;
            var isNonRootGroupMember =
                !string.IsNullOrEmpty(item.GroupId)
                && groupRoots.TryGetValue(item.GroupId, out root)
                && root != item.Object;

            if (!isNonRootGroupMember && HasMotion(item))
                Try("move", item.Flag, () =>
                {
                    if (item.Options.simulatePhysics)
                        AddPhysics(item, waitForTrigger);
                    else
                        AddAnimation(item, waitForTrigger);
                });

            // Hazard-on-contact turns the moving object into a drone-killer (idempotent). An item its
            // group carries does it from the root: Unity tells the object with the body about a
            // contact, never the item. In a group that doesn't move there is no such body.
            var carried = isNonRootGroupMember && moving.Contains(root) && item.Object.transform.IsChildOf(root.transform);
            switch (HazardRules.PlaceFor(killers.Contains(item.Object), carried, carried && killers.Contains(root)))
            {
                case HazardRules.Place.Item:
                    Try("make a hazard of", item.Flag, () => HazardContact.Put(item.Object));
                    break;
                case HazardRules.Place.Root:
                    if (!killingMembers.TryGetValue(root, out var members))
                        killingMembers[root] = members = new List<MoItem>();
                    members.Add(item);
                    break;
            }
        }

        foreach (var (groupRoot, members) in killingMembers)
            Try("make a hazard in the group of", members[0].Flag,
                () => HazardContact.Put(groupRoot, members.Select(member => member.Object.transform)));
    }

    // One motion driver per group: the elected member is the root that GroupItems parents the others
    // under and that InjectPlayers gives the single player. The driver MUST be a member that actually
    // carries motion, i.e. one InjectPlayers will really give a player to (physics / spinner / orbit /
    // keyframe steps). Electing merely "the first member with non-null options" was the bug behind
    // honk's frozen chamber: a group built from copies (copy/paste/stamp deep-clone the whole blueprint,
    // MO config included) can carry a non-null but motionless mo_animationOptions on several pieces. If
    // such a motionless piece won, the root failed InjectPlayers' gate and got no player, while the real
    // spinner/step member was skipped as a non-root member — so the group stood still in flight though
    // every piece previewed fine (the editor drives the selected member directly). Prefer a motion-
    // carrying member; fall back to any non-null-options member so motionless groups behave as before.
    // First in the track's own order (TrackOrder) within each tier keeps the choice the same on every
    // PC and across resets, so the same member wins every reset and GroupItems' idempotent "already grouped?" check stays valid.
    //
    // NOTE: this is still ONE driver per group. Two members with different motions (e.g. a spinner on
    // one piece and a 90-degree step door on another) cannot both play in flight — only the elected
    // root moves. Independent motions need to live in separate groups (or stay ungrouped).
    private static Dictionary<string, GameObject> ComputeGroupRoots(IEnumerable<MoItem> items)
    {
        var roots = new Dictionary<string, GameObject>();
        var rootHasMotion = new Dictionary<string, bool>();

        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.GroupId) || item.Options == null)
                continue;

            var groupId = item.GroupId;
            var hasMotion = HasMotion(item);

            // First member seeds a provisional root; a later motion-carrying member upgrades a
            // motionless provisional root (but never displaces an already motion-carrying one).
            if (!roots.ContainsKey(groupId))
            {
                roots[groupId] = item.Object;
                rootHasMotion[groupId] = hasMotion;
            }
            else if (hasMotion && !rootHasMotion[groupId])
            {
                roots[groupId] = item.Object;
                rootHasMotion[groupId] = true;
            }
        }

        return roots;
    }

    // Whether an item gets a motion player: a physics body, or an animation. The continuous modes
    // (spinner / orbit) run without a step list. InjectPlayers and the choice of a group's root both
    // ask this, so the root is guaranteed to receive a player.
    private static bool HasMotion(MoItem item)
    {
        return item.Options != null
               && (item.Options.simulatePhysics
                   || item.Options.spinnerEnabled
                   || item.Options.orbitEnabled
                   || item.Blueprint.mo_animationSteps?.Count > 0);
    }

    private static void GroupItems(IEnumerable<MoItem> items, Dictionary<string, GameObject> rootObjects)
    {
        var groups = new Dictionary<string, List<GameObject>>();

        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.GroupId))
                continue;

            if (groups.TryGetValue(item.GroupId, out var list))
                list.Add(item.Object);
            else
                groups[item.GroupId] = new List<GameObject> { item.Object };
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
