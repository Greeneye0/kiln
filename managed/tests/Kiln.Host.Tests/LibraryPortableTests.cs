// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Xunit;
using Sample = (int Tier, ulong Amount, Kiln.LibraryBytes Tag);

namespace Kiln.Host.Tests;

public sealed class LibraryPortableTests : LibraryHarness
{
    private static string Values([CallerFilePath] string self = "") => Path.Combine(
        Path.GetDirectoryName(self)!, "../../../schema/fixtures/libraries/portable/values.txt");

    private static ModCandidate Client(string provider)
    {
        var request = JsonNode.Parse(provider)!;
        request["id"] = "viewer";
        request["entryAssembly"] = "Viewer.dll";
        request["dependencies"] = new JsonObject { ["exchange"] = "^1" };
        var libraries = request["libraries"]!.AsObject();
        var member = libraries["provides"]![0]!.DeepClone().AsObject();
        libraries.Remove("provides");
        member.Remove("name");
        member.Remove("version");
        member["id"] = "exchange:api.roundTrip";
        member["major"] = 1;
        member["range"] = "^1";
        libraries["uses"] = new JsonArray(member);
        return LibraryManifestTests.Candidate(request.ToJsonString());
    }

    private static string? Decode(byte[] record, out Sample value)
    {
        value = default;
        if (record.Length < 17 || BinaryPrimitives.ReadUInt16LittleEndian(record) != record.Length ||
            record[16] + 17 != record.Length) return "short";
        if (record[2] != 1 || record[3] != 1) return "unsupported";
        value = (BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(4)),
            BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(8)), new LibraryBytes(record.AsSpan(17)));
        return null;
    }

    private static byte[] Encode(Sample value)
    {
        var bytes = new byte[17 + value.Tag.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, checked((ushort)bytes.Length));
        bytes[2] = bytes[3] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), value.Tier);
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8), value.Amount);
        bytes[16] = checked((byte)value.Tag.Length);
        value.Tag.Span.CopyTo(bytes.AsSpan(17));
        return bytes;
    }

    [Fact]
    public void TheSharedRecordsReachRealBoundCallsOnlyWhenTheirProjectionIsExact()
    {
        var source = LibraryVectorTests.Fixture("portable/provider");
        Assert.Throws<InvalidDataException>(() => Manifest.Parse(source.Replace("\"u64\"", "\"pointer\"")));
        var provider = LibraryManifestTests.Candidate(source);
        Plan(provider, Client(source));
        const string id = "exchange:api.roundTrip";
        var key = new LibraryCall<Sample, Sample>(id, Shape(id));
        var entered = 0;
        var owner = Stage("exchange", api => api.Provide(key, value =>
        {
            entered++;
            return LibraryAnswer<Sample>.Accept(value);
        }));
        LibraryBinding<Sample, Sample> bound = default;
        Stage("viewer", api => bound = api.Bind(key));
        Publish();
        var rows = 0;
        var lossy = 0;
        Step("viewer", api =>
        {
            foreach (var line in File.ReadLines(Values()).Where(l => l.Length != 0 && l[0] != '#'))
            {
                rows++;
                var parts = line.Split(' ');
                Assert.Equal(5, parts.Length);
                var bytes = Convert.FromHexString(parts[2]);
                var before = entered;
                var failure = Decode(bytes, out var value);
                if (failure is not null)
                {
                    Assert.Equal(parts[1], failure);
                    Assert.Equal(before, entered);
                    continue;
                }
                Assert.Equal(int.Parse(parts[3], CultureInfo.InvariantCulture), value.Tier);
                Assert.Equal(ulong.Parse(parts[4], CultureInfo.InvariantCulture), value.Amount);
                bytes.AsSpan().Fill(0xcc);
                // Never feed a number-only adapter an integer it cannot represent.
                var exact = (UInt128)(double)value.Amount == value.Amount;
                Assert.Equal(parts[1] != "integerOnly", exact);
                if (!exact) lossy++;
                var result = bound.TryCall(api.World, value);
                if (parts[1] == "invalid")
                {
                    Assert.Equal(LibraryStatus.InvalidRequest, result.Status);
                    Assert.Equal(before, entered);
                    continue;
                }
                Assert.True(result.Succeeded, result.Reason);
                Assert.Equal(before + 1, entered);
                Assert.Equal(Convert.FromHexString(parts[2]), Encode(result.Value));
            }
        });
        Assert.Equal(12, rows);
        Assert.Equal(5, entered);
        Assert.Equal(2, lossy);
        Assert.Empty(Faults);

        owner.Mod.ModContext.BeginUnload();
        Assert.Null(owner.Mod.ModContext.UnloadWaitsFor());
        Plan(provider);
        Stage("exchange", api => api.Provide(key, value =>
        {
            entered++;
            return LibraryAnswer<Sample>.Accept(value);
        }));
        Publish();
        Step("viewer", api => Assert.Equal(LibraryStatus.StaleGeneration,
            bound.TryCall(api.World, (42, 1, new LibraryBytes([1]))).Status));
        Assert.Equal(5, entered);
    }
}
