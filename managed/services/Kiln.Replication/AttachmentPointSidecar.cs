// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

// The stamps below are from the authoritative server, while the sidecar
// envelope's create tick is the observer's replication-generation identity.
// Receiving these bytes is read-only. They do not prove either endpoint is
// available in client prediction or can be used for client presentation.
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct AttachmentPointWire
{
    public ulong World, Handle, Revision;
    public uint Child, ChildGeneration, Parent, ParentGeneration;
    public ulong ParentPlayerSession;
    public byte Slot;
    public float X, Y, Z, Qx, Qy, Qz, Qw;
}

internal static class AttachmentPointSidecar
{
    // Reserved while the native tracker cannot correlate a peer create with an authoritative server incarnation.
    internal const string Name = "kiln:attachment-point";
    internal const int Version = 1;

    private static (ulong World, uint Generation) ChildIncarnation(byte[] bytes)
    {
        var point = MemoryMarshal.Read<AttachmentPointWire>(bytes);
        return (point.World, point.ChildGeneration);
    }

    internal static ReplicatedExtension<AttachmentPointWire> Register(string name) =>
        Sidecars.Register<AttachmentPointWire>(name, Version, ChildIncarnation);
}
