namespace Liftoff.MovingObjects;

// Whether a trigger may fire: once for each pass.
//
// Up to 1.4.0 a trigger was ready again as soon as any part of the drone left it. On a thin trigger
// that's while the drone is still going through: a second collider coming in, or the swept check
// seeing the drone's centre cross a step later, fired it again (two boosts, two hops of a sequential
// portal). Now it's ready again only when the whole drone is clear of it.
//
// The step it becomes ready in is still the tail of that pass, so its stretch of path isn't looked at
// (see TriggerBehavior.FixedUpdate). No Unity type in here: tools/MotionCheck flies simulated passes
// through it.
internal sealed class TriggerGate
{
    public bool Armed { get; private set; } = true;

    public void Fire()
    {
        Armed = false;
    }

    // Once a physics step while it isn't armed: how far the middle of the drone that fired it is from
    // the trigger (0 inside it), and how far any part of that drone reaches from its middle.
    public void Observe(double distance, double reach)
    {
        if (distance > reach)
            Rearm();
    }

    public void Rearm()
    {
        Armed = true;
    }
}
