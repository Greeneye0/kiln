// SPDX-License-Identifier: MIT
// INT3: Kiln.Api's registry reads (RegistryReads) use the kiln.registry table of the backend that is current, never one an
// earlier backend handed out. Kiln.Host.Tests' full run crashed the test host (exit 139, about 60 s in): a FakeRegistry's
// table, freed at its Dispose, stayed cached for the process, and a retry on a worker called its status member through the
// freed memory. These tables stay allocated (a late call from a worker must never touch freed memory).
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed unsafe class RegistryReadsBackendTests : IDisposable
{
    private static int _a, _b;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StatusA(byte* row)
    {
        Interlocked.Increment(ref _a);
        return KilnAbi.ErrUnavailable;  // before the registry's report: nothing more is asked
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StatusB(byte* row)
    {
        Interlocked.Increment(ref _b);
        return KilnAbi.ErrUnavailable;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReportJson(byte* output, nuint capacity, nuint* length) => KilnAbi.ErrUnavailable;

    // KilnRegistryApi v1 (kiln_registry.h, 88 bytes): status at 8, report_json at 64
    private static nint Table(delegate* unmanaged[Cdecl]<byte*, int> status)
    {
        var t = (byte*)NativeMemory.AllocZeroed(88);
        *(uint*)t = 88;
        *(uint*)(t + 4) = 1;
        *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + 8) = status;
        *(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>*)(t + 64) = &ReportJson;
        return (nint)t;
    }

    private static readonly nint TableA = Table(&StatusA), TableB = Table(&StatusB);  // never freed (see above)

    public RegistryReadsBackendTests() => RegistryReads.Reset();

    public void Dispose()
    {
        _ = new FakeHost();  // the next test's backend: nothing of this one's stays in use
        RegistryReads.Reset();
    }

    [Fact]
    public void A_new_backend_gets_its_own_registry_table_not_an_earlier_one()
    {
        var first = new FakeHost();
        first.Services["kiln.registry"] = TableA;
        var a0 = Volatile.Read(ref _a);
        RegistryReads.Kick();  // asks the registry's status now
        Assert.True(Volatile.Read(ref _a) > a0, "the first backend's kiln.registry was asked");

        var second = new FakeHost();  // Kiln.Backend.Current is this one now (a test's next host, a harness's next scenario)
        second.Services["kiln.registry"] = TableB;
        var a1 = Volatile.Read(ref _a);
        var b0 = Volatile.Read(ref _b);
        RegistryReads.Kick();
        Assert.True(Volatile.Read(ref _b) > b0, "the current backend's kiln.registry was asked");
        Assert.Equal(a1, Volatile.Read(ref _a));  // the earlier backend's table is never called again
    }

    // fix-views-perf: kiln.registry.view's batch (read_many_json, the 64-byte table's tail): the request as the header describes it,
    // the answer parsed as the UTF-8 it is copied in, a long answer asked again with a larger buffer; an older table (56 bytes)
    // refuses batches while its other members answer
    private static int _manyCalls;
    private static string _manyRequest = "";
    private static readonly byte[] ManyAnswer = System.Text.Encoding.UTF8.GetBytes(
        "{\"view\":\"template\",\"fields\":[\"name\"],\"entries\":[{\"id\":\"game:a\",\"guid\":\"0000000a-0000-0000-0000-000000000077\"," +
        "\"values\":[\"" + new string('x', 100_000) + "\"]},{\"id\":\"game:b\",\"missing\":\"template has no entry game:b\"}]}");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ViewRead(NativeStr view, NativeStr id, NativeStr field, byte* output, nuint capacity, nuint* length) => KilnAbi.ErrUnavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ViewSelect(NativeStr view, NativeStr selector, byte* output, nuint capacity, nuint* length) => KilnAbi.ErrUnavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int ReadMany(NativeStr view, NativeStr request, byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _manyCalls);
        _manyRequest = request.ToString();
        *length = (nuint)ManyAnswer.Length;
        if (capacity < (nuint)ManyAnswer.Length + 1) return KilnAbi.ErrBufferTooSmall;
        ManyAnswer.CopyTo(new Span<byte>(output, ManyAnswer.Length));
        output[ManyAnswer.Length] = 0;
        return KilnAbi.Ok;
    }

    // KilnRegistryViewApi v1 (kiln_registry_view.h): read at 24, select at 32, read_many_json at 56 (64 bytes; 56 without it)
    private static nint ViewTable(uint size)
    {
        var t = (byte*)NativeMemory.AllocZeroed(64);
        *(uint*)t = size;
        *(uint*)(t + 4) = 1;
        *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 24) = &ViewRead;
        *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 32) = &ViewSelect;
        if (size >= 64) *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 56) = &ReadMany;
        return (nint)t;
    }

    private static readonly nint Views64 = ViewTable(64), Views56 = ViewTable(56);  // never freed (see above)

    [Fact]
    public void A_batch_reads_through_the_views_tail_member_and_an_older_table_refuses_it()
    {
        var host = new FakeHost();
        host.Services["kiln.registry"] = TableA;
        host.Services["kiln.registry.view"] = Views64;
        var calls = Volatile.Read(ref _manyCalls);
        var batch = RegistryReads.AdvancedMany("template", ["game:a", "game:b"], ["name"], out var why);
        Assert.True(batch is not null, why);
        Assert.Equal(2, Volatile.Read(ref _manyCalls) - calls);   // 64 KiB first, then the answer's size
        Assert.Equal("""{"ids":["game:a","game:b"],"fields":["name"],"reasons":false}""", _manyRequest);
        Assert.Equal(2, batch.Rows.Count);
        Assert.Equal("game:a", batch.Rows[0].Id);
        Assert.Equal("0000000a-0000-0000-0000-000000000077", batch.Rows[0].Guid);
        Assert.True(batch.Rows[0].TryGet(0, out var name) && name.GetString()!.Length == 100_000);
        Assert.Equal("template has no entry game:b", batch.Rows[1].Missing);
        Assert.False(batch.Rows[1].TryGet(0, out _));
        Assert.NotNull(RegistryReads.AdvancedMany("template", ["game:a"], ["name"], out _));
        Assert.Equal(1, Volatile.Read(ref _manyCalls) - calls - 2);   // the next batch starts with a buffer that fits

        var older = new FakeHost();
        older.Services["kiln.registry"] = TableA;
        older.Services["kiln.registry.view"] = Views56;
        calls = Volatile.Read(ref _manyCalls);
        Assert.Null(RegistryReads.AdvancedMany("template", null, ["name"], out why));
        Assert.Contains("older than 0.2.0-dev.32", why);
        Assert.Equal(calls, Volatile.Read(ref _manyCalls));
    }

    [Fact]
    public void A_backend_without_a_registry_reads_nothing_after_one_with_a_registry()
    {
        var first = new FakeHost();
        first.Services["kiln.registry"] = TableA;
        RegistryReads.Kick();
        _ = new FakeHost();  // no kiln.registry here
        var a1 = Volatile.Read(ref _a);
        RegistryReads.Kick();
        Assert.Null(RegistryReads.Backend());
        Assert.Equal(a1, Volatile.Read(ref _a));
    }

    // ---- NativeBackend streaming multi-MB report_json, pooled reuse, hash skip, and zero-LOH retention ----

    private static ulong _streamGeneration = 1;
    private static ulong _streamReportSeq = 1;
    private static int _streamReportCalls;
    private static volatile byte[] _streamPayload = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StreamStatus(byte* row)
    {
        // StatusRow: Size(0), Phase(4), Generation(8), Edits(16)..Reserved(36), Report(40) — 48 bytes
        *(uint*)row = 48;
        *(uint*)(row + 4) = RegistryReads.PhaseWorldLoad;
        *(ulong*)(row + 8) = Volatile.Read(ref _streamGeneration);
        *(ulong*)(row + 40) = Volatile.Read(ref _streamReportSeq);
        return KilnAbi.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StreamReportJson(byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _streamReportCalls);
        var data = _streamPayload;
        *length = (nuint)data.Length;
        if (capacity < (nuint)data.Length + 1) return KilnAbi.ErrBufferTooSmall;
        data.CopyTo(new Span<byte>(output, data.Length));
        output[data.Length] = 0;
        return KilnAbi.Ok;
    }

    private static nint StreamTable()
    {
        var t = (byte*)NativeMemory.AllocZeroed(88);
        *(uint*)t = 88;
        *(uint*)(t + 4) = 1;
        *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + 8) = &StreamStatus;
        *(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>*)(t + 64) = &StreamReportJson;
        return (nint)t;
    }

    private static readonly nint TableStream = StreamTable(); // never freed (see INT3 note above)

    private static byte[] BuildLargeReport(ulong generation, int stackValue)
    {
        using var ms = new MemoryStream(3 * 1024 * 1024);
        using var w = new System.Text.Json.Utf8JsonWriter(ms);
        w.WriteStartObject();
        w.WriteNumber("format", 1);
        w.WriteNumber("generation", generation);
        w.WriteStartArray("fields");
        var filler = new string('w', 512);
        for (var i = 0; i < 2000; i++)
        {
            w.WriteStartObject();
            w.WriteString("registry", "items");
            w.WriteString("id", $"game:item_{i:D4}");
            w.WriteString("field", "maxStack");
            w.WriteNumber("result", i == 0 ? stackValue : 100 + (i % 50));
            w.WriteStartArray("writers");
            w.WriteStartObject();
            w.WriteString("mod", "mod-a");
            w.WriteString("source", filler);
            w.WriteEndObject();
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartObject("truncated");
        w.WriteNumber("fields", 0);
        w.WriteEndObject();
        w.WriteEndObject();
        w.Flush();
        return ms.ToArray();
    }

    private static void WaitForIdleRefresh()
    {
        var field = typeof(RegistryReads).GetField("_refreshing", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        for (var i = 0; i < 500 && (int)field.GetValue(null)! != 0; i++) Thread.Sleep(5);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FetchLazyReportString(RegistryReads.IBackend backend, out int length)
    {
        Assert.Equal(RegistryReads.Ok, backend.Report(out var text));
        length = text.Length;
        return new WeakReference(text);
    }

    [Fact]
    public void NativeBackend_streams_multi_megabyte_report_skips_unchanged_rebuilds_on_change_and_releases_lazy_text()
    {
        var checkEvery = RegistryReads.CheckEveryMs;
        RegistryReads.CheckEveryMs = 0;
        try
        {
            _streamGeneration = 3;
            _streamReportSeq = 1;
            _streamPayload = BuildLargeReport(3, 777);
            Assert.True(_streamPayload.Length > 1024 * 1024, "expected >1 MiB UTF-8 payload");

            var host = new FakeHost();
            host.Services["kiln.registry"] = TableStream;

            var calls0 = Volatile.Read(ref _streamReportCalls);
            RegistryReads.Kick();
            for (var i = 0; i < 500 && RegistryReads.Rows is null; i++) Thread.Sleep(5);
            WaitForIdleRefresh();

            var first = RegistryReads.Rows;
            Assert.NotNull(first);
            Assert.Equal(2, Volatile.Read(ref _streamReportCalls) - calls0); // 4 KiB initial buffer -> grow -> fit
            Assert.Equal(3ul, first!.Generation);
            Assert.Equal(2000, first.Count);
            Assert.True(first.TryGet("items", "game:item_0000", "maxStack", out var v0));
            Assert.Equal(777, v0!.GetValue<int>());

            // Same payload bytes, bumped report sequence: 1 single pooled call, unchanged hash skip -> same RegistryRows instance
            var calls1 = Volatile.Read(ref _streamReportCalls);
            Volatile.Write(ref _streamReportSeq, 2);
            RegistryReads.Kick();
            for (var i = 0; i < 500 && Volatile.Read(ref _streamReportCalls) == calls1; i++) Thread.Sleep(5);
            WaitForIdleRefresh();

            var second = RegistryReads.Rows;
            Assert.Equal(1, Volatile.Read(ref _streamReportCalls) - calls1); // pooled buffer fits on first call
            Assert.Same(first, second);
            Assert.Equal(first.Revision, second!.Revision);

            // Changed payload within the same generation: 1 pooled call, new RegistryRows & revision
            var calls2 = Volatile.Read(ref _streamReportCalls);
            _streamPayload = BuildLargeReport(3, 888);
            Volatile.Write(ref _streamReportSeq, 3);
            RegistryReads.Kick();
            for (var i = 0; i < 500 && ReferenceEquals(RegistryReads.Rows, first); i++) Thread.Sleep(5);
            WaitForIdleRefresh();

            var third = RegistryReads.Rows;
            Assert.Equal(1, Volatile.Read(ref _streamReportCalls) - calls2);
            Assert.NotNull(third);
            Assert.NotSame(first, third);
            Assert.NotEqual(first.Revision, third!.Revision);
            Assert.Equal(3ul, third.Generation);
            Assert.True(third.TryGet("items", "game:item_0000", "maxStack", out var v1));
            Assert.Equal(888, v1!.GetValue<int>());

            // Lazy diagnostic Report(out string) returns full JSON on demand and is NOT retained by RegistryReads
            var backend = RegistryReads.Backend()!;
            var weakText = FetchLazyReportString(backend, out var textLen);
            Assert.Equal(_streamPayload.Length, textLen);
            for (var i = 0; i < 10 && weakText.IsAlive; i++)
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.False(weakText.IsAlive, "RegistryReads must not retain lazily fetched report_json text on the LOH");
        }
        finally
        {
            WaitForIdleRefresh();
            RegistryReads.CheckEveryMs = checkEvery;
        }
    }
}
