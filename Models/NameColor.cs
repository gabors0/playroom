using System;
using System.Collections.Generic;
using System.Linq;

namespace playroom.Models;

/// <summary>
/// Color of a member's name. Rooms share the choice, not an exact color, so every viewer gets a shade
/// that is readable on their own theme.
/// </summary>
public enum NameColor
{
    // the host picks a color nobody else in the room has
    Auto = 0,
    Red = 1,
    Orange = 2,
    Yellow = 3,
    Green = 4,
    Teal = 5,
    Blue = 6,
    Purple = 7,
    Pink = 8,
}

/// <summary>Picks name colors for members who leave the choice to the room.</summary>
public static class NameColors
{
    public static readonly NameColor[] All = Enum.GetValues<NameColor>();

    // neighbours in this order are easy to tell apart, which matters most in small rooms
    private static readonly NameColor[] Order =
    [
        NameColor.Blue, NameColor.Orange, NameColor.Green, NameColor.Pink,
        NameColor.Teal, NameColor.Purple, NameColor.Yellow, NameColor.Red,
    ];

    // keeps a real choice, otherwise returns the least used color
    public static NameColor Resolve(NameColor wanted, IEnumerable<NameColor> used)
    {
        if (wanted != NameColor.Auto && Enum.IsDefined(wanted))
        {
            return wanted;
        }

        var taken = used.ToArray();
        return Order.MinBy(color => taken.Count(t => t == color));
    }
}
