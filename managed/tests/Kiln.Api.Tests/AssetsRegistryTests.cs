// SPDX-License-Identifier: MIT
// Assets.RegistryJson / Registry / RegistryEntry: the asset registry as kiln.assets reports it (registry_json, 0.2.0-dev.32
// round 3), over a fake kiln.assets; an older kiln.assets (a table without the member) answers "not available" and no rows.
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.Api.Tests;

public class AssetsRegistryTests : KilnTest
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int JsonFn(nint buf, nuint cap, nint outLen);

    private const string Report = """
        {"format":1,"registry":"assets","counts":{"entries":1,"layers":2,"served":1,"pending":0,"conflicts":1},
         "entries":[{"id":"game:resource.b5ce8765/1d622bd9-8170-41b1-822e-d3984b386d95","kind":"resource","game":true,"source":"file",
           "winner":"retex-b","usedBy":["fx-mod:vfx/burst"],
           "layers":[{"who":"retex-a","mod":"retex-a","generation":0,"via":"resource","origin":"manifest","source":"file:item.bin","served":false,"state":"beneath"},
                     {"who":"retex-b","mod":"retex-b","generation":1,"via":"gate","origin":"gate","source":"retex-b:file/item.bin","served":true}]}],
         "conflicts":[{"asset":"game:resource.b5ce8765/1d622bd9-8170-41b1-822e-d3984b386d95","kind":"overridden","winner":"retex-b","losers":["retex-a"],"certainty":"certain","text":"x"}]}
        """;

    private nint _table;
    private FakeServiceRegistration? _service;
    private readonly List<Delegate> _keep = [];

    private void Publish(bool withRegistry)
    {
        var size = withRegistry ? Marshal.SizeOf<AssetsNative.TableRegistry>() : Marshal.SizeOf<AssetsNative.Table>();
        _table = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, _table, size);
        Marshal.WriteInt32(_table, size);
        if (withRegistry)
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(Report);
            JsonFn fn = (buf, cap, outLen) =>
            {
                Marshal.WriteInt64(outLen, bytes.Length);
                if ((long)cap < bytes.Length + 1) return 5;  // KILN_ERR_BUFFER_TOO_SMALL: ask again with the size
                Marshal.Copy(bytes, 0, buf, bytes.Length);
                Marshal.WriteByte(buf, bytes.Length, 0);
                return 0;
            };
            _keep.Add(fn);
            Marshal.WriteIntPtr(_table, (int)Marshal.OffsetOf<AssetsNative.TableRegistry>(nameof(AssetsNative.TableRegistry.RegistryJson)),
                Marshal.GetFunctionPointerForDelegate(fn));
        }
        _service = new(Backend.Tables, "kiln.assets", _table);
        typeof(Assets).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.SetValue(null, null);
    }

    public override void Dispose()
    {
        try { base.Dispose(); }
        finally
        {
            typeof(Assets).GetField("_table", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.SetValue(null, null);
            _service?.Dispose();
            if (_table != 0) Marshal.FreeHGlobal(_table);
            GC.KeepAlive(_keep);
        }
    }

    [Fact]
    public void The_registry_reads_kiln_assets_report_typed()
    {
        Publish(withRegistry: true);
        Assert.Contains("\"registry\":\"assets\"", Assets.RegistryJson());
        var rows = Assets.Registry();
        var row = Assert.Single(rows);
        Assert.Equal("game:resource.b5ce8765/1d622bd9-8170-41b1-822e-d3984b386d95", row.Id);
        Assert.Equal("resource", row.Kind);
        Assert.True(row.Game);
        Assert.Equal("file", row.Source);
        Assert.Equal("retex-b", row.Winner);
        Assert.Equal(["fx-mod:vfx/burst"], row.UsedBy);
        Assert.Equal(2, row.Layers.Count);
        Assert.Equal(new AssetLayer("retex-a", "retex-a", 0, "resource", "manifest", "file:item.bin", false, "beneath"), row.Layers[0]);
        Assert.True(row.Layers[1].Served);
        Assert.Equal(1, row.Layers[1].Generation);
        Assert.Null(row.Layers[1].State);
        Assert.Same(null, Assets.RegistryEntry("game:texture/00000000-0000-0000-0000-000000000000"));
        Assert.Equal(row.Id, Assets.RegistryEntry("GAME:resource.b5ce8765/1D622BD9-8170-41B1-822E-D3984B386D95")?.Id);
    }

    [Fact]
    public void An_older_kiln_assets_has_no_registry()
    {
        Publish(withRegistry: false);
        Assert.Equal("{\"available\":false}", Assets.RegistryJson());
        Assert.Empty(Assets.Registry());
        Assert.Null(Assets.RegistryEntry("game:texture/00000000-0000-0000-0000-000000000000"));
    }
}
