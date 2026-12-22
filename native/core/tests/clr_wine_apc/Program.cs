// SPDX-License-Identifier: MIT
// A mod-shaped loop that never enters the system runs on a native thread (as on a kiln.tasks worker) while the main thread
// allocates, collects and beats every 10 ms. The parent starts one child per case, measures the longest silence and kills
// it. Case: <loop>,<context>: loop = empty (no calls) | calls (methods that are not inlined) | token (looks at a
// CancellationToken each time) | yield (Thread.Yield every million rounds) | sleep (the control);
// context = mod (a collectible load context, as a mod's) | default. Exit code: the number of cases that stood still or did
// not run. A busy machine only makes a case slow: it stands still when no beat comes for 10 s. <mode> <seconds>: Stress.cs.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

public static unsafe class Program
{
    private const int RunMs = 4000, StartMs = 60000, StillMs = 10000;
    private static Action? s_work;
    private static object? s_context, s_garbage;
    private static readonly CancellationToken s_cancel = new CancellationTokenSource().Token;

    [DllImport("kernel32")] private static extern nint CreateThread(nint a, nuint stack, delegate* unmanaged<nint, uint> start, nint p, uint flags, uint* id);
    [UnmanagedCallersOnly] private static uint Entry(nint _) { s_work!(); return 0; }

    public static void Loop(string kind)
    {
        long n = 0;
        if (kind == "sleep") Thread.Sleep(Timeout.Infinite);
        else if (kind == "empty") while (n < long.MaxValue - 1) n++;
        else if (kind == "calls") while (n < long.MaxValue - 1) n = Next(n);
        else if (kind == "token") while (!s_cancel.IsCancellationRequested) n++;
        else if (kind == "yield") while (n < long.MaxValue - 1) { if (++n % 1_000_000 == 0) Thread.Yield(); }
        else throw new ArgumentException(kind);
        GC.KeepAlive(n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static long Next(long n) => Odd(n) ? n + 1 : n + 3;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool Odd(long n) => (n & 1) != 0;

    public static int Main(string[] args)
    {
        var state = ((delegate* unmanaged<int>)NativeLibrary.GetExport(NativeLibrary.GetMainProgramHandle(), "runtime_is_up"))();
        // a mod's own look-up gets the real answer once the runtime is up
        var found = NativeLibrary.TryGetExport(NativeLibrary.Load("kernel32.dll"), "QueueUserAPC2", out _);
        if (found != ((state & 1) != 0)) { Console.WriteLine($"QueueUserAPC2 for a mod: {found}"); return 93; }
        if ((state & 2) != 0) { Console.WriteLine("the guard did not work"); return 92; }
        if ((state & 4) != 0 && args is not ["child", ..]) Console.WriteLine("this Wine cannot interrupt a computing thread");
        return args switch
        {
            ["child", var kind, var context] => Child(kind, context),
            [var mode, var seconds] when int.TryParse(seconds, out var n) => Stress.Run(mode, n),
            _ => args.Count(c => !Holds(c)),
        };
    }

    private static int Child(string kind, string context)
    {
        Action<string> loop = Loop;
        if (context == "mod")
        {
            var alc = new AssemblyLoadContext("mod", isCollectible: true);
            s_context = alc;
            loop = alc.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "ClrWineApc.dll"))
                .GetType("Program")!.GetMethod("Loop")!.CreateDelegate<Action<string>>();
        }
        s_work = () => loop(kind);
        uint id;
        CreateThread(0, 0, &Entry, 0, 0, &id);
        for (var i = 1; ; i++)
        {
            Console.Out.WriteLine(GC.CollectionCount(0));
            for (var k = 0; k < 500; k++) s_garbage = new byte[1000];
            if (i % 20 == 0) GC.Collect();
            Thread.Sleep(10);
        }
    }

    private static bool Holds(string spec)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!, ["child", .. spec.Split(',')]) { RedirectStandardOutput = true };
        using var child = Process.Start(info)!;
        var clock = Stopwatch.StartNew();
        long first = -1, last = 0, gap = 0;
        var collections = "0";
        new Thread(() =>
        {
            while (child.StandardOutput.ReadLine() is { } line)
            {
                var now = clock.ElapsedMilliseconds;
                if (first < 0) Volatile.Write(ref first, now);
                else gap = Math.Max(gap, now - last);
                Volatile.Write(ref last, now);
                collections = line;
            }
        }) { IsBackground = true }.Start();
        while (Volatile.Read(ref first) < 0 && clock.ElapsedMilliseconds < StartMs && !child.HasExited) Thread.Sleep(10);
        var started = Volatile.Read(ref first) >= 0;
        if (started) Thread.Sleep(RunMs);
        var end = clock.ElapsedMilliseconds;
        while (started && Volatile.Read(ref last) < end && clock.ElapsedMilliseconds < end + StillMs && !child.HasExited) Thread.Sleep(10);
        var silent = clock.ElapsedMilliseconds - Volatile.Read(ref last);
        var goesOn = started && Volatile.Read(ref last) >= end && !child.HasExited;
        child.Kill();
        child.WaitForExit();
        var holds = goesOn && int.Parse(collections) > 0;
        Console.WriteLine($"{(holds ? "ok    " : !started ? "NO START" : goesOn ? "NO COLLECTION" : "FROZEN")} {spec}: longest silence {Math.Max(gap, silent)} ms, {collections} collections, .NET {Environment.Version}");
        return holds;
    }
}
