// SPDX-License-Identifier: MIT
// A NativeContext for a plain unit test of an [ImpactNative] method (0.2.0-dev.32.37, the More Spells report: a default NativeContext's
// ImpactId threw, so a native that keys its state by instance could not be tested without a harness ECALL).
using System.Runtime.InteropServices;

namespace Kiln.TestKit;

/// <summary>
/// A <see cref="NativeContext"/> with fields the test sets, for calling an <c>[ImpactNative]</c> method directly in a unit test, with no
/// harness and no game: <c>MyNatives.Roll(ctx.Context, target)</c>. Since 0.2.0-dev.32.37.
/// </summary>
/// <remarks>
/// <para><see cref="Self"/>, <see cref="ImpactId"/>, <see cref="Program"/> and <see cref="Site"/> are what the context answers; set them
/// before or between calls. <see cref="NativeContext.Post"/> goes to <see cref="Owner"/>'s scheduler, and does nothing without one.
/// What reads the game's world through the call answers as with the ECS bridge off: <see cref="NativeContext.Root"/> is
/// <see cref="EntityId.None"/>, <see cref="NativeContext.TryRead{T}"/> and <see cref="NativeContext.TryWrite{T}"/> are false. For a native
/// called as a program calls it (typed arguments, attachments, the fake world's components) use
/// <see cref="KilnHarness.ImpactNatives"/>.</para>
/// <para>The context reads this object's own memory: use it while the fake is alive (not after <see cref="Dispose"/>). Any thread.</para>
/// </remarks>
/// <example><code>
/// using var ctx = new FakeNativeContext(impactId: 7);
/// Assert.True(PrismaticSpray.IsFire(ctx.Context, target));
/// ctx.ImpactId = 8;   // another instance of the program
/// </code></example>
public sealed unsafe class FakeNativeContext : IDisposable
{
    private AbilitiesNative.NativeCall* _record;

    /// <summary>A context with these fields (each can be changed later).</summary>
    /// <param name="self">The instance's own entity (<see cref="NativeContext.Self"/>).</param>
    /// <param name="impactId">The program instance's id (<see cref="NativeContext.ImpactId"/>).</param>
    /// <param name="program">The calling program's id (<see cref="NativeContext.Program"/>).</param>
    /// <param name="site">The ECALL's call-site id (<see cref="NativeContext.Site"/>).</param>
    public FakeNativeContext(EntityId self = default, uint impactId = 0, uint program = 0, uint site = 0)
    {
        _record = (AbilitiesNative.NativeCall*)NativeMemory.AllocZeroed((nuint)sizeof(AbilitiesNative.NativeCall));
        _record->Size = (uint)sizeof(AbilitiesNative.NativeCall);
        _record->OutError = 0xFF;  // undecided, as a call no handler answered
        Self = self;
        ImpactId = impactId;
        Program = program;
        Site = site;
    }

    private AbilitiesNative.NativeCall* Record => _record != null ? _record : throw new ObjectDisposedException(nameof(FakeNativeContext));

    /// <summary>The instance's own entity.</summary>
    public EntityId Self { get => new(Record->Self); set => Record->Self = value.Value; }

    /// <summary>The program instance's id.</summary>
    public uint ImpactId { get => Record->ImpactId; set => Record->ImpactId = value; }

    /// <summary>The calling program's id (FNV-1a-32 of its GUID).</summary>
    public uint Program { get => Record->ProgramId; set => Record->ProgramId = value; }

    /// <summary>The ECALL's call-site id.</summary>
    public uint Site { get => Record->Site; set => Record->Site = value; }

    /// <summary>The mod whose scheduler <see cref="NativeContext.Post"/> uses (a harness's mod: <c>ModHandle.Context</c>); null: a post is dropped.</summary>
    public ModContext? Owner { get; set; }

    /// <summary>The context an <c>[ImpactNative]</c> method takes as its first parameter (<c>in NativeContext ctx</c>).</summary>
    /// <exception cref="ObjectDisposedException">The fake was disposed.</exception>
    public NativeContext Context => new(new NativeCall(Record, Owner, sync: true));

    /// <summary>Frees the record the context reads.</summary>
    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    /// <summary>Frees the record if the test did not dispose the fake.</summary>
    ~FakeNativeContext() => Free();

    private void Free()
    {
        var r = _record;
        _record = null;
        if (r != null) NativeMemory.Free(r);
    }
}
