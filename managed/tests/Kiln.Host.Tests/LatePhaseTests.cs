// SPDX-License-Identifier: MIT
// LatePhase: Kiln.Host's own work waits for the DLLs of chain.ini [late] when the core says there are some, and runs at once, in the
// same place as ever, when there are none.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln.Host;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class LatePhaseTests
{
    private static delegate* unmanaged[Cdecl]<void*, void> _held;
    private static int _answer;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int AfterLate(delegate* unmanaged[Cdecl]<void*, void> fn, void* user)
    {
        if (_answer == KilnAbi.Ok) _held = fn;
        return _answer;
    }

    private readonly List<string> _log = [];
    private int _runs;

    private bool Run(int answer, Action? work = null, uint? size = null)
    {
        _held = null;
        _answer = answer;
        var table = new LatePhase.BootInternalLateApi
        {
            Size = size ?? (uint)sizeof(LatePhase.BootInternalLateApi), Version = 1, AfterLate = &AfterLate,
        };
        return LatePhase.Run((nint)(&table), work ?? (() => _runs++), (level, text) => _log.Add($"{level}: {text}"));
    }

    [Fact]
    public void Without_a_late_DLL_the_work_runs_at_once()
    {
        Assert.False(Run(answer: -1));
        Assert.Equal(1, _runs);
    }

    [Fact]
    public void An_older_core_or_none_changes_nothing()
    {
        Assert.False(Run(KilnAbi.Ok, size: 24));
        Assert.True(_held == null);
        Assert.False(LatePhase.Run(0, () => _runs++, (_, _) => { }));
        Assert.Equal(2, _runs);
    }

    [Fact]
    public void With_a_late_DLL_the_work_waits_for_the_cores_call_and_runs_once()
    {
        Assert.True(Run(KilnAbi.Ok));
        Assert.Equal(0, _runs);
        _held(null);
        Assert.Equal(1, _runs);
        _held(null);
        Assert.Equal(1, _runs);
        Assert.Empty(_log);
    }

    [Fact]
    public void What_the_work_throws_does_not_reach_the_core()
    {
        Assert.True(Run(KilnAbi.Ok, () => throw new InvalidOperationException("no")));
        _held(null);
        Assert.Equal(["Warn: after the late DLLs: InvalidOperationException: no"], _log);
    }
}
