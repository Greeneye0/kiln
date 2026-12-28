// SPDX-License-Identifier: MIT
using System.Reflection;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]  // the backend, the bus and the registry binding are static

namespace Kiln.Contract.Tests;

/// <summary>The log lines of a test. Code that runs on a pool thread or a thread of an earlier test logs here too, so a read
/// takes a copy under the lock: enumerating the list itself throws when a line comes meanwhile.</summary>
internal sealed class LogLines : IReadOnlyList<string>
{
    private readonly List<string> _lines = [];
    public int Count { get { lock (this) return _lines.Count; } }
    public string this[int index] { get { lock (this) return _lines[index]; } }
    public void Add(string line) { lock (this) _lines.Add(line); }
    public void Clear() { lock (this) _lines.Clear(); }
    public IEnumerator<string> GetEnumerator()
    {
        string[] now;
        lock (this) now = [.. _lines];
        return ((IEnumerable<string>)now).GetEnumerator();
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>A backend with no Kiln core and no native tables: every service is off, as in a tool or a unit test. A test
/// may serve a fake table of its own (<see cref="Tables"/>).</summary>
internal sealed class OfflineBackend : IKilnBackend
{
    public readonly LogLines Lines = new();
    public readonly Dictionary<string, nint> Tables = new(StringComparer.Ordinal);
    public bool TickThread = true;
    /// <summary>False: a game client's main menu or client world, where Kiln runs the mods (<see cref="TickThread"/>) but the
    /// server world does not step (ServerWorldLinks).</summary>
    public bool ServerWorldThread = true;
    public string Version => "test";
    public bool IsTickThread => TickThread;
    public bool OnServerWorldThread => TickThread && ServerWorldThread;
    public readonly HashSet<string> Features = new(StringComparer.Ordinal);  // what this backend claims (no kiln.caps)
    public bool HasFeature(string name) => Features.Contains(name);
    public nint Service(string name, uint minVersion) => Tables.GetValueOrDefault(name);

    public void Log(ulong owner, LogLevel level, string text) => Lines.Add($"{level}: {text}");

    /// <summary>The retired instance's own call (Kiln running its code as it unloads) says it did nothing, once per member.
    /// The state alone would not show a member that forgot to: its tracker refuses a gone mod too.</summary>
    public void AssertRetiredSaid(ModContext mod, params string[] apis)
    {
        foreach (var api in apis)
            Assert.Contains(Lines, l => l.Contains($"{mod.Info.Id}: {api} was called after the mod unloaded", StringComparison.Ordinal) &&
                                        l.Contains("as it unloaded", StringComparison.Ordinal));
    }
}

/// <summary>Fresh Kiln state per test: an offline backend (so a new capability registry binding), an empty bus and
/// service tick. The services' own statics stay as the process has them: their rows are reported again through
/// <see cref="StartRows"/>.</summary>
public abstract class ContractTest : IDisposable
{
    private readonly IKilnBackend _previous = Kiln.Backend.Current;
    internal readonly OfflineBackend Backend = new();
    private ulong _step;

    protected ContractTest()
    {
        Kiln.Backend.Current = Backend;
        ServiceTick.Reset();
        ServiceTick.AutoStartEnabled = false;
        OffTickPoller.InlineForTests = true;  // Kiln's file polls run in Step(), not on a pool timer
        Events.Reset();
        HostAccess.Current = null;
    }

    public virtual void Dispose()
    {
        // The runner's threads are the pool's: a mod left on this one would be the caller of a later test's Task.Run.
        HostAccess.Current = null;
        if (ReferenceEquals(Kiln.Backend.Current, Backend)) Kiln.Backend.Current = _previous;
    }

    /// <summary>One service tick (as the host drives it).</summary>
    internal void Step(int n = 1)
    {
        for (var i = 0; i < n; i++)
        {
            _step++;
            ServiceTick.Run(HostAccess.Tick(_step, (uint)_step * 2, 2, 0, 40.8));
        }
    }

    /// <summary>Reports every <see cref="ServiceCapRows"/> the assembly holds again under this test's registry binding:
    /// the test process started the services once, under an earlier test's binding. For what the rows say, not for when
    /// they are there: that a service reports them at its start, with no call made, is proven on fresh copies of the
    /// assemblies (<see cref="ServiceStartTests"/>).</summary>
    internal static void StartRows(Assembly service)
    {
        foreach (var rows in RowSets(service)) rows.Ensure();
    }

    internal static IEnumerable<ServiceCapRows> RowSets(Assembly service)
    {
        foreach (var type in service.GetTypes())
            foreach (var f in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (f.FieldType == typeof(ServiceCapRows) && f.GetValue(null) is ServiceCapRows rows)
                    yield return rows;
    }

    /// <summary>The row is off because there is no game here, and says so.</summary>
    internal static Capability AssertOffline(string name)
    {
        var row = Capabilities.Get(name);
        Assert.True(row.State == CapabilityState.Unavailable, $"{name}: {Capabilities.Why(name)}");
        Assert.True(row.Reason == CapabilityReason.Offline, $"{name}: {Capabilities.Why(name)}");
        Assert.False(Capabilities.Is(name));
        return row;
    }

    /// <summary>With no game: a row of the service's own is off and names what it needs; a sigdb feature the service
    /// serves has no row (the core reports features; the service lowers one in a game where the core claims it and the
    /// service is missing), and the service's start has handled it.</summary>
    internal static void AssertOffOffline(string name, string needs)
    {
        if (ServiceCaps.IsServedFeature(name))
        {
            Assert.Equal(CapabilityReason.Unknown, Capabilities.Get(name).Reason);
            Assert.False(Capabilities.Is(name));
            return;
        }
        Assert.StartsWith(needs, AssertOffline(name).ReasonText);
    }

    /// <summary>The call throws <see cref="KilnUnavailableException"/> naming <paramref name="capability"/>, and a
    /// <c>catch (NotSupportedException)</c> written before dev.27 still catches it.</summary>
    internal static KilnUnavailableException AssertUnavailable(string capability, Action call)
    {
        NotSupportedException? caught = null;
        try
        {
            call();
        }
        catch (NotSupportedException e)
        {
            caught = e;
        }
        var k = Assert.IsType<KilnUnavailableException>(caught);
        Assert.Equal(capability, k.Capability);
        Assert.False(string.IsNullOrEmpty(k.Reason), $"{capability}: the exception gives no reason");
        return k;
    }

    internal static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance, parameters)
        ?? throw new InvalidOperationException($"{type.Name}.{name}({string.Join(", ", parameters.Select(p => p.Name))}) not found");

    internal static PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"{type.Name}.{name} not found");

    internal static void AssertRequires(MemberInfo member, params string[] capabilities)
    {
        var names = member.GetCustomAttributes<RequiresCapabilityAttribute>().Select(a => a.Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(capabilities.Order(StringComparer.Ordinal).ToArray(), names);
    }

    internal static void AssertHas<T>(MemberInfo member) where T : Attribute =>
        Assert.True(member.GetCustomAttribute<T>() is not null, $"{member.DeclaringType?.Name}.{member.Name} has no [{typeof(T).Name.Replace("Attribute", "")}]");
}
