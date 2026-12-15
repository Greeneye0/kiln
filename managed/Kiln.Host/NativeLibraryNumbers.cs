// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

// Private reader matching registry/library_numbers.h. The content DLL and its
// release thunk live for the process. Every data read requires live publication.
internal sealed unsafe class NativeLibraryNumbers : ILibraryNumberSource, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        internal uint Size, Revision, RowSize, Reserved;
        internal nint Context;
        internal delegate* unmanaged[Cdecl]<nint, byte*, uint, nint> Attach;
        internal delegate* unmanaged[Cdecl]<nint, Row*, int> Read;
        internal delegate* unmanaged[Cdecl]<nint, ulong, int> Current;
        internal delegate* unmanaged[Cdecl]<nint, void> Close;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Row
    {
        internal ulong Revision, Contributor;
        internal long Value, Minimum, Maximum, Fallback;
        internal uint Ops, Applies, Flags, Length;
        internal fixed byte Version[32];
    }

    private readonly Table _table;
    private readonly KilnApi* _api;
    private readonly nint _address;
    private volatile bool _withdrawn;
    private readonly List<Watch> _leases = [];
    private bool _closed;

    private NativeLibraryNumbers(Table table, KilnApi* api, nint address)
    {
        _table = table;
        _api = api;
        _address = address;
    }

    private static nint Lookup(KilnApi* api)
    {
        ReadOnlySpan<byte> name = "kiln.internal.registry.numbers"u8;
        fixed (byte* p = name)
            return (nint)api->Service(new KilnStr { Ptr = p, Len = (nuint)name.Length }, 1);
    }

    private bool Published
    {
        get
        {
            if (_api == null) return true;
            if (_withdrawn) return false;
            if (Lookup(_api) != _address) _withdrawn = true;
            return !_withdrawn;
        }
    }

    internal static NativeLibraryNumbers? FromHost(KilnApi* api, in KilnBuildInfo build)
    {
        if (api == null || api->Size < sizeof(KilnApi) || api->AbiVersion != KilnAbi.Version ||
            api->Service == null || build.Size < sizeof(KilnBuildInfo) || build.Verified != 1 ||
            build.HooksEnabled != 1 || api->Side == null || api->Side() != build.Side ||
            build.Side is not (KilnAbi.SideServer or KilnAbi.SideClient)) return null;
        return Open(Lookup(api), api);
    }

    internal static NativeLibraryNumbers? Open(nint address) => Open(address, null);

    private static NativeLibraryNumbers? Open(nint address, KilnApi* api)
    {
        if (address == 0 || *(uint*)address < sizeof(Table)) return null;
        var table = *(Table*)address;
        return table.Revision == 1 && table.RowSize == sizeof(Row) && table.Reserved == 0 && table.Context != 0
            && table.Attach != null && table.Read != null && table.Current != null && table.Close != null
                ? new(table, api, address) : null;
    }

    public ILibraryNumberWatch? Attach(LibraryNumber field, string declaredDigest)
    {
        if (declaredDigest.Length != 64) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { field.Registry, field.Entry, field.Field,
            field.Contributor ?? "", field.Key ?? "", declaredDigest });
        lock (_leases)
        {
            if (_closed || !Published) return null;
            var watch = new Watch(this);
            fixed (byte* data = bytes)
            {
                var handle = _table.Attach(_table.Context, data, (uint)bytes.Length);
                if (handle == 0) return null;
                watch.Handle = handle;
            }
            _leases.Add(watch);
            return watch;
        }
    }

    public void Dispose()
    {
        lock (_leases)
        {
            _closed = true;
            foreach (var lease in _leases) lease.Close();
            _leases.Clear();
        }
    }

    private sealed class Watch(NativeLibraryNumbers source) : ILibraryNumberWatch
    {
        // Admission may race host shutdown. Serialize release only against this lease's
        // native calls. No global registry or source lock on the current-revision path.
        private readonly object _gate = new();
        internal nint Handle;

        internal void Close()
        {
            lock (_gate)
            {
                source._table.Close(Handle);
                Handle = 0;
            }
        }

        public bool Current(ulong revision)
        {
            lock (_gate) return Handle != 0 && revision != 0 && source.Published && source._table.Current(Handle, revision) == 1;
        }

        public AppliedNumber? Read()
        {
            Row row = default;
            lock (_gate)
                if (Handle == 0 || !source.Published || source._table.Read(Handle, &row) != 1) return null;
            if (row.Revision == 0 || row.Length is 0 or > 32 || row.Flags is 2 or > 3 ||
                (row.Flags == 0) != (row.Contributor == 0) ||
                row.Minimum < int.MinValue || row.Maximum > int.MaxValue || row.Minimum > row.Maximum ||
                row.Value < row.Minimum || row.Value > row.Maximum || row.Fallback < row.Minimum || row.Fallback > row.Maximum)
                return null;
            var ops = row.Ops switch { 2 => "set", 3 => "number", _ => null };
            var applies = row.Applies switch { 1 => "now", 2 => "worldLoad", 3 => "restart", _ => null };
            var text = Encoding.UTF8.GetString(row.Version, (int)row.Length);
            if (ops is null || applies is null || !SemVersion.TryParse(text, out var version) || version.ToString() != text)
                return null;
            return new(row.Revision, (int)row.Value, version, (int)row.Minimum, (int)row.Maximum, (int)row.Fallback,
                ops, applies, row.Contributor, (row.Flags & 1) != 0, (row.Flags & 2) != 0);
        }
    }
}
