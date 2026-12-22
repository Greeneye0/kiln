// SPDX-License-Identifier: MIT
// A mod-shaped loop that never enters the system runs on a native thread (as on a kiln.tasks worker) while the main thread
// allocates, collects and beats every 10 ms. The parent starts one child per case, measures the longest silence and kills
// it. Case: <loop>,<context>: loop = empty (no calls) | calls (methods that are not inlined) | sleep (the control);
// context = mod (a collectible load context, as a mod's) | default. Exit code: the number of cases that stood still.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;

public static unsafe class Program
{
    private const int LimitMs = 1500, RunMs = 4000;  // a collection takes milliseconds; the rest is a busy runner
    private static Action? s_work;
    private static object? s_context, s_garbage;

    [DllImport("kernel32")] private static extern nint CreateThread(nint a, nuint stack, delegate* unmanaged<nint, uint> start, nint p, uint flags, uint* id);
    [UnmanagedCallersOnly] private static uint Entry(nint _) { s_work!(); return 0; }

    public static void Loop(string kind)
    {
        long n = 0;
        if (kind == "sleep") Thread.Sleep(Timeout.Infinite);
        else if (kind == "empty") while (n < long.MaxValue - 1) n++;
        else if (kind == "calls") while (n < long.MaxValue - 1) n = Next(n);
        else throw new ArgumentException(kind);
        GC.KeepAlive(n);
    }

    [MethodImpl(MethodImplOptions.NoInlining)] private static long Next(long n) => Odd(n) ? n + 1 : n + 3;
    [MethodImpl(MethodImplOptions.NoInlining)] private static bool Odd(long n) => (n & 1) != 0;

    public static int Main(string[] args) => args is ["child", var kind, var context] ? Child(kind, context) : args.Count(c => !Holds(c));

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
        while (Volatile.Read(ref first) < 0 && clock.ElapsedMilliseconds < 30000) Thread.Sleep(10);
        Thread.Sleep(RunMs);
        var silent = clock.ElapsedMilliseconds - Volatile.Read(ref last);
        child.Kill();
        child.WaitForExit();
        var longest = Math.Max(gap, silent);
        var holds = first >= 0 && longest < LimitMs;
        Console.WriteLine($"{(holds ? "ok    " : "FROZEN")} {spec}: longest silence {longest} ms, {collections} collections, .NET {Environment.Version}");
        return holds;
    }
}
