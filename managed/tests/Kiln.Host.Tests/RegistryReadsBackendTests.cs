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

    public RegistryReadsBackendTests()
    {
        SpinWait.SpinUntil(() => !RegistryReads.IsRefreshing, TimeSpan.FromSeconds(5));
        RegistryReads.Reset();
    }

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

    // P0-2: NativeBackend streams raw UTF-8 registry.json into a pooled ArrayPool<byte> buffer, skips heavyweight
    // sections without decoding a 25 MiB UTF-16 string, and uses a content hash instead of retaining _lastReport.
    private static ulong _streamGen;
    private static ulong _streamReportSeq;
    private static int _streamReportCalls;
    private static byte[] _streamPayload = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StreamStatus(byte* row)
    {
        // StatusRow layout: Size(0,4), Phase(4,4), Generation(8,8), Edits..Reserved(16,24), Report(40,8) = 48 bytes
        *(uint*)row = 48;
        *(uint*)(row + 4) = RegistryReads.PhaseWorldLoad;
        *(ulong*)(row + 8) = Volatile.Read(ref _streamGen);
        *(ulong*)(row + 40) = Volatile.Read(ref _streamReportSeq);
        return KilnAbi.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int StreamReportJson(byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _streamReportCalls);
        var data = Volatile.Read(ref _streamPayload);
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

    private static readonly nint TableStream = StreamTable();  // never freed (see above)

    private static byte[] MakeLargeNativeReport(ulong generation, int stackValue)
    {
        using var ms = new MemoryStream(6 * 1024 * 1024);
        using var w = new System.Text.Json.Utf8JsonWriter(ms);
        var filler = new string('w', 400);
        w.WriteStartObject();
        w.WriteNumber("format", 1);
        w.WriteNumber("generation", generation);
        w.WriteStartArray("fields");
        for (var i = 0; i < 3000; i++)
        {
            w.WriteStartObject();
            w.WriteString("applies", "now");
            w.WriteStartObject("base");
            w.WriteString("origin", "archive");
            w.WriteNumber("value", 250);
            w.WriteEndObject();
            w.WriteString("field", i == 0 ? "maxStack" : "weight");
            w.WriteString("id", $"game:item_{i:D4}");
            w.WriteString("registry", "items");
            if (i == 0) w.WriteNumber("result", stackValue);
            else if (i == 1) w.WriteNull("result");
            else w.WriteNumber("result", i);
            w.WriteStartArray("writers");
            for (var k = 0; k < 3; k++)
            {
                w.WriteStartObject();
                w.WriteString("kind", "registry");
                w.WriteString("mod", $"mod-{k}");
                w.WriteString("source", $"data/{k}:{filler}");
                w.WriteNumber("value", stackValue);
                w.WriteEndObject();
            }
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

    [Fact]
    public void Native_report_streams_multi_megabyte_utf8_detects_unchanged_hash_and_fetches_text_lazily()
    {
        var payload1 = MakeLargeNativeReport(generation: 4, stackValue: 1000);
        Assert.True(payload1.Length > 4 * 1024 * 1024, $"Expected > 4 MiB report, got {payload1.Length}");

        Volatile.Write(ref _streamGen, 4);
        Volatile.Write(ref _streamReportSeq, 1);
        Volatile.Write(ref _streamPayload, payload1);
        var calls0 = Volatile.Read(ref _streamReportCalls);

        try
        {
            var host = new FakeHost();
            host.Services["kiln.registry"] = TableStream;

            // 1. Initial load: 4 KiB probe -> ErrBufferTooSmall -> pooled buffer fits on second call
            RegistryReads.Kick();
            Assert.True(SpinWait.SpinUntil(() => RegistryReads.Rows is { Generation: 4 } && !RegistryReads.IsRefreshing, TimeSpan.FromSeconds(10)));
            var calls1 = Volatile.Read(ref _streamReportCalls);
            Assert.Equal(2, calls1 - calls0);

            var rows1 = RegistryReads.Rows!;
            Assert.Equal(3000, rows1.Count);
            Assert.True(rows1.Complete);
            Assert.True(rows1.TryGet("items", "game:item_0000", "maxStack", out var v1));
            Assert.Equal(1000, v1!.GetValue<int>());
            Assert.True(rows1.TryGet("items", "game:item_0001", "weight", out var vNull));
            Assert.Null(vNull);

            // 2. Report number moves with IDENTICAL bytes: fits in pooled buffer on 1st call, hash skips re-parse & keeps Revision
            Volatile.Write(ref _streamReportSeq, 2);
            RegistryReads.Kick();
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref _streamReportCalls) > calls1 && !RegistryReads.IsRefreshing, TimeSpan.FromSeconds(10)));
            var calls2 = Volatile.Read(ref _streamReportCalls);
            Assert.Equal(1, calls2 - calls1);
            Assert.Same(rows1, RegistryReads.Rows);

            // 3. Report number moves with 1-field change: fits in pooled buffer on 1st call, publishes new Revision
            var payload2 = MakeLargeNativeReport(generation: 4, stackValue: 2000);
            Volatile.Write(ref _streamPayload, payload2);
            Volatile.Write(ref _streamReportSeq, 3);
            RegistryReads.Kick();
            Assert.True(SpinWait.SpinUntil(() => RegistryReads.Rows is { } r && r.Revision != rows1.Revision && !RegistryReads.IsRefreshing, TimeSpan.FromSeconds(10)));
            var calls3 = Volatile.Read(ref _streamReportCalls);
            Assert.Equal(1, calls3 - calls2);

            var rows2 = RegistryReads.Rows!;
            Assert.Equal(4ul, rows2.Generation);
            Assert.Equal(3000, rows2.Count);
            Assert.True(rows2.TryGet("items", "game:item_0000", "maxStack", out var v2));
            Assert.Equal(2000, v2!.GetValue<int>());

            // 4. On-demand diagnostic text API (used by PageConflicts/ModStartNotice) still fetches lazily without retention
            var weakText = FetchOnDemandReportAndReturnWeakRef(payload2.Length);
            for (var i = 0; i < 3 && weakText.IsAlive; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
            }
            Assert.False(weakText.IsAlive, "On-demand report string must not be retained by RegistryReads");
        }
        finally
        {
            SpinWait.SpinUntil(() => !RegistryReads.IsRefreshing, TimeSpan.FromSeconds(5));
            Volatile.Write(ref _streamPayload, []);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference FetchOnDemandReportAndReturnWeakRef(int expectedUtf8Length)
    {
        var b = RegistryReads.Backend()!;
        Assert.Equal(RegistryReads.Ok, b.Report(out var text));
        Assert.Equal(expectedUtf8Length, System.Text.Encoding.UTF8.GetByteCount(text));
        Assert.Contains("\"result\":2000", text, StringComparison.Ordinal);
        return new WeakReference(text);
    }

    // Native copy-loop edge cases: growing BufferTooSmall, bogus high-bit lengths, Ok with len >= cap, empty Ok, and pooled With().
    private const int GuardModeGrowing = 1, GuardModeHighBitOk = 2, GuardModeOverflowOk = 3, GuardModeEmptyOk = 4, GuardModeHighBitNotFound = 5, GuardModeEchoLen = 6;
    private static int _guardMode;
    private static int _guardCalls;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardReportJson(byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _guardCalls);
        return Volatile.Read(ref _guardMode) switch
        {
            GuardModeGrowing => ReturnGrowing(capacity, length),
            GuardModeHighBitOk => ReturnLength(unchecked((nuint)(-1L)), KilnAbi.Ok, length),
            GuardModeOverflowOk => ReturnLength(capacity, KilnAbi.Ok, length),
            GuardModeEmptyOk => ReturnEmpty(output, capacity, length),
            _ => KilnAbi.ErrUnavailable,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardViewRead(NativeStr view, NativeStr id, NativeStr field, byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _guardCalls);
        return Volatile.Read(ref _guardMode) switch
        {
            GuardModeGrowing => ReturnGrowing(capacity, length),
            GuardModeHighBitOk => ReturnLength(unchecked((nuint)(-1L)), KilnAbi.Ok, length),
            GuardModeHighBitNotFound => ReturnLength(unchecked((nuint)(-1L)), KilnAbi.ErrNotFound, length),
            GuardModeEchoLen => ReturnJsonNumber((int)(view.Len + id.Len + field.Len), output, capacity, length),
            _ => KilnAbi.ErrUnavailable,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GuardReadMany(NativeStr view, NativeStr request, byte* output, nuint capacity, nuint* length)
    {
        Interlocked.Increment(ref _guardCalls);
        return Volatile.Read(ref _guardMode) switch
        {
            GuardModeGrowing => ReturnGrowing(capacity, length),
            GuardModeHighBitOk => ReturnLength(unchecked((nuint)(-1L)), KilnAbi.Ok, length),
            _ => KilnAbi.ErrUnavailable,
        };
    }

    private static int ReturnGrowing(nuint capacity, nuint* length)
    {
        *length = capacity + 64;
        return KilnAbi.ErrBufferTooSmall;
    }

    private static int ReturnLength(nuint len, int rc, nuint* length)
    {
        *length = len;
        return rc;
    }

    private static int ReturnEmpty(byte* output, nuint capacity, nuint* length)
    {
        *length = 0;
        if (capacity > 0) output[0] = 0;
        return KilnAbi.Ok;
    }

    private static int ReturnJsonNumber(int value, byte* output, nuint capacity, nuint* length)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        *length = (nuint)bytes.Length;
        if (capacity < (nuint)bytes.Length + 1) return KilnAbi.ErrBufferTooSmall;
        bytes.CopyTo(new Span<byte>(output, bytes.Length));
        output[bytes.Length] = 0;
        return KilnAbi.Ok;
    }

    private static nint GuardRegistryTable()
    {
        var t = (byte*)NativeMemory.AllocZeroed(88);
        *(uint*)t = 88;
        *(uint*)(t + 4) = 1;
        *(delegate* unmanaged[Cdecl]<byte*, int>*)(t + 8) = &StatusA;
        *(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int>*)(t + 64) = &GuardReportJson;
        return (nint)t;
    }

    private static nint GuardViewTable()
    {
        var t = (byte*)NativeMemory.AllocZeroed(64);
        *(uint*)t = 64;
        *(uint*)(t + 4) = 1;
        *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 24) = &GuardViewRead;
        *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 32) = &ViewSelect;
        *(delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, nuint, nuint*, int>*)(t + 56) = &GuardReadMany;
        return (nint)t;
    }

    private static readonly nint TableGuardRegistry = GuardRegistryTable();
    private static readonly nint TableGuardViews = GuardViewTable();

    [Fact]
    public void Native_buffer_copy_guards_against_growing_loops_bogus_lengths_and_long_inputs()
    {
        var host = new FakeHost();
        host.Services["kiln.registry"] = TableGuardRegistry;
        host.Services["kiln.registry.view"] = TableGuardViews;
        var backend = RegistryReads.Backend()!;

        // 1. ReportUtf8 / Report: endlessly growing BufferTooSmall terminates after bounded retries
        Volatile.Write(ref _guardMode, GuardModeGrowing);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, backend.Report(out var growingReport));
        Assert.Equal("", growingReport);
        Assert.Equal(8, Volatile.Read(ref _guardCalls));

        // 2. ReportUtf8: Ok with high-bit bogus length (-1 as nuint) -> Unavailable in 1 call (no negative-length crash)
        Volatile.Write(ref _guardMode, GuardModeHighBitOk);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, backend.Report(out _));
        Assert.Equal(1, Volatile.Read(ref _guardCalls));

        // 3. ReportUtf8: Ok with len == capacity (contract violation) -> Unavailable in 1 call
        Volatile.Write(ref _guardMode, GuardModeOverflowOk);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, backend.Report(out _));
        Assert.Equal(1, Volatile.Read(ref _guardCalls));

        // 4. ReportUtf8: Ok with len == 0 -> Ok with empty string
        Volatile.Write(ref _guardMode, GuardModeEmptyOk);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Ok, backend.Report(out var emptyReport));
        Assert.Equal("", emptyReport);
        Assert.Equal(1, Volatile.Read(ref _guardCalls));

        // 5. Text (via Advanced): endlessly growing BufferTooSmall terminates cleanly in 8 calls
        Volatile.Write(ref _guardMode, GuardModeGrowing);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced("items", "game:a", "x", out _, out var why));
        Assert.Contains("kept growing", why, StringComparison.Ordinal);
        Assert.Equal(8, Volatile.Read(ref _guardCalls));

        // 6. Text: Ok or NotFound with high-bit bogus length -> Unavailable in 1 call (no ArgumentOutOfRangeException)
        Volatile.Write(ref _guardMode, GuardModeHighBitOk);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced("items", "game:a", "x", out _, out why));
        Assert.Contains("exceeded the buffer", why, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref _guardCalls));

        Volatile.Write(ref _guardMode, GuardModeHighBitNotFound);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced("items", "game:a", "x", out _, out why));
        Assert.Contains("too large", why, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref _guardCalls));

        // 7. With(): long inputs (> 169 chars, including multi-byte UTF-8) use pooled ArrayPool<byte> path and pass exact byte lengths;
        //    null arguments throw ArgumentNullException (caught as Unavailable by Read/Select, never NullReferenceException).
        Volatile.Write(ref _guardMode, GuardModeEchoLen);
        var longView = new string('v', 300);
        var longId = new string('i', 400);
        var longField = new string('f', 500);
        Assert.Equal(RegistryReads.Ok, RegistryReads.Advanced(longView, longId, longField, out var echoed, out why));
        Assert.Equal(1200, echoed!.GetValue<int>());

        var multiByteField = new string('ä', 200); // 200 chars -> 400 UTF-8 bytes
        Assert.Equal(RegistryReads.Ok, RegistryReads.Advanced("items", "game:a", multiByteField, out var mbEchoed, out why));
        Assert.Equal(5 + 6 + 400, mbEchoed!.GetValue<int>());

        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced(null!, "game:a", "x", out _, out why));
        Assert.NotEmpty(why);
        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced("items", null!, "x", out _, out why));
        Assert.NotEmpty(why);
        Assert.Equal(RegistryReads.Unavailable, RegistryReads.Advanced("items", "game:a", null!, out _, out why));
        Assert.NotEmpty(why);
        Assert.Null(RegistryReads.Select("items", null!, out why));
        Assert.NotEmpty(why);

        // 8. ReadManyUtf8: growing BufferTooSmall terminates in 8 calls; high-bit bogus Ok returns null in 1 call
        Volatile.Write(ref _guardMode, GuardModeGrowing);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Null(RegistryReads.AdvancedMany("template", ["game:a"], ["name"], out why));
        Assert.Contains("kept growing", why, StringComparison.Ordinal);
        Assert.Equal(8, Volatile.Read(ref _guardCalls));

        Volatile.Write(ref _guardMode, GuardModeHighBitOk);
        Volatile.Write(ref _guardCalls, 0);
        Assert.Null(RegistryReads.AdvancedMany("template", ["game:a"], ["name"], out why));
        Assert.Contains("exceeded the buffer", why, StringComparison.Ordinal);
        Assert.Equal(1, Volatile.Read(ref _guardCalls));
    }
}
