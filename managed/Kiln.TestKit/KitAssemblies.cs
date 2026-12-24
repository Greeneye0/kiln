// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.Loader;

namespace Kiln.TestKit;

/// <summary>The Kiln assemblies the kit works with, by name: those of its own load context. The process's list also has
/// what a test loaded into a context of its own: fresh Kiln.* services of a scenario (Kiln.Rules' SkillCostLifecycleTests),
/// which stay there after the unload until a collection ends it, or the Kiln.Game variant of another game build (Kiln.Game's
/// CompatAliasTests).</summary>
internal static class KitAssemblies
{
    /// <summary>The assembly of this name when it is loaded beside the kit, else null.</summary>
    public static Assembly? Loaded(string name) =>
        AssemblyLoadContext.GetLoadContext(typeof(KitAssemblies).Assembly)?.Assemblies.FirstOrDefault(a => a.GetName().Name == name);
}
