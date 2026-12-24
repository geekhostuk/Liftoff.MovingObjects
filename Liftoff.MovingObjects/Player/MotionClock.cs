using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using Liftoff.MovingObjects.Utils;
using UnityEngine;
using Logger = BepInEx.Logging.Logger;

namespace Liftoff.MovingObjects.Player;

// What a drone reset asks of an object's player, whether it animates or has physics.
internal interface IMotionPlayer
{
    bool WaitsForTrigger { get; }
    bool Running { get; }
    void Rest();
    void Begin(double startTime);
}

// Stops and starts every moving object together, around a drone reset.
//
// A reset takes a while: the screen fades out, the drone is built, the screen fades in. Up to 1.4.0
// objects started over at its beginning, so a door met half a second or more later in its swing than
// on the first flight, by however long this PC took. Now they go back at the beginning and start at
// the end, all from one moment.
internal static class MotionClock
{
    private static readonly ManualLogSource Log =
        Logger.CreateLogSource($"{PluginInfo.PLUGIN_NAME}.{nameof(MotionClock)}");

    // If a reset never ends (the game can drop one half way), the objects start anyway.
    private const float GiveUpSeconds = 10f;

    private static Pump _pump;
    private static bool _resting;
    private static float _giveUpAt = float.PositiveInfinity;

    // When objects were last put back and last started, on the game's clock, and how many times.
    internal static double LastRest { get; private set; }
    internal static double LastBegin { get; private set; }
    internal static int Rests { get; private set; }
    internal static int Begins { get; private set; }

    // The start of a reset: everything back to its placed pose, and held.
    internal static void RestAll()
    {
        _resting = true;
        _giveUpAt = Time.unscaledTime + GiveUpSeconds;
        LastRest = Time.timeAsDouble;
        Rests++;
        EnsurePump();

        ForEach("put back", player => player.Rest());
    }

    // The end of a reset: everything that doesn't wait for a trigger starts. One that does is left
    // alone, as the drone can appear inside a trigger that has already started it. Without a reset
    // before it, only what hasn't started yet does.
    internal static void BeginAll()
    {
        BeginResting();
        _resting = false;
        _giveUpAt = float.PositiveInfinity;
    }

    private static void BeginResting()
    {
        var now = Time.timeAsDouble;
        LastBegin = now;
        Begins++;
        ForEach("start", player =>
        {
            if (!player.WaitsForTrigger && (_resting || !player.Running))
                player.Begin(now);
        });
    }

    // One object that fails is named in the log and left; the rest carry on.
    private static void ForEach(string what, Action<IMotionPlayer> act)
    {
        var players = UnityEngine.Object.FindObjectsOfType<AnimationPlayer>().Cast<Component>()
            .Concat(UnityEngine.Object.FindObjectsOfType<PhysicsPlayer>());
        foreach (var player in players)
        {
            try
            {
                act((IMotionPlayer)player);
            }
            catch (Exception ex)
            {
                Log.LogError($"Could not {what} {ItemName.Of(player)}: {ex}");
            }
        }
    }

    private static void EnsurePump()
    {
        if (_pump != null)
            return;

        var go = new GameObject("MO_MotionClock");
        UnityEngine.Object.DontDestroyOnLoad(go);
        _pump = go.AddComponent<Pump>();
    }

    private sealed class Pump : MonoBehaviour
    {
        private void Update()
        {
            if (Time.unscaledTime < _giveUpAt)
                return;

            _giveUpAt = float.PositiveInfinity;
            Log.LogWarning($"The drone reset hadn't finished after {GiveUpSeconds:F0} s: starting the moving objects");
            // Still resting as far as BeginAll goes, so a late end of the reset starts them again.
            BeginResting();
        }
    }
}
