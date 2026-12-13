// SPDX-License-Identifier: MIT
// Queries.RaycastColliders (since 0.2.0-dev.33, api-geometry): the mirror of kiln_queries.h's collider ray, the argument
// checks before availability, the row naming itself on the kit's older table, and the answer mapping over a table with the
// member: a refusal is Ok = false (never clear), a proven clear segment is Ok without a hit, and a contact maps its owner,
// position, normal, distance and prop flag.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace QueriesTests;

public sealed unsafe class ColliderRayTests
{
    private static readonly WorldPosition A = new(100, 50, 100), B = new(110, 50, 100);

    private sealed class ColliderBackend(IKilnBackend inner, nint table) : IKilnBackend
    {
        public string Version => inner.Version;
        public bool IsTickThread => inner.IsTickThread;
        public bool HasFeature(string name) => inner.HasFeature(name);
        public void Log(ulong owner, LogLevel level, string text) => inner.Log(owner, level, text);
        public nint Service(string name, uint minVersion) => name == QueriesCaps.Service ? table : inner.Service(name, minVersion);
    }

    private static int _mode;  // 0 refuse, 1 clear, 2 hit
    private static int _calls;
    private static readonly byte* Refusal = Utf8("ColliderRayUnavailable");

    private static byte* Utf8(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var p = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
        bytes.CopyTo(new Span<byte>(p, bytes.Length));
        return p;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Ray(ulong owner, QueriesNative.RayRequest* request, QueriesNative.ColliderRayResultData* result)
    {
        _calls++;
        if (request == null || result == null || result->Size < sizeof(QueriesNative.ColliderRayResultData)) return QueriesNative.InvalidArgument;
        switch (_mode)
        {
            case 0:
                result->Ok = 0;
                result->Reason = new NativeStr { Ptr = Refusal, Len = (nuint)"ColliderRayUnavailable".Length };
                break;
            case 1:
                result->Ok = 1;
                break;
            default:
                result->Ok = 1;
                result->Hit = 1;
                result->IsProp = 1;
                result->Entity = 4711;
                result->Position = new QueriesNative.Vec3(new WorldPosition(104.5, 50, 100));
                (result->Normal0, result->Normal1, result->Normal2) = (-1, 0, 0);
                result->Distance = 4.5;
                break;
        }
        return QueriesNative.Ok;
    }

    [Fact]
    public void ColliderRay_mirror_matches_the_header()
    {
        Assert.Equal(88, sizeof(QueriesNative.ColliderRayResultData));
        Assert.Equal(8, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Reason)));
        Assert.Equal(24, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Hit)));
        Assert.Equal(32, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Entity)));
        Assert.Equal(40, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Position)));
        Assert.Equal(64, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Normal0)));
        Assert.Equal(80, (int)Marshal.OffsetOf<QueriesNative.ColliderRayResultData>(nameof(QueriesNative.ColliderRayResultData.Distance)));
        Assert.Equal(192, (int)Marshal.OffsetOf<QueriesNative.ColliderTail>(nameof(QueriesNative.ColliderTail.CoverageSlot)));
        Assert.Equal(200, (int)Marshal.OffsetOf<QueriesNative.ColliderTail>(nameof(QueriesNative.ColliderTail.RayCollidersBy)));
        Assert.Equal(208, sizeof(QueriesNative.ColliderTail));
        var repo = typeof(ColliderRayTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "KilnRepository")?.Value;
        if (repo is null) return;  // the project has no repository path: the sizes above are the check
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_queries.h"));
        Assert.Contains("typedef struct KilnQueryColliderRayResult { /* 88 bytes */", header);
        Assert.Contains("sizeof(KilnQueriesApi) = 208", header);
    }

    [Fact]
    public void ColliderRay_checks_the_segment_then_names_its_row_on_an_older_table()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.RaycastColliders(new WorldPosition(double.NaN, 0, 0), B)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.RaycastColliders(A, A)));
        Assert.Throws<ArgumentException>(() => kiln.Run(() => Queries.RaycastColliders(A, new WorldPosition(A.X + 300, A.Y, A.Z))));
        var off = Assert.Throws<KilnUnavailableException>(() => kiln.Run(() => Queries.RaycastColliders(A, B)));
        Assert.Equal("queries.collider_ray", off.Capability);
        Assert.False(kiln.Run(() => Capabilities.Is("queries.collider_ray")));
    }

    [Fact]
    public void ColliderRay_a_refusal_is_never_clear_and_a_contact_maps_every_field()
    {
        using var kiln = new KilnHarness();
        kiln.Step(2);
        var table = new QueriesNative.ColliderTail();
        ((QueriesNative.Table*)&table)->Header = new ServiceHeader { Size = (uint)sizeof(QueriesNative.ColliderTail), Version = QueriesNative.Version };
        table.RayCollidersBy = &Ray;
        var previous = Backend.Current;
        try
        {
            Backend.Current = new ColliderBackend(previous, (nint)(&table));
            QueriesNative.Forget();
            kiln.Run(() =>
            {
                // The row stays off on every build today: the call refuses before the table is asked.
                _calls = 0;
                Assert.Equal("queries.collider_ray", Assert.Throws<KilnUnavailableException>(() => Queries.RaycastColliders(A, B)).Capability);
                Assert.Equal(0, _calls);

                // A build that qualifies the cast reports the row; its refusals stay Ok = false.
                Capabilities.Report("queries.collider_ray", CapabilityState.Available);
                _mode = 0;
                var refused = Queries.RaycastColliders(A, B);
                Assert.False(refused.Ok);
                Assert.Equal("ColliderRayUnavailable", refused.Reason);
                Assert.Null(refused.Hit);
                Assert.Equal("unknown (ColliderRayUnavailable)", refused.DisplayName);

                _mode = 1;
                var clear = Queries.RaycastColliders(A, B);
                Assert.True(clear.Ok);
                Assert.Null(clear.Hit);
                Assert.Equal("clear", clear.DisplayName);

                _mode = 2;
                var hit = Queries.RaycastColliders(A, B);
                Assert.True(hit.Ok);
                Assert.NotNull(hit.Hit);
                Assert.Equal(new EntityId(4711), hit.Hit!.Entity);
                Assert.True(hit.Hit.IsProp);
                Assert.Equal(new WorldPosition(104.5, 50, 100), hit.Hit.Position);
                Assert.Equal(new Vector3(-1, 0, 0), hit.Hit.Normal);
                Assert.Equal(4.5, hit.Hit.Distance);
                Assert.Equal("prop 4711 at (104.5, 50, 100) after 4.5 m", hit.Hit.DisplayName);
                Assert.Equal("hit prop 4711 at (104.5, 50, 100) after 4.5 m", hit.DisplayName);
                Assert.Equal(3, _calls);
                Capabilities.Report("queries.collider_ray", CapabilityState.Unavailable, CapabilityReason.SymbolMissing, "test end");
            });
        }
        finally
        {
            Backend.Current = previous;
            QueriesNative.Forget();
        }
    }

    [Fact]
    public void ColliderRay_display_names_say_whose_surface()
    {
        Assert.Equal("static geometry at (1, 2, 3) after 0 m", ColliderRays.HitName(0, false, new WorldPosition(1, 2, 3), 0));
        Assert.Equal("entity 9 at (1.25, 2, -3) after 1.5 m", ColliderRays.HitName(9, false, new WorldPosition(1.25, 2, -3), 1.5));
        Assert.Equal("prop 9 at (1, 2, 3) after 2 m", ColliderRays.HitName(9, true, new WorldPosition(1, 2, 3), 2));
    }
}
