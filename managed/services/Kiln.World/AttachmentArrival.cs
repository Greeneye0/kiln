// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>How a child travels to its attachment on each screen. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum AttachmentCurve
{
    /// <summary>Equal distances in equal times.</summary>
    Even,
    /// <summary>Start twice as fast and slow to a stop.</summary>
    EaseOut,
}

/// <summary>Draw the child coming from its last picture. The server applies the whole offset immediately. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="Over">How long the way takes on each screen. Must be positive.</param>
/// <param name="MaxDistance">Beyond this distance to the seat in metres, sit at once. Finite and nonnegative. The way on a
/// player's own screen is longer than the one on the server: they have gone on for a whole round trip, and the parent is drawn
/// a little behind. The default of 16 holds for a reach of 4.5 m, a fall at 20 m/s, a parent at 24 m/s and 150 ms each way.</param>
/// <param name="Curve">How the position and shortest turn approach the seat.</param>
public readonly record struct AttachmentEase(TimeSpan Over, float MaxDistance = 16, AttachmentCurve Curve = AttachmentCurve.EaseOut)
{
    internal bool Valid => Over > TimeSpan.Zero && float.IsFinite(MaxDistance) && MaxDistance >= 0 &&
        Curve is AttachmentCurve.Even or AttachmentCurve.EaseOut;
}

/// <summary>What a screen did with the start of an attachment. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public enum AttachmentArrivalState
{
    /// <summary>No such request on this screen, or the attachment has ended.</summary>
    None,
    /// <summary>Waiting for the first picture or the player's answer.</summary>
    Waiting,
    /// <summary>On the way.</summary>
    Easing,
    /// <summary>Reached the seat.</summary>
    Seated,
    /// <summary>Beyond the requested distance. Seated at once.</summary>
    TooFar,
    /// <summary>A missing picture, body or attachment. Use the game's position.</summary>
    NotDrawn,
    /// <summary>No screen, an older Kiln, a point attachment, or no answer.</summary>
    Unavailable,
    /// <summary>The attachment disappeared during the move.</summary>
    Interrupted,
}

/// <summary>One screen's answer, never a rule for damage or dismounting. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
/// <param name="State">What this screen did.</param>
/// <param name="Progress">Share of the way already drawn, from 0 to 1. Also 1 for an immediate seat.</param>
public readonly record struct AttachmentArrival(AttachmentArrivalState State, float Progress)
{
    /// <summary>Still easing into the seat on this screen.</summary>
    public bool Easing => State == AttachmentArrivalState.Easing;

    internal static AttachmentArrival Unavailable => new(AttachmentArrivalState.Unavailable, 1);
}
