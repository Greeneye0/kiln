// SPDX-License-Identifier: MIT
// Long runs by hand (test-clr-wine-apc.sh <mode> <seconds>), many threads at once:
//   gc:     loops without calls whose results are checked (integer, floating point and vector registers, references into
//           objects that move, .NET's own vector code) while collections come all the time.
//   hooks:  the same loops with the hook writer's own thread stop (hooks_chain.cpp), from a managed and a native thread, instead.
//   stress: both, and exceptions, P/Invoke, the loader, threads and tasks that start and end, a mod's context that unloads.
//   load:   ordinary short work, to compare the pauses with and without the guard.
// host.cpp holds the native half and a watcher that .NET never stops: 10 s without a beat end the run with exit code 95.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Loader;

public static unsafe class Stress
{
    [DllImport("kernel32")] private static extern nint CreateThread(nint a, nuint stack, delegate* unmanaged<nint, uint> start, nint p, uint flags, uint* id);
    [DllImport("kernel32")] private static extern uint WaitForSingleObject(nint h, uint ms);
    [DllImport("kernel32")] private static extern int CloseHandle(nint h);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint LoadLibraryW(string name);
    [DllImport("kernel32")] private static extern int FreeLibrary(nint module);

    private static readonly nint s_host = NativeLibrary.GetMainProgramHandle();
    private static readonly delegate* unmanaged<void> s_beat = (delegate* unmanaged<void>)NativeLibrary.GetExport(s_host, "stress_beat");
    private static readonly delegate* unmanaged<int, int> s_hook = (delegate* unmanaged<int, int>)NativeLibrary.GetExport(s_host, "stress_hook");
    private static readonly delegate* unmanaged<long, long> s_target = (delegate* unmanaged<long, long>)NativeLibrary.GetExport(s_host, "stress_target");
    private static readonly delegate* unmanaged<void> s_native_hooks = (delegate* unmanaged<void>)NativeLibrary.GetExport(s_host, "stress_native_hooks");
    private static volatile bool s_stop;
    private static long s_wrong;
    private static readonly long[] s_done = new long[16];
    private static readonly string[] s_names = ["int", "double", "v256", "v512", "refs", "alloc", "throw", "pinvoke", "loader", "threads", "tasks", "context", "hooks", "short", "library"];

    // ---- loops without a call; each returns the same value every time unless a register was lost
    private static long Ints(int n)
    {
        long a = 1, b = 2, c = 3, d = 5, e = 7, f = 11, g = 13, h = 17, k = 19, l = 23;
        for (var i = 0; i < n; i++) { a += b ^ i; b = b * 31 + c; c ^= d >> 3; d += e; e = e * 17 + f; f ^= g; g += h << 1; h = h * 13 + k; k ^= l; l += a; }
        return a ^ b ^ c ^ d ^ e ^ f ^ g ^ h ^ k ^ l;
    }
    private static double Wrap(double v) => v >= 1e15 ? v - 1e15 : v;
    private static long Doubles(int n)  // whole numbers, so every bit of every register stays in the result
    {
        double a = 1, b = 2, c = 3, d = 5, e = 7, f = 11, g = 13, h = 17, k = 19, l = 23, m = 29, o = 31;
        for (var i = 0; i < n; i++) { a = Wrap(a + b); b = Wrap(b + c); c = Wrap(c + d); d = Wrap(d + e); e = Wrap(e + f); f = Wrap(f + g); g = Wrap(g + h); h = Wrap(h + k); k = Wrap(k + l); l = Wrap(l + m); m = Wrap(m + o); o = Wrap(o + a); }
        return (long)a ^ (long)b << 1 ^ (long)c << 2 ^ (long)d << 3 ^ (long)e << 4 ^ (long)f << 5 ^ (long)g << 6 ^ (long)h << 7 ^ (long)k << 8 ^ (long)l << 9 ^ (long)m << 10 ^ (long)o << 11;
    }
    private static long Vectors256(int n)
    {
        var a = Vector256.Create(1L, 2, 3, 4); var b = Vector256.Create(5L, 6, 7, 8); var c = Vector256.Create(9L, 10, 11, 12); var d = Vector256.Create(13L, 14, 15, 16);
        for (var i = 0; i < n; i++) { a += b; b ^= c; c += d; d ^= a; }
        return Vector256.Sum(a ^ b ^ c ^ d);
    }
    private static long Vectors512(int n)
    {
        var a = Vector512.Create(1L, 2, 3, 4, 5, 6, 7, 8); var b = a + a; var c = b + a; var d = c ^ b;
        for (var i = 0; i < n; i++) { a += b; b ^= c; c += d; d ^= a; }
        return Vector512.Sum(a ^ b ^ c ^ d);
    }
    private sealed class Node { public Node? Next; public long Value; public byte[]? Pad; }
    private static long References(int n)
    {
        Node? head = null;
        for (var i = 0; i < 64; i++) head = new Node { Next = head, Value = i, Pad = new byte[40] };
        var array = new long[256];
        for (var i = 0; i < array.Length; i++) array[i] = i;
        long sum = 0;
        for (var r = 0; r < n / 320; r++)
        {
            for (var p = head; p != null; p = p.Next) sum += p.Value;
            ref var at = ref array[0];
            for (var i = 0; i < 256; i++) { sum += at; at = ref Unsafe.Add(ref at, i == 255 ? -255 : 1); }
        }
        return sum;
    }

    // .NET's own vector code, as any mod uses it: a search, a compare, a sort
    private static readonly byte[] s_text = Text(), s_same = Text();
    private static byte[] Text() { var t = new byte[1 << 22]; for (var i = 0; i < t.Length; i++) t[i] = (byte)(i * 7 % 251); t[^1] = 255; return t; }
    private static long Library(int n)
    {
        long sum = 0;
        var numbers = new int[4096];
        for (var r = 0; r <= n / 1_000_000; r++)
        {
            sum = sum * 31 + s_text.AsSpan().IndexOf((byte)255);
            sum = sum * 31 + s_text.AsSpan().CommonPrefixLength(s_same);
            sum = sum * 31 + s_text.AsSpan().Count((byte)3);
            for (var i = 0; i < numbers.Length; i++) numbers[i] = (int)(i * 2654435761L >> 7);
            numbers.AsSpan().Sort();
            foreach (var v in numbers) sum = sum * 31 + v;
        }
        return sum;
    }

    private static readonly long[] s_wrong_in = new long[16];
    private static void Checked(int slot, Func<int, long> loop, int n)
    {
        for (var i = 0; i < 50; i++) loop(1000);  // tiered up before the value everything is compared with
        var expected = loop(n);
        while (!s_stop)
        {
            var got = loop(n);
            if (got != expected) { Interlocked.Increment(ref s_wrong); if (Interlocked.Increment(ref s_wrong_in[slot]) <= 2) Console.WriteLine($"WRONG {s_names[slot]}: {got:x} instead of {expected:x}"); }
            Interlocked.Increment(ref s_done[slot]);
        }
    }

    private static object? s_keep;
    private static void Allocate()
    {
        var kept = new object[4096];
        var r = new Random(1);
        for (var i = 0; !s_stop; i++)
        {
            kept[r.Next(kept.Length)] = new byte[r.Next(16, 2000)];
            if (i % 5000 == 0) s_keep = new byte[200_000];
            if (i % 2000 == 0) { Interlocked.Increment(ref s_done[5]); Thread.Sleep(1); }
        }
    }

    private static void Throw()
    {
        string? none = null; var zero = 0;
        while (!s_stop)
        {
            var caught = 0;
            try { try { throw new InvalidOperationException("x"); } finally { caught++; } } catch (InvalidOperationException) { caught++; }
            try { caught += none!.Length; } catch (NullReferenceException) { caught++; }  // a real access violation
            try { caught += 1 / zero; } catch (DivideByZeroException) { caught++; }
            if (caught != 4) { Interlocked.Increment(ref s_wrong); Console.WriteLine($"WRONG throw: {caught}"); }
            Interlocked.Increment(ref s_done[6]);
        }
    }

    private static void Calls()
    {
        for (long i = 0; !s_stop; i++)
        {
            for (var k = 0; k < 200; k++)
                if (s_target(i + k) != i + k + 1) { Interlocked.Increment(ref s_wrong); Console.WriteLine("WRONG target"); }
            var m = Marshal.AllocHGlobal(100);
            Marshal.FreeHGlobal(m);
            if (i % 100 == 0) Thread.Sleep(0);
            Interlocked.Increment(ref s_done[7]);
        }
    }

    private static void Loader()
    {
        while (!s_stop)
        {
            var h = LoadLibraryW("version.dll");
            if (h != 0) FreeLibrary(h);
            Interlocked.Increment(ref s_done[8]);
            Thread.Sleep(1);
        }
    }

    [UnmanagedCallersOnly] private static uint ShortThread(nint p)
    {
        var garbage = 0;
        for (var i = 0; i < 100; i++) garbage += new byte[100].Length;
        return (uint)(garbage + Ints(20_000) * 0);
    }
    private static void NativeThreads()
    {
        while (!s_stop)
        {
            uint id;
            var h = CreateThread(0, 0, &ShortThread, 0, 0, &id);
            var t = new Thread(static () => Doubles(20_000));
            t.Start();
            WaitForSingleObject(h, uint.MaxValue);
            CloseHandle(h);
            t.Join();
            Interlocked.Increment(ref s_done[9]);
        }
    }

    private static void Tasks()
    {
        while (!s_stop)
        {
            var all = new Task<long>[8];
            for (var i = 0; i < all.Length; i++) all[i] = Task.Delay(i % 2).ContinueWith(static _ => Ints(10_000));
            Task.WaitAll(all);
            Interlocked.Increment(ref s_done[10]);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static void OneContext()
    {
        var alc = new AssemblyLoadContext("mod", isCollectible: true);
        var type = alc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "ClrWineApc.dll")).GetType("Stress")!;
        type.GetMethod("ModWork")!.CreateDelegate<Action>()();
        alc.Unload();
    }
    public static void ModWork() => Ints(3_000_000);
    private static void Contexts()
    {
        while (!s_stop) { OneContext(); Interlocked.Increment(ref s_done[11]); Thread.Sleep(50); }
    }

    private static void Hooks()
    {
        for (var on = 1; !s_stop; on ^= 1)
        {
            if (s_hook(on) != 0) Interlocked.Increment(ref s_done[12]);
            Thread.Sleep(3);
        }
    }

    private static void Short()
    {
        var r = new Random(3);
        while (!s_stop)
        {
            var list = new List<string>();
            for (var i = 0; i < 50; i++) list.Add(i.ToString());
            Ints(r.Next(1000, 200_000));  // up to a few tenths of a millisecond
            s_target(1);
            Interlocked.Increment(ref s_done[13]);
            if (r.Next(4) == 0) Thread.Sleep(1);
        }
    }

    private static readonly List<Thread> s_threads = [];
    private static void Go(int count, ThreadStart work)
    {
        for (var i = 0; i < count; i++) { var t = new Thread(work) { IsBackground = true }; s_threads.Add(t); t.Start(); }
    }

    public static int Run(string mode, int seconds)
    {
        if (mode != "load")
        {
            Go(2, () => Checked(0, Ints, 30_000_000));
            Go(1, () => Checked(1, Doubles, 10_000_000));
            Go(1, () => Checked(2, Vectors256, 30_000_000));
            if (Vector512.IsHardwareAccelerated) Go(1, () => Checked(3, Vectors512, 30_000_000));
            Go(1, () => Checked(4, References, 30_000_000));
            Go(1, () => Checked(14, Library, 20_000_000));
        }
        if (mode == "stress") { Go(2, Allocate); Go(1, Throw); Go(2, Calls); Go(1, Loader); Go(1, NativeThreads); Go(1, Tasks); Go(1, Contexts); }
        if (mode is "stress" or "hooks") { Go(1, Hooks); s_native_hooks(); }
        if (mode == "load") { Go(2, Allocate); Go(6, Short); Go(1, Calls); Go(1, Tasks); }
        var clock = Stopwatch.StartNew();
        var collect = new List<double>();
        var beats = new List<double>();
        var before = GC.GetTotalPauseDuration();
        for (var i = 0; clock.Elapsed.TotalSeconds < seconds; i++)
        {
            s_beat();
            var t = Stopwatch.GetTimestamp();
            Thread.Sleep(10);
            beats.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            t = Stopwatch.GetTimestamp();
            if (mode == "hooks") continue;
            if (i % 40 == 39) GC.Collect(2, GCCollectionMode.Forced, true, true);
            else if (i % 4 == 3) { GC.Collect(0, GCCollectionMode.Forced, true); collect.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds); }
        }
        var pause = GC.GetTotalPauseDuration() - before;
        s_stop = true;
        foreach (var t in s_threads) { s_beat(); if (!t.Join(20_000)) { Console.WriteLine("a thread did not end"); return 96; } }
        s_beat();
        collect.Sort(); beats.Sort();
        static string Spread(List<double> v) => v.Count == 0 ? "-" : $"p50 {v[v.Count / 2]:0.00} p99 {v[v.Count * 99 / 100]:0.00} max {v[^1]:0.00} ms";
        var count = GC.CollectionCount(0);
        Console.WriteLine($"{mode} {seconds} s, .NET {Environment.Version}: {count} collections, pause {pause.TotalMilliseconds / Math.Max(count, 1):0.00} ms on average; "
            + $"forced gen0 {Spread(collect)}; 10 ms sleep {Spread(beats)}; {s_wrong} wrong results; 512-bit {Vector512.IsHardwareAccelerated}");
        Console.WriteLine("  rounds: " + string.Join(", ", s_names.Select((n, i) => $"{n} {s_done[i]}")));
        return s_wrong == 0 ? 0 : 97;
    }
}
