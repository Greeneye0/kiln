// SPDX-License-Identifier: MIT
// A wrapper that remembers a missing table asks once more before it fails, so a table that is there by the call (it came
// after the first look: a test's own backend, a table published late) works at the first call, not only after the
// refresh 25 steps later (kiln#431, question 3). Players.Require, Progression.Require, KnowledgeNative.Require and
// GameTree.Need, each against a backend that serves a stand-in table after the wrapper remembered a miss.
using System.Reflection;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.PlayerTests;

public sealed unsafe class RequireLooksAgainTests : IDisposable
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    private const int TableBytes = 16384;  // more than any of the four tables: only the header is read here

    private readonly IKilnBackend _previousBackend = Backend.Current;
    private readonly List<(FieldInfo Field, object? Value)> _saved = [];
    private readonly Dictionary<string, nint> _tables = new(StringComparer.Ordinal);

    private sealed class TablesBackend(Dictionary<string, nint> tables) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => tables.GetValueOrDefault(name);
        public ulong OwnerCreate(string id) => 1;
    }

    public RequireLooksAgainTests()
    {
        Backend.Current = new TablesBackend(_tables);
        Capabilities.Reset();
    }

    public void Dispose()
    {
        foreach (var (field, value) in _saved) field.SetValue(null, value);
        Backend.Current = _previousBackend;
        Capabilities.Reset();
    }

    [Theory]
    [InlineData("Kiln.Players", "Kiln.Players", "kiln.players", "Kiln.Players", "_table", "Require")]
    [InlineData("Kiln.Players", "Kiln.Progression", "kiln.progression", "Kiln.Progression", "_table", "Require")]
    [InlineData("Kiln.Quests", "Kiln.KnowledgeNative", "kiln.knowledge", "Kiln.KnowledgeNative", "_table", "Require")]
    [InlineData("Kiln.Skills", "Kiln.SkillsNative", "kiln.skills", "Kiln.GameTree", "_t", "Need")]
    public void A_table_that_came_after_a_remembered_miss_works_at_the_first_call(string assembly, string wrapper, string service,
        string caller, string tableField, string method)
    {
        var asm = Assembly.Load(assembly);
        var type = asm.GetType(wrapper, throwOnError: true)!;
        RememberMiss(type.GetField(tableField, Hidden)!, type.GetField("_looked", Hidden)!);

        var table = NativeMemory.AllocZeroed(TableBytes);  // never freed: a published table lives for the process
        ((uint*)table)[0] = TableBytes;  // size
        ((uint*)table)[1] = 1;  // version
        _tables[service] = (nint)table;

        var require = asm.GetType(caller, throwOnError: true)!.GetMethod(method, Hidden)!;
        var got = require.Invoke(null, require.GetParameters().Length == 0 ? [] : ["test"]);
        Assert.Equal((nint)table, (nint)Pointer.Unbox(got!));
    }

    // the wrapper asked before the table was there and keeps the "no" (its table null, its looked flag set)
    private void RememberMiss(FieldInfo table, FieldInfo looked)
    {
        _saved.Add((table, table.GetValue(null)));
        _saved.Add((looked, looked.GetValue(null)));
        table.SetValue(null, Pointer.Box(null, table.FieldType));
        looked.SetValue(null, true);
    }
}
