// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kiln;
using Kiln.FakeUi;
using Xunit;

namespace UiInventoryTestSuite;

[Collection(UiSerial.Name)]
public sealed unsafe class OfferTextJoinTests
{
    private static int _resets, _reads;

    [Fact]
    public void A_large_prompt_snapshot_uses_the_split_content_document_on_a_small_channel()
    {
        const BindingFlags ctor = BindingFlags.Instance | BindingFlags.NonPublic;
        var peer = (NetPeer)Activator.CreateInstance(typeof(NetPeer), ctor, null, [1u], null)!;
        var channel = (NetChannel)Activator.CreateInstance(typeof(NetChannel), ctor, null,
            [ContentSync.ChannelName, ContentSync.ChannelVersion, false, null, 1024], null)!;
        channel.Register<OfferTextSync.Snapshot>(4, static (m, w) => m.Encode(w), OfferTextSync.Snapshot.Decode);
        var texts = Enumerable.Range(0, 32).Select(i => $"Talk {i} {new string('é', 24)}")
            .Select(s => new OfferTextSync.Text(OfferTextSync.TagId(s), s)).ToArray();
        var snapshot = new OfferTextSync.Snapshot(7, 8, texts);
        var writer = new NetWriter();
        snapshot.Encode(writer);
        Assert.True(writer.Length > channel.MaxMessageBytes);
        var part = new ContentSync.PartMsg(1, 1, 1, 4096, 0, 0, 2, 1,
            new byte[ContentSync.PartSize(64 * 1024, channel.MaxMessageBytes)]);
        var encoded = new NetWriter();
        part.Encode(encoded);
        Assert.InRange(encoded.Length, 512, channel.MaxMessageBytes);
        const BindingFlags fields = BindingFlags.Static | BindingFlags.NonPublic;
        var join = typeof(OfferTextSync).GetField("_joinSnapshot", fields)!;
        var due = typeof(ContentSync).GetField("_offerJoinExport", fields)!;
        var before = join.GetValue(null);
        var previous = due.GetValue(null);
        try
        {
            Assert.False(OfferTextSync.SendLive(channel, peer, snapshot));
            Assert.Equal("Immediate", due.GetValue(null)!.ToString());
            var document = JsonNode.Parse(OfferTextSync.WithDefinitions("{}"))!.AsObject();
            Assert.Equal(texts, OfferTextSync.ReadDefinitions(document)!.Texts);
            due.SetValue(null, Enum.ToObject(due.FieldType, 0));
            Assert.False(OfferTextSync.SendLive(channel, peer, snapshot));
            Assert.Equal("None", due.GetValue(null)!.ToString());
        }
        finally
        {
            join.SetValue(null, before);
            due.SetValue(null, previous);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint Reset(ulong owner) { ++_resets; return 0; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Define(ulong owner, uint kind, NativeStr json, byte* result, nuint cap, nuint* length) =>
        ContentNative.Unavailable;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int List(byte* result, nuint cap, nuint* length)
    {
        ++_reads;
        *length = 2;
        if (cap <= 2) return ContentNative.BufferTooSmall;
        "[]\0"u8.CopyTo(new Span<byte>(result, 3));
        return ContentNative.Ok;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Prompts_do_not_require_the_item_registry_and_unsupported_definitions_report_one_error(bool hasSlots, bool items)
    {
        var field = typeof(Content).GetField("_table", BindingFlags.NonPublic | BindingFlags.Static)!;
        var previous = field.GetValue(null);
        var backend = Backend.Current;
        ContentNative.Table table = default;
        table.Header = new ServiceHeader { Size = (uint)sizeof(ContentNative.Table), Version = 4 };
        table.UndefineOwner = &Reset;
        if (hasSlots)
        {
            table.Define = &Define;
            table.Definitions = &List;
        }
        try
        {
            Backend.Current = new FakeUiTable.Backend();
            field.SetValue(null, Pointer.Box(&table, typeof(ContentNative.Table*)));
            _resets = _reads = 0;
            Assert.False(Capabilities.Is("content.new"));
            var snapshot = new OfferTextSync.Snapshot(7, 1, [new(OfferTextSync.TagId("Trade"), "Trade")]);
            var rows = new JsonArray(new JsonObject
            {
                ["offerTexts"] = new JsonObject { ["epoch"] = 7UL, ["revision"] = 1UL, ["texts"] = snapshot.Entries() },
            });
            if (items)
                foreach (var kind in new[] { "item", "recipe" })
                    rows.Add(new JsonObject { ["kind"] = kind, ["definition"] = new JsonObject { ["guid"] = Guid.NewGuid().ToString() } });
            var doc = new JsonObject { ["@definitions"] = rows };
            Assert.Equal(snapshot.Texts, OfferTextSync.ReadDefinitions(doc)!.Texts);
            var result = ContentSync.DefineFromServer(doc);
            Assert.Equal(1, _resets);
            Assert.Equal(0, _reads);
            Assert.Equal((0, 0), (result.Defined, result.Local));
            var reply = ContentSync.MakeApplyAck(1, ContentNative.Ok, 1, 0, result.Errors, 0);
            Assert.Equal(items ? 1 : 0, reply.Result);
            if (items) Assert.Contains("content.new", Assert.Single(result.Errors));
            else Assert.Empty(result.Errors);
        }
        finally
        {
            field.SetValue(null, previous);
            Backend.Current = backend;
        }
    }
}
