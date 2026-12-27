// SPDX-License-Identifier: MIT
// kiln:modValues (schema/registry/kiln/modValues.json; the Gate's declared registries, DESIGN 6.2, lane G13): every active
// mod-value definition as an entry of Kiln's own declared registry "<owner>:<id>" (kind, range, initial, scale, where it lives,
// version, thresholds), so packs, views and Conflicts see the definitions under Kiln names. Read-only: a definition is its mod's
// contract with the saved values; the values stay in the ledger. Given to kiln.registry.declared (its binder's entries)
// whenever a definition is activated or retired; without kiln.content's declared registries nothing happens.
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class ModValueDeclared
{
    internal const string Name = "kiln:modValues";
    private const string Service = "kiln.registry.declared";
    private static readonly object Gate = new();
    private static string _given = "";
    private static ulong _owner;

    [StructLayout(LayoutKind.Sequential)]
    private struct Table  // kiln_registry_declared.h v1: only the members this file calls are typed
    {
        public ServiceHeader Header;
        public void* Declare;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, NativeStr, byte*, nuint, nuint*, int> Entries;
    }

    /// <summary>Tests: what would be given (the entries' JSON), instead of the native table.</summary>
    internal static Action<string>? TestSink;

    internal static JsonObject EntriesOf(IReadOnlyList<Def> defs)
    {
        var entries = new JsonObject();
        foreach (var d in defs)
            entries[d.Qualified] = new JsonObject
            {
                ["kind"] = Def.Lower(d.Kind),
                ["min"] = (double)d.Min, ["max"] = (double)d.Max, ["initial"] = (double)d.Initial,
                ["scale"] = d.Scale,
                ["persistence"] = d.Persistence == ModValuePersistence.Carried ? "carried" : "world",
                ["version"] = d.Version,
                ["thresholds"] = d.Thresholds.Length,
            };
        return entries;
    }

    /// <summary>The definitions changed: the registry's entries again (when they differ from the last ones given).</summary>
    internal static void Publish(ModValueDefinitions defs)
    {
        // Let an in-flight sender take the next snapshot. Registry calls and the report callback
        // may themselves activate or retire a definition, on this thread or another.
        lock (Gate)
        {
            if (_sending) { _pending = defs; return; }
            _sending = true;
        }
        try
        {
            while (true)
            {
                PublishNow(defs);
                lock (Gate)
                {
                    if (_pending == null) { _sending = false; return; }
                    defs = _pending;
                    _pending = null;
                }
            }
        }
        catch
        {
            lock (Gate) { _pending = null; _sending = false; }
            throw;
        }
    }

    private static bool _sending;
    private static ModValueDefinitions? _pending;

    private static void PublishNow(ModValueDefinitions defs)
    {
        try
        {
            var text = EntriesOf(defs.AllActive()).ToJsonString();
            if (text == _given) return;
            if (TestSink is { } sink) { sink(text); _given = text; return; }
            var t = (Table*)Backend.Current.Service(Service, 1);
            if (t == null || t->Header.Size < (uint)sizeof(Table) || t->Entries == null) return;
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.modvalues.declared");
            var reg = Encoding.UTF8.GetBytes(Name);
            var body = Encoding.UTF8.GetBytes(text);
            var report = new byte[1024];
            nuint len = 0;
            int rc;
            fixed (byte* r = reg, b = body, o = report)
                rc = t->Entries(_owner, new NativeStr { Ptr = r, Len = (nuint)reg.Length }, new NativeStr { Ptr = b, Len = (nuint)body.Length }, o, (nuint)report.Length, &len);
            if (rc == 0) _given = text;
            else
                defs.Report?.Invoke(string.Create(CultureInfo.InvariantCulture,
                    $"mod-values: {Name} did not take the definitions ({rc}): {Encoding.UTF8.GetString(report, 0, (int)Math.Min(len, (nuint)report.Length))}"));
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException)
        {
            // no native backend here (tests, the test kit): definitions are the ledger's only
        }
    }

    internal static void ResetForTests()
    {
        lock (Gate) _given = "";
    }
}
