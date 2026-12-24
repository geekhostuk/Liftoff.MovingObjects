using System;
using System.Collections.Generic;
using System.Globalization;

namespace Liftoff.MovingObjects.Utils;

// The order of a track's items, for everything that has a "first" one: a portal's exits (route by
// speed, sequential) and which member drives a group. Up to 1.4.0 that was whatever order Unity
// listed them in, which isn't the order they were placed in and needn't be the same on every PC.
//
//   1. Whole-number ids, lowest first. Liftoff 1.x and the JMT Track Builder count them up as items
//      are placed, and Liftoff 2.0 keeps a 1.x track's numbers.
//   2. Then text ids, which 2.0 gives the items it places itself, by their characters. They're
//      random, so this is the same on every PC but isn't the order they were placed in.
//   3. Then items with no id (none, or 0).
//   Ties: position to the millimetre, x then y then z, then the item's type.
//
// No Unity or game type in here: tools/MotionCheck runs it. The Track Builder's copy is
// src/model/trackOrder.ts, checked against the same motion_cases.json.
internal readonly struct TrackOrder : IComparable<TrackOrder>
{
    private enum Kind
    {
        Number,
        Text,
        None
    }

    private readonly Kind _kind;
    private readonly long _number;
    private readonly string _text;
    private readonly double _x;
    private readonly double _y;
    private readonly double _z;
    private readonly string _itemId;

    public TrackOrder(string instanceId, float x, float y, float z, string itemId)
    {
        _text = (instanceId ?? string.Empty).Trim();
        var whole = long.TryParse(_text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _number);
        _kind = _text.Length == 0 || (whole && _number == 0) ? Kind.None : whole ? Kind.Number : Kind.Text;
        _x = Millimetres(x);
        _y = Millimetres(y);
        _z = Millimetres(z);
        _itemId = itemId ?? string.Empty;
    }

    private static double Millimetres(float v) =>
        float.IsNaN(v) || float.IsInfinity(v) ? 0.0 : Math.Floor(v * 1000.0 + 0.5);

    public int CompareTo(TrackOrder other)
    {
        var c = ((int)_kind).CompareTo((int)other._kind);
        if (c == 0 && _kind == Kind.Number)
            c = _number.CompareTo(other._number);
        if (c == 0 && _kind == Kind.Text)
            c = string.CompareOrdinal(_text, other._text);
        if (c == 0)
            c = _x.CompareTo(other._x);
        if (c == 0)
            c = _y.CompareTo(other._y);
        if (c == 0)
            c = _z.CompareTo(other._z);
        return c != 0 ? c : string.CompareOrdinal(_itemId, other._itemId);
    }
}
