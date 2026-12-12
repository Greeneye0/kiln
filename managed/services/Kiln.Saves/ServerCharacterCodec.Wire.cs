// SPDX-License-Identifier: MIT
// The uncompressed upload supplied by kiln.characters. The native layer owns both compression
// envelopes and the original wire bytes. See docs/re/player-storage.md, character-exact.mjs.
// Every count is bounded before allocation. Never rebuild records of an unrecognized revision.
namespace Kiln;

internal sealed class ServerCharacterWire
{
    internal sealed record Item(byte Slot, uint Id, ushort Count, byte? Level = null,
        uint? Durability = null, uint? MaxDurability = null, uint? Liquid = null, uint? MaxLiquid = null,
        byte[]? Appearance = null, byte? MaxUpgrades = null, byte? Upgrades = null,
        uint? SocketId = null, byte? SocketLevel = null);

    internal sealed record Bag(byte MainPages, Item[] Main, byte BackpackPages, Item[] Extra,
        ushort?[] References, ushort FirstPage, ushort SecondPage, byte Selected, byte Flag, uint[] Materials)
    {
        internal static Bag Empty => new(5, [], 0, [], new ushort?[4], 2, 3, 0, 0, new uint[4]);
    }

    internal int Version = 5;
    internal byte[] Appearance = new byte[38];
    internal float[] Attributes = [1, 1, 1, 1, 1];
    internal int Level = 1;
    internal uint Xp;
    internal Dictionary<uint, byte> Skills = [];
    internal byte[] Buffs = new byte[4];
    internal long Hunger;
    internal Item?[] Equipment = new Item?[16];
    internal Bag Inventory = Bag.Empty;
    internal Dictionary<uint, uint> Knowledge = [];

    internal static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    private static byte[] Take(BinaryReader r, int length)
    {
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException("Truncated player_character.");
        return bytes;
    }

    private static void SkipBuffs(BinaryReader r)
    {
        var count = r.ReadUInt32();
        Require(count <= 38, "Too many character buffs.");
        ReadOnlySpan<int> widths = [1, 4, 4, 1, 8, 52];
        for (var i = 0; i < count; i++)
        {
            Take(r, 20);
            var flags = r.ReadUInt16();
            Require(flags <= 63, "Unknown buff flags.");
            for (var b = 0; b < widths.Length; b++)
                if ((flags & (1 << b)) != 0) Take(r, widths[b]);
        }
    }

    internal static void ValidateBuffs(byte[] bytes)
    {
        using var r = new BinaryReader(new MemoryStream(bytes, false));
        SkipBuffs(r);
        Require(r.BaseStream.Position == bytes.Length, "Trailing buff data.");
    }

    private static Item ReadItem(BinaryReader r)
    {
        var slot = r.ReadByte();
        var id = r.ReadUInt32();
        var count = r.ReadUInt16();
        var flags = r.ReadByte();
        Require(flags <= 63, "Unknown item flags.");
        bool Has(int bit) => (flags & (1 << bit)) != 0;
        return new(slot, id, count, Has(0) ? r.ReadByte() : null,
            Has(1) ? r.ReadUInt32() : null, Has(1) ? r.ReadUInt32() : null,
            Has(2) ? r.ReadUInt32() : null, Has(2) ? r.ReadUInt32() : null,
            Has(3) ? Take(r, 4) : null, Has(4) ? r.ReadByte() : null, Has(4) ? r.ReadByte() : null,
            Has(5) ? r.ReadUInt32() : null, Has(5) ? r.ReadByte() : null);
    }

    private static void WriteItem(BinaryWriter w, Item item)
    {
        w.Write(item.Slot);
        w.Write(item.Id);
        w.Write(item.Count);
        w.Write((byte)((item.Level.HasValue ? 1 : 0) | (item.Durability.HasValue ? 2 : 0)
            | (item.Liquid.HasValue ? 4 : 0) | (item.Appearance != null ? 8 : 0)
            | (item.MaxUpgrades.HasValue ? 16 : 0) | (item.SocketId.HasValue ? 32 : 0)));
        if (item.Level is byte level) w.Write(level);
        if (item.Durability is uint durability) { w.Write(durability); w.Write(item.MaxDurability!.Value); }
        if (item.Liquid is uint liquid) { w.Write(liquid); w.Write(item.MaxLiquid!.Value); }
        if (item.Appearance != null) w.Write(item.Appearance);
        if (item.MaxUpgrades is byte max) { w.Write(max); w.Write(item.Upgrades!.Value); }
        if (item.SocketId is uint socketId) { w.Write(socketId); w.Write(item.SocketLevel!.Value); }
    }

    internal static void CheckBag(Bag bag)
    {
        Require(bag.MainPages <= 16 && bag.BackpackPages <= 16 && bag.Main.Length + bag.Extra.Length <= 248,
            "Inventory exceeds the game's page or record limits.");
        static void Slots(Item[] items, byte pages)
        {
            var occupied = new HashSet<byte>();
            foreach (var item in items)
                Require(item.Slot < pages * 8 && occupied.Add(item.Slot), "Duplicate or out-of-range inventory slot.");
        }
        Slots(bag.Main, bag.MainPages);
        Slots(bag.Extra, bag.BackpackPages);
        foreach (var index in bag.References)
            Require(index == null || index < bag.Main.Length + bag.Extra.Length, "Inventory reference outside saved records.");
    }

    // Full reads are strict. For the first login or a keep rule, use the entity length and
    // fixed offsets to avoid interpreting discarded local progress. Inside a variable-length
    // section we still have to walk record widths to locate a following section.
    internal static ServerCharacterWire Read(byte[] upload, Func<CharacterPart, bool>? keep = null)
    {
        bool Want(CharacterPart part) => keep == null || keep(part);
        using var r = new BinaryReader(new MemoryStream(upload, false));
        Require(r.ReadByte() == 0, "Expected a decompressed character.");
        var creator = r.ReadByte();
        var entitySize = r.ReadUInt32();
        Require(6L + entitySize + 4 <= upload.Length, "Invalid player_character length.");
        var end = 6L + entitySize;
        var result = new ServerCharacterWire();
        if (creator == 1 && entitySize == 38)
        {
            if (Want(CharacterPart.Appearance)) result.Appearance = Take(r, 38);
        }
        else
        {
            Require(creator == 0, "Invalid creator record.");
            Require(Take(r, 4).AsSpan().SequenceEqual("S2BH"u8) && r.ReadUInt32() == 2 &&
                r.ReadByte() == 9 && r.ReadByte() == 0, "Invalid player_character header.");
            result.Version = r.ReadInt32();
            if (result.Version is not (5 or 6))
                throw new NotSupportedException($"Unsupported player_character revision {result.Version}.");
            Require(entitySize >= 14 + 38, "Truncated player_character header.");
            if (Want(CharacterPart.Appearance)) result.Appearance = Take(r, 38);
            result.ReadProgress(r, upload, end, Want);
        }
        Require(r.BaseStream.Position <= end, "Truncated player_character.");
        if (!Want(CharacterPart.Knowledge) && !Want(CharacterPart.Quests)) return result;
        r.BaseStream.Position = end;
        var bytes = r.ReadUInt32();
        if (creator == 1 && bytes == 0 && r.BaseStream.Position == upload.Length) return result;
        var n = r.ReadUInt32();
        Require(bytes == n * 8L + 4 && upload.Length - r.BaseStream.Position == n * 8L,
            "Invalid player knowledge length.");
        var ids = new uint[n];
        for (var i = 0; i < ids.Length; i++) ids[i] = r.ReadUInt32();
        foreach (var id in ids) Require(result.Knowledge.TryAdd(id, r.ReadUInt32()), "Duplicate knowledge entry.");
        return result;
    }

    private void ReadProgress(BinaryReader r, byte[] upload, long end, Func<CharacterPart, bool> want)
    {
        var buffs = want(CharacterPart.Buffs);
        var skills = want(CharacterPart.Skills);
        var equipment = want(CharacterPart.Equipment);
        var inventory = want(CharacterPart.Inventory);
        const int attributesStart = 6 + 14 + 38;
        const int levelStart = attributesStart + 5 * sizeof(float);
        if (buffs)
        {
            r.BaseStream.Position = attributesStart;
            for (var i = 0; i < Attributes.Length; i++) Attributes[i] = r.ReadSingle();
        }
        if (want(CharacterPart.Level))
        {
            r.BaseStream.Position = levelStart;
            Level = r.ReadInt32();
            Xp = r.ReadUInt32();
        }
        if (!skills && !buffs && !equipment && !inventory) return;

        r.BaseStream.Position = levelStart + 8;
        var count = r.ReadUInt32();
        Require(count <= 256, "Too many skill nodes.");
        if (skills)
        {
            for (var i = 0; i < count; i++)
                Require(Skills.TryAdd(r.ReadUInt32(), r.ReadByte()), "Duplicate skill node.");
        }
        else r.BaseStream.Position += 5 * count;
        if (!buffs && !equipment && !inventory) return;
        var start = (int)r.BaseStream.Position;
        SkipBuffs(r);
        if (buffs) Buffs = upload[start..(int)r.BaseStream.Position];
        if (inventory || equipment)
        {
            var mask = r.ReadUInt32();
            Require(mask < 1 << 20, "Unknown inventory mask bits.");
            for (var i = 0; i < 16; i++)
            {
                if ((mask & (1 << i)) == 0) continue;
                var item = ReadItem(r);
                if (equipment) Equipment[i] = item;
            }
            if (inventory)
            {
                ReadInventory(r, mask, buffs);
                Require(r.BaseStream.Position == end, "player_character length mismatch.");
                return;
            }
        }
        if (buffs && Version == 6)
        {
            // Revision 6 stores hunger just before the flag and four material selections.
            var hunger = end - sizeof(long) - 1 - 4 * sizeof(uint);
            Require(r.BaseStream.Position <= hunger, "Truncated player_character hunger timer.");
            r.BaseStream.Position = hunger;
            Hunger = r.ReadInt64();
        }
    }

    private void ReadInventory(BinaryReader r, uint mask, bool buffs)
    {
        var refs = new ushort?[4];
        for (var i = 0; i < refs.Length; i++)
            if ((mask & (1 << (i + 16))) != 0) refs[i] = r.ReadUInt16();
        var pages = r.ReadByte();
        var main = new Item[r.ReadByte()];
        var backpack = r.ReadByte();
        var extra = new Item[r.ReadByte()];
        for (var i = 0; i < main.Length; i++) main[i] = ReadItem(r);
        for (var i = 0; i < extra.Length; i++) extra[i] = ReadItem(r);
        var first = r.ReadUInt16();
        var second = r.ReadUInt16();
        var selection = r.ReadByte();
        if (Version == 6)
        {
            if (buffs) Hunger = r.ReadInt64();
            else r.BaseStream.Position += sizeof(long);
        }
        Inventory = new(pages, main, backpack, extra, refs, first, second, selection, r.ReadByte(),
            [r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32()]);
        CheckBag(Inventory);
    }

    internal byte[] Write()
    {
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((ushort)0); // uncompressed, existing character
        w.Write(0); // patched with entity length
        w.Write("S2BH"u8);
        w.Write(2);
        w.Write((byte)9);
        w.Write((byte)0);
        w.Write(Version);
        w.Write(Appearance);
        foreach (var value in Attributes) w.Write(value);
        w.Write(Level);
        w.Write(Xp);
        w.Write(Skills.Count);
        foreach (var (key, value) in Skills) { w.Write(key); w.Write(value); }
        w.Write(Buffs);
        var bag = Inventory;
        var mask = 0;
        for (var i = 0; i < 16; i++) if (Equipment[i] != null) mask |= 1 << i;
        for (var i = 0; i < 4; i++) if (bag.References[i] != null) mask |= 1 << (i + 16);
        w.Write(mask);
        foreach (var item in Equipment) if (item != null) WriteItem(w, item);
        foreach (var index in bag.References) if (index.HasValue) w.Write(index.Value);
        w.Write(bag.MainPages);
        w.Write((byte)bag.Main.Length);
        w.Write(bag.BackpackPages);
        w.Write((byte)bag.Extra.Length);
        foreach (var item in bag.Main) WriteItem(w, item);
        foreach (var item in bag.Extra) WriteItem(w, item);
        w.Write(bag.FirstPage);
        w.Write(bag.SecondPage);
        w.Write(bag.Selected);
        if (Version == 6) w.Write(Hunger);
        w.Write(bag.Flag);
        foreach (var id in bag.Materials) w.Write(id);
        var end = stream.Position;
        stream.Position = 2;
        w.Write(checked((int)end - 6));
        stream.Position = end;
        w.Write(checked(Knowledge.Count * 8 + 4));
        w.Write(Knowledge.Count);
        foreach (var id in Knowledge.Keys) w.Write(id);
        foreach (var value in Knowledge.Values) w.Write(value);
        return stream.ToArray();
    }
}
