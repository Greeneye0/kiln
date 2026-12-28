// Made by tools/docs-site/snippets.py from docs/kiln/config.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_config_2
{
#line 78 "docs/kiln/config.md"
public enum CompassColour { [Swatch("#F5C558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch("#BE9CDB")] Heather }

public enum Offering
{
    [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark,
    [ItemIcon("Material_T1_Resin")] Resin,
    [ItemIcon("0x6f0139e1")] Amber,             // an item id works too
}

public sealed class AltarSettings
{
    [Comment("The colour of your altar marker on the compass.")]
    public CompassColour CompassColour { get; set; } = CompassColour.Gold;     // a row of colour swatches

    [Comment("The offering the altar ledger tracks.")]
    public Offering TrackedOffering { get; set; } = Offering.Spark;            // a row of item slots

    [Range(40, 240, 10, Unit = "m")]
    public int TrackingRadius { get; set; } = 160;                             // the slider reads "180 m"
}
#line default
}

namespace DocSnippets.docs_config_3
{
#line 133 "docs/kiln/config.md"
public sealed class LootSettings
{
    [Comment("Never picked up."), ItemPicker]
    public List<string> Skip { get; set; } = ["Material_T1_Twigs"];

    [Comment("The bait the trap uses."), ItemPicker("Materials", "Consumables")]
    public uint Bait { get; set; }                          // 0: none
}
#line default
}

namespace DocSnippets.docs_config_4
{
#line 166 "docs/kiln/config.md"
public enum FountainMotion { Still, Fountain, Cascade }

public sealed class FountainSettings
{
    public FountainMotion Motion { get; set; } = FountainMotion.Still;

    [ShowWhen(nameof(Motion), FountainMotion.Fountain, FountainMotion.Cascade)]
    public float Height { get; set; } = 3;   // Hidden while Motion is Still

    public bool OwnLook { get; set; }

    [ShowWhen(nameof(OwnLook))] public string Look { get; set; } = "";
    [ShowWhen(nameof(OwnLook), Greyed = true)] public int Seed { get; set; } = 1;
}

public sealed class WaterSettings
{
    public bool Fountains { get; set; } = true;
    [ShowWhen(nameof(Fountains))] public FountainSettings Garden { get; set; } = new();   // everything in the section
    [Collapsed] public FountainSettings Harbour { get; set; } = new();                     // starts closed
}
#line default
}

namespace DocSnippets.docs_config_5
{
#line 274 "docs/kiln/config.md"
public sealed class LookSettings
{
    [Personal("only changes what you see")] public bool ShowSightRays { get; set; }
    [Range(1, 50)] public float Radius { get; set; } = 15f;      // no hint: an ordinary setting
}

[Personal] public sealed class HudSection { public int Scale { get; set; } = 100; }   // every entry in it, no reason given
#line default
}

namespace DocSnippets.docs_config_6
{
#line 296 "docs/kiln/config.md"
public enum CameraMotion { Full, Calm, Off }

public sealed class RidingSettings
{
    [Personal("how much the riding camera moves", ServerReads = true)]
    public CameraMotion FlightCamera { get; set; } = CameraMotion.Full;
}

public sealed class RidingMod : Mod
{
    private ModConfig<RidingSettings> _riding = null!;

    public override void OnLoad()
    {
        _riding = Config.Register<RidingSettings>(ConfigKind.Common, "riding");
        Events.On<PlayerSettingChangedEvent>(e =>
        {
            if (e.Config == _riding) Apply(e.Player);   // the server's tick thread
        });
    }

    private void Apply(EntityId rider)
    {
        var motion = _riding.PlayerValue<CameraMotion>(rider, "flightCamera");
        Log.Info($"{rider} rides with camera motion {motion}");
    }
}
#line default
}
