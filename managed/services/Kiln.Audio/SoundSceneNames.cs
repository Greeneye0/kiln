// SPDX-License-Identifier: MIT
namespace Kiln;

internal static class SoundSceneNames
{
    internal static readonly ReflectedEnum<SoundScene> Map = new("keen::SoundSceneType", sizeof(byte));
    // A TestKit recording table uses Kiln scene ids. In a game always resolve the reflected names.
    internal static bool Recording;
    internal static bool TryTo(SoundScene scene, out uint raw, out string why)
    {
        if (!Recording) return Map.TryTo(scene, out raw, out why);
        raw = (uint)scene;
        why = "";
        return Enum.IsDefined(scene);
    }
    internal static bool TryFrom(uint raw, out SoundScene scene, out string why)
    {
        if (!Recording) return Map.TryFrom(raw, out scene, out why);
        scene = (SoundScene)raw;
        why = "";
        return Enum.IsDefined(scene);
    }

    // Listed once: a status read does not scan the enum again.
    internal static readonly SoundScene[] Public = Enum.GetValues<SoundScene>();
    private static int _warned;

    internal static void Warn(string why)
    {
        if (Interlocked.Exchange(ref _warned, 1) == 0) AudioLog.Warn(why);
    }
}
