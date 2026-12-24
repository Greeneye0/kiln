// SPDX-License-Identifier: MIT
// How far a ridden mount leans ahead of the server on its rider's own screen (since 0.2.0-dev.33.28): the mod's numbers, the
// reading, the message on "kiln:riders" and the way into kiln-world (native/services/world/flight_lead_view.h).
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>How far a flying mount may lean ahead of the server on its own rider's screen. What the rider steers reaches the
/// server and comes back as a lean about a tenth of a second plus their ping later; with a lead they see the bank and the nose
/// begin at once. Set it with <see cref="RideSeats.SetFlightLead"/>. Since 0.2.0-dev.33.28.</summary>
/// <remarks>
/// <para>Only the picture of the mount turns, with its rider and what they hold, and only on the rider's screen. Where it
/// flies, what it hits and what everybody else sees stays the server's. A <c>Camera.Follow</c> camera goes by the server's flight, so
/// the horizon stays level.</para>
/// <para>Kiln works out from the rider's stick and view what the next answers of the server will change, and adds only that: it
/// leads toward what the rider asks for, never past the greatest bank, climb and dive given here, adds nothing in a long turn, and is
/// gone after one answer when the flight doesn't follow. Tell it how the mod's own flight leans; the numbers need not be exact.</para>
/// <para>It counts in the air only. Kiln eases it off for a take-off, a landing, a fall, while the ride ends, and for a third of a second
/// after each contact. For a manoeuvre of the mod's own (a barrel roll, a dive) set <see cref="Off"/> and afterwards the lead again.</para>
/// </remarks>
[Experimental("KILNX038")]
public readonly record struct FlightLead
{
    /// <summary>A lead with the defaults named at each property.</summary>
    public FlightLead() { }

    /// <summary>No lead: the mount is drawn as the server sends it.</summary>
    public static FlightLead Off => default;

    /// <summary>The most it banks ahead, in degrees (0 or more; tested up to 90). Default 15. 0: the bank isn't led.</summary>
    public float Bank { get; init; } = 15;

    /// <summary>The most the nose goes ahead, up or down, in degrees (0 or more; tested up to 90). Default 8. 0: the nose isn't led.</summary>
    public float Nose { get; init; } = 8;

    /// <summary>The most it turns to the side ahead, in degrees (0 or more; tested up to 90). Default 0, and best left there: in some of its states the
    /// game's own camera goes after the way the rider faces, and the rider's view steers. A turn shown early can then steer the
    /// flight. With a camera of the mod's own that doesn't happen.</summary>
    public float Turn { get; init; }

    /// <summary>The flight's greatest bank, in degrees (0 or more; tested up to 180): what a held left or right ends in. Default 45. The lead never leans
    /// the mount past it.</summary>
    public float MostBank { get; init; } = 45;

    /// <summary>The flight's steepest climb, in degrees of the nose (0 or more; tested up to 90). Default 30.</summary>
    public float MostClimb { get; init; } = 30;

    /// <summary>The flight's steepest dive, in degrees of the nose (0 or more; tested up to 90). Default 40.</summary>
    public float MostDive { get; init; } = 40;

    /// <summary>How far beside its heading the rider has to look for all of <see cref="MostBank"/>, in degrees (above 0; tested 0.1 to 180), for a flight
    /// that follows the view. Default 35. With 180 the view hardly banks it.</summary>
    public float ViewForFullBank { get; init; } = 35;

    /// <summary>How long the mod's flight takes to lean once the server has the input (0 or more; tested up to 5 seconds). Default 0.6 s. The ping isn't
    /// in here: Kiln measures it.</summary>
    public TimeSpan Answer { get; init; } = TimeSpan.FromSeconds(0.6);

    /// <summary>The point of the body the lean turns about: metres from its feet, X to its right, Y up, Z ahead (tested within ±100 m).
    /// Use the <see cref="FlightVelocity.Pivot"/> of the flight. Default: the feet.</summary>
    public Vector3 Pivot { get; init; }

    /// <summary>How long it takes to come and go when it is set, changed or held back (0 or more; tested up to 10 seconds). Default 0.3 s; less than 0.1 s counts as
    /// 0.1 s, so that it never jumps.</summary>
    public TimeSpan Ease { get; init; } = TimeSpan.FromSeconds(0.3);

    /// <summary>True when nothing is led: <see cref="Bank"/>, <see cref="Nose"/> and <see cref="Turn"/> are 0.</summary>
    public bool IsOff => Bank == 0 && Nose == 0 && Turn == 0;

    /// <summary>In a player's own game: what the lead adds to their mount on their screen now. Any thread. It costs a look-up and a copy;
    /// without a lead it is an empty reading.</summary>
    [ClientOnly]
    [AnyThread]
    public static FlightLeadReading Drawn => RiderViews.ReadLead();

    internal const float MaxPivotMetres = 2_147_483_648f;
    internal const float MaxWireSeconds = 9e11f;

    internal bool Sound =>
        NonNeg(Bank) && NonNeg(Nose) && NonNeg(Turn) && NonNeg(MostBank) && NonNeg(MostClimb) && NonNeg(MostDive) &&
        Positive(ViewForFullBank) && NonNegSeconds(Answer) && ValidPivot(Pivot.X) && ValidPivot(Pivot.Y) &&
        ValidPivot(Pivot.Z) && NonNegSeconds(Ease);

    internal void WarnSoftLimits(ModContext? mod)
    {
        if (IsOff || Tested) return;
        SayUntested(this, mod);
    }

    private bool Tested =>
        Bank <= 90f && Nose <= 90f && Turn <= 90f && MostBank <= 180f && MostClimb <= 90f && MostDive <= 90f &&
        ViewForFullBank is >= 0.1f and <= 180f && Answer <= TimeSpan.FromSeconds(5) && MathF.Abs(Pivot.X) <= 100f &&
        MathF.Abs(Pivot.Y) <= 100f && MathF.Abs(Pivot.Z) <= 100f && Ease <= TimeSpan.FromSeconds(10);

    private static void SayUntested(FlightLead lead, ModContext? mod)
    {
        if (lead.Bank > 90f || lead.Nose > 90f || lead.Turn > 90f)
            SoftLimits.WarnOnce("FlightLead.Angles",
                () => $"RideSeats.SetFlightLead: Bank={lead.Bank:G}, Nose={lead.Nose:G}, Turn={lead.Turn:G} deg exceeds the tested 0..90 deg range; extreme visual lead angles can desynchronize the drawn mount from the server flight",
                mod);
        if (lead.MostBank > 180f || lead.MostClimb > 90f || lead.MostDive > 90f)
            SoftLimits.WarnOnce("FlightLead.Limits",
                () => $"RideSeats.SetFlightLead: MostBank={lead.MostBank:G}, MostClimb={lead.MostClimb:G}, MostDive={lead.MostDive:G} deg exceeds the tested bounds (180/90/90 deg); lead clamps may wrap or distort the drawn attitude",
                mod);
        if (lead.ViewForFullBank is < 0.1f or > 180f)
            SoftLimits.WarnOnce("FlightLead.ViewForFullBank",
                () => $"RideSeats.SetFlightLead: ViewForFullBank={lead.ViewForFullBank:G} deg is outside the tested 0.1..180 deg range; very small values snap bank immediately and values above 180 deg barely respond to view angle",
                mod);
        if (lead.Answer > TimeSpan.FromSeconds(5))
            SoftLimits.WarnOnce("FlightLead.Answer",
                () => $"RideSeats.SetFlightLead: Answer={lead.Answer.TotalSeconds:G} s exceeds the tested 0..5 s range; long answer times make the lead lag behind steering changes",
                mod);
        if (MathF.Abs(lead.Pivot.X) > 100f || MathF.Abs(lead.Pivot.Y) > 100f || MathF.Abs(lead.Pivot.Z) > 100f)
            SoftLimits.WarnOnce("FlightLead.Pivot",
                () => $"RideSeats.SetFlightLead: Pivot=({lead.Pivot.X:G}, {lead.Pivot.Y:G}, {lead.Pivot.Z:G}) m exceeds the tested ±100 m range; a far visual pivot swings the drawn mount far from its collision position",
                mod);
        if (lead.Ease > TimeSpan.FromSeconds(10))
            SoftLimits.WarnOnce("FlightLead.Ease",
                () => $"RideSeats.SetFlightLead: Ease={lead.Ease.TotalSeconds:G} s exceeds the tested 10 s; changes to the lead will blend very slowly",
                mod);
    }

    private static bool NonNeg(float value) => float.IsFinite(value) && value >= 0f;
    private static bool Positive(float value) => float.IsFinite(value) && value > 0f;
    private static bool ValidPivot(float value) => float.IsFinite(value) && MathF.Abs(value) < MaxPivotMetres;
    private static bool NonNegSeconds(TimeSpan value) =>
        value >= TimeSpan.Zero && float.IsFinite((float)value.TotalSeconds) && value.TotalSeconds <= MaxWireSeconds;
}

/// <summary>Whether a <see cref="FlightLead"/> shows on this screen, and if not, why. Since 0.2.0-dev.33.28.</summary>
[Experimental("KILNX038")]
public enum FlightLeadState
{
    /// <summary>The player here rides nothing that has a lead.</summary>
    None = 0,
    /// <summary>It counts. In steady flight it adds nothing all the same.</summary>
    Leading = 1,
    /// <summary>There is one, and it doesn't count now: on the ground, taking off, landing, after a contact, or the ride only begins or ends.</summary>
    Waiting = 2,
    /// <summary>The player's own input can't be read.</summary>
    NoInput = 3,
    /// <summary>Not on this game version, or this isn't a player's game. <c>kiln.log</c> says once what is missing.</summary>
    Unavailable = 4,
}

/// <summary>What a <see cref="FlightLead"/> adds on this screen. Since 0.2.0-dev.33.28.</summary>
[Experimental("KILNX038")]
public readonly record struct FlightLeadReading
{
    /// <summary>Whether it shows, and if not, why.</summary>
    public FlightLeadState State { get; init; }

    /// <summary>The mount, or none.</summary>
    public EntityId Mount { get; init; }

    /// <summary>Degrees of bank added in the last frame, over to the right.</summary>
    public float Bank { get; init; }

    /// <summary>Degrees added to the nose, up.</summary>
    public float Nose { get; init; }

    /// <summary>Degrees added to the heading, to the right.</summary>
    public float Turn { get; init; }

    /// <summary>How long Kiln reckons an answer of the server takes to this screen: the ping, the server's step and the game's own
    /// smoothing. Zero while nothing is drawn.</summary>
    public TimeSpan Delay { get; init; }
}

internal enum RiderLeadWord : byte
{
    Over = 0,   // the mod took it back, or the ride is over
    Held = 1,   // set, but it doesn't count now
    Leads = 2,
}

/// <summary>The server to the rider's own game: how <paramref name="Body"/> may lean ahead there. Again every two seconds; five seconds
/// without a word end it.</summary>
internal readonly record struct RiderLead(EntityId Rider, EntityId Body, RiderLeadWord Word, FlightLead Lead)
{
    internal void Encode(NetWriter w)
    {
        w.Entity(Rider).Entity(Body).Byte((byte)Word);
        var l = Lead;
        foreach (var v in (ReadOnlySpan<float>)[l.Bank, l.Nose, l.Turn, l.MostBank, l.MostClimb, l.MostDive, l.ViewForFullBank,
                     (float)l.Answer.TotalSeconds, l.Pivot.X, l.Pivot.Y, l.Pivot.Z, (float)l.Ease.TotalSeconds])
            w.Single(v);
    }

    internal static RiderLead Decode(ref NetReader r) => new(r.Entity(), r.Entity(), (RiderLeadWord)r.Byte(), new FlightLead
    {
        Bank = r.Single(), Nose = r.Single(), Turn = r.Single(), MostBank = r.Single(), MostClimb = r.Single(), MostDive = r.Single(),
        ViewForFullBank = r.Single(), Answer = Seconds(r.Single()), Pivot = new(r.Single(), r.Single(), r.Single()), Ease = Seconds(r.Single()),
    });

    // From another machine: non-finite, negative, or values too large for TimeSpan become -1, which Sound refuses.
    private static TimeSpan Seconds(float s) => TimeSpan.FromSeconds(float.IsFinite(s) && s >= 0f && s <= FlightLead.MaxWireSeconds ? s : -1);

    internal bool Sound => !Rider.IsNone && !Body.IsNone && Word <= RiderLeadWord.Leads && (Word != RiderLeadWord.Leads || Lead.Sound);
}

internal static unsafe partial class RiderViews
{
    internal const string LeadServiceName = "kiln.internal.flight_lead";
    private const ushort MsgLead = 3;

    // native/services/world/flight_lead.h Hint
    [StructLayout(LayoutKind.Sequential)]
    internal struct LeadHint
    {
        public float Bank, Nose, Turn, MostBank, MostClimb, MostDive, ViewForFullBank, Answer;
        public Vector3 Pivot;
        public float Ease;
    }

    // native/services/world/flight_lead_view.h Reading and Table
    [StructLayout(LayoutKind.Sequential)]
    internal struct LeadReading
    {
        public uint Size, State, Rider, Body;
        public float Bank, Nose, Turn, Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LeadTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<uint, uint, uint, LeadHint*, float, int> Tell;
        public delegate* unmanaged[Cdecl]<LeadReading*, int> Read;
        public nint Without;  // kiln.camera's
    }

    internal static Action<RiderLead>? LeadListening;  // tests

    /// <summary>Server, tick thread: to the rider's own game and nobody else. Never throws.</summary>
    internal static void Tell(RiderLead lead)
    {
        LeadListening?.Invoke(lead);
        if (_channel is not { } channel) return;
        try { _ = channel.SendTo(lead.Rider, lead); }
        catch (Exception e)
        {
            Backend.Current.Log(0, LogLevel.Debug, $"kiln rides: a flight lead was not sent: {e.Message}");
        }
    }

    /// <summary>The rider's own game. False: it draws the mount as the server sends it.</summary>
    internal static bool Draw(RiderLead lead, TimeSpan? roundTrip)
    {
        if (!lead.Sound || Leads is not { } table) return false;
        var l = lead.Lead;
        var hint = new LeadHint
        {
            Bank = l.Bank, Nose = l.Nose, Turn = l.Turn, MostBank = l.MostBank, MostClimb = l.MostClimb, MostDive = l.MostDive,
            ViewForFullBank = l.ViewForFullBank, Answer = (float)l.Answer.TotalSeconds, Pivot = l.Pivot, Ease = (float)l.Ease.TotalSeconds,
        };
        return ((LeadTable*)table)->Tell(lead.Rider.Value, lead.Body.Value, (uint)lead.Word, &hint, (float)(roundTrip?.TotalSeconds ?? -1)) == 0;
    }

    internal static FlightLeadReading ReadLead()
    {
        var reading = new LeadReading { Size = (uint)sizeof(LeadReading) };
        if (Leads is not { } table || ((LeadTable*)table)->Read(&reading) != 0 || reading.State > (uint)FlightLeadState.Unavailable)
            return new() { State = FlightLeadState.Unavailable };
        return new()
        {
            State = (FlightLeadState)reading.State, Mount = new(reading.Body), Bank = reading.Bank, Nose = reading.Nose, Turn = reading.Turn,
            Delay = TimeSpan.FromSeconds(reading.Delay),
        };
    }

    private static nint? Leads
    {
        get
        {
            var table = (LeadTable*)Backend.Current.Service(LeadServiceName, 1);
            return table is null || table->Header.Size < sizeof(LeadTable) || table->Tell is null || table->Read is null ? null : (nint)table;
        }
    }
}
