// SPDX-License-Identifier: MIT
// The Kiln assemblies a mod may compile against beside Kiln.Api. Kiln.Sdk compiles this file too, so the build and the
// loader give the same answer. A new folder under managed/services goes in here (LibraryKilnServicesTests fails until it does).
namespace Kiln.Host;

/// <summary>Every service assembly the SDK offers through <c>KilnServices</c>. They all live in <c>kiln/host</c>, one copy
/// shared by every mod. Kiln.Host, Kiln.Sdk, Kiln.TestKit and the teaching service Kiln.Example are not offered.</summary>
internal static class KilnServiceAssemblies
{
    /// <summary>The names, sorted. Kiln.Game and Kiln.Testing have their own projects outside managed/services.</summary>
    internal static readonly string[] Names =
    [
        "Kiln.Abilities", "Kiln.Assets", "Kiln.Audio", "Kiln.Blocks", "Kiln.Build", "Kiln.Camera", "Kiln.Chat", "Kiln.Client",
        "Kiln.Combat", "Kiln.Content", "Kiln.CreatureControl", "Kiln.Creatures", "Kiln.DevTools", "Kiln.Eml", "Kiln.Game",
        "Kiln.Gameplay", "Kiln.Gate", "Kiln.Hooks", "Kiln.Items", "Kiln.Map", "Kiln.Markers", "Kiln.ModValues", "Kiln.Network",
        "Kiln.Permissions", "Kiln.Pets", "Kiln.PlayerAnim", "Kiln.Players", "Kiln.Queries", "Kiln.Quests", "Kiln.Registry",
        "Kiln.Replication", "Kiln.Rules", "Kiln.Saves", "Kiln.Settings", "Kiln.Sigs", "Kiln.Skills", "Kiln.Spawn",
        "Kiln.Systems", "Kiln.Taming", "Kiln.Terrain", "Kiln.Testing", "Kiln.Time", "Kiln.Tools", "Kiln.Ui", "Kiln.Vfx",
        "Kiln.Visuals", "Kiln.World",
    ];

    /// <summary>The first Kiln that loads a mod with a <c>libraries</c> contract and any of these. Older ones refuse it.</summary>
    internal const string FirstKilnForContracts = "0.2.0-dev.33.27";

    internal static bool Contains(string assembly) => Array.IndexOf(Names, assembly) >= 0;
}
