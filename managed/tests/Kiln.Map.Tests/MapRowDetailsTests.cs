// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace MapTests;

public sealed unsafe class MapRowDetailsTests
{
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Copy(MapNative.GameRowDetail* rows, uint capacity, uint* count, ulong* step)
    {
        *count = 1;
        *step = 42;
        if (capacity == 0) return MapNative.Ok;
        var stride = rows->Size;
        *rows = default;
        rows->Size = stride;
        rows->Entity = 123;
        rows->Marker.Type = 45;
        rows->Marker.Visibility = 2;
        rows->Marker.X = 1.5;
        var bytes = "Shrine"u8;
        for (var i = 0; i < bytes.Length; ++i) rows->DisplayName[i] = bytes[i];
        return MapNative.Ok;
    }

    [Fact]
    public void Additive_layout_keeps_v2_prefix_and_copies_identity()
    {
        Assert.Equal(312, sizeof(MapNative.GameRowDetail));
        Assert.Equal(32, MapNative.MarkersV2Size);
        Assert.Equal(32, (int)Marshal.OffsetOf<MapNative.MarkersTable>(nameof(MapNative.MarkersTable.GameRowsDetail)));
        MapNative.MarkersTable table = default;
        table.Header.Size = (uint)sizeof(MapNative.MarkersTable);
        table.GameRowsDetail = &Copy;
        var rows = MapGameMarkerCalls.DetailsFrom(&table);
        var row = Assert.Single(rows);
        Assert.Equal(new EntityId(123), row.Entity);
        Assert.Equal(45u, row.Marker.Type.Id);
        Assert.Equal(1.5, row.Marker.Position.X);
        Assert.Equal("Shrine", row.DisplayName);
        table.Header.Size = 40;  // native v3 (dev.32 to 33.x): no later member, details as before
        Assert.Single(MapGameMarkerCalls.DetailsFrom(&table));
        table.Header.Size = 32;  // native v2: the new slot must not be read
        Assert.Empty(MapGameMarkerCalls.DetailsFrom(&table));
        Assert.Empty(MapGameMarkerCalls.DetailsFrom(null));
    }

    [Fact]
    public void Display_name_is_never_null_or_empty()
    {
        var marker = new MapGameMarkerRow(new MarkerIcon(45), MarkerIcon.None, MapGameMarkerVisibility.Visible, default, 0);
        foreach (var name in new string?[] { null, "", "  " })
            Assert.Equal("Map marker 0000002d", new MapGameMarkerDetail(marker, EntityId.None, name).DisplayName);
    }
}
