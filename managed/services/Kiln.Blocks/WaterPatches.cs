// SPDX-License-Identifier: MIT

namespace Kiln;

/// <summary>Shared water settings for <see cref="Mod.OnBoot"/>. Stage each result with
/// <c>BootDefinitions.For(boot).Define(name, patch)</c>. Kiln applies the normal resource-patch conflict,
/// validation and join rules. No change is made until the boot generation commits. Since 0.2.0-dev.33.8.</summary>
public static class WaterPatches
{
    /// <summary>Change how the selected voxel material ids interact with water. All other entries keep their
    /// existing behaviour. Pass the same world resource GUID on both sides. Since 0.2.0-dev.33.8.</summary>
    public static ResourcePatchBlock Materials(Guid world, IReadOnlyDictionary<byte, WaterBehaviour> changes)
    {
        if (world == Guid.Empty) throw new ArgumentException("choose a water world resource", nameof(world));
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0) throw new ArgumentException("choose at least one material", nameof(changes));
        var fields = new Dictionary<string, ResourceValue>(StringComparer.Ordinal);
        foreach (var (material, behaviour) in changes)
        {
            if (behaviour is not (WaterBehaviour.Waterproof or WaterBehaviour.SlowDrain or WaterBehaviour.FastDrain or WaterBehaviour.Boil))
                throw new ArgumentOutOfRangeException(nameof(changes), behaviour, $"unknown water behaviour for material {material}");
            // The managed enum has an extra Unknown entry. Resolve by name on the running game's actual enum.
            fields.Add(FormattableString.Invariant($"waterBehaviourTypes[{material}]"), behaviour.ToString());
        }
        return new() { Resource = world, Type = "keen::WaterWorldResource", Set = fields };
    }

    /// <summary>Change the number of container units per charge. Choose a positive divisor of
    /// <see cref="Water.UnitsPerCell"/> so the game's integer conversion stays exact in both directions.
    /// The default charge constant on Items.Fuel remains the stock value. Since 0.2.0-dev.33.8.</summary>
    public static ResourcePatchBlock ChargeAmount(Guid table, int units)
    {
        if (table == Guid.Empty) throw new ArgumentException("choose a balancing table", nameof(table));
        if (units <= 0 || Water.UnitsPerCell % units != 0)
            throw new ArgumentOutOfRangeException(nameof(units), units, $"choose a positive divisor of {Water.UnitsPerCell}");
        return new() { Resource = table, Type = "keen::BalancingTable", Set = { ["waterChargeAmount"] = units } };
    }

    /// <summary>Set the source volume per simulation update on a dispenser template. Preserves its dispenser
    /// mode. A template without the component is refused at boot. Since 0.2.0-dev.33.8.</summary>
    public static ResourcePatchBlock Dispenser(Guid template, uint sourceVolume) =>
        Component(template, "WaterDispenser.sourceVolume", sourceVolume);

    /// <summary>Set the volume removed per simulation update on a drain template. A template without the
    /// component is refused at boot. Since 0.2.0-dev.33.8.</summary>
    public static ResourcePatchBlock Drain(Guid template, uint drainVolume) =>
        Component(template, "WaterDrain.drainVolume", drainVolume);

    private static ResourcePatchBlock Component(Guid template, string path, uint volume)
    {
        if (template == Guid.Empty) throw new ArgumentException("choose an existing template", nameof(template));
        return new() { Resource = template, Type = "keen::ecs::TemplateResource", Set = { [path] = (long)volume } };
    }
}
