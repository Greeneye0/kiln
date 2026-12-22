// SPDX-License-Identifier: MIT
namespace System.Security;

/// <summary>Keeps the caller of a method on the stack. It goes on every Kiln member that asks
/// <see cref="Reflection.Assembly.GetCallingAssembly"/> whose call it is, beside
/// <c>[MethodImpl(MethodImplOptions.NoInlining)]</c>:
/// <c>[MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]</c>.
/// CallingAssemblyRuleTests fails for a member that has only one of the two.</summary>
/// <remarks>
/// <para><c>NoInlining</c> keeps the member's own frame, not its caller's. In optimized code a method whose last call is the
/// member (<c>void Add() =&gt; Crafting.AddSource(source)</c>, a <c>ContinueWith(_ =&gt; ...)</c> lambda) jumps to it instead of
/// calling it, and a small method is copied into its own caller. Either way the frame that made the call is gone, and
/// <c>GetCallingAssembly</c> answers with whoever stands above it. The runtime compiles a mod's code optimized from its first call
/// on (its load context can unload), and Kiln's own services after they ran a while, so this is how it is in a game, and not in a
/// Debug test.</para>
/// <para>The C# compiler knows this attribute by its name and namespace. It writes no attribute; it sets the method's
/// <see cref="Reflection.MethodAttributes.RequireSecObject"/> flag, and for a method with that flag the JIT neither drops nor inlines
/// the caller. .NET's core library does the same with an internal attribute of its own, on its methods that look for their
/// caller. That is why this one has to have that name, and why it is internal: a mod needs neither.</para>
/// <para>It costs the caller an inlining and a jump, nothing else. It does not help where there is no frame to keep: a member
/// handed to the framework as a delegate (<c>list.ForEach(Commands.Remove)</c>) is called by the framework
/// (<see cref="Kiln.ModAttribution.CodeOf"/> looks further up then).</para>
/// </remarks>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
internal sealed class DynamicSecurityMethodAttribute : Attribute;
