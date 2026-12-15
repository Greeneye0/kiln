// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

// Private injection point matching registry/library_numbers.h. The embedding host owns the
// staged registry and the table's code until it disposes this source. No author service lookup.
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
    private readonly List<Watch> _leases = [];
    private bool _closed;

    private NativeLibraryNumbers(Table table) => _table = table;

    internal static NativeLibraryNumbers? Open(nint address)
    {
        if (address == 0 || *(uint*)address < sizeof(Table)) return null;
        var table = *(Table*)address;
        return table.Revision == 1 && table.RowSize == sizeof(Row) && table.Reserved == 0 && table.Context != 0
            && table.Attach != null && table.Read != null && table.Current != null && table.Close != null
                ? new(table) : null;
    }

    public ILibraryNumberWatch? Attach(LibraryNumber field, string declaredDigest)
    {
        if (declaredDigest.Length != 64) return null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new[] { field.Registry, field.Entry, field.Field,
            field.Contributor ?? "", field.Key ?? "", declaredDigest });
        lock (_leases)
        {
            if (_closed) return null;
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
            lock (_gate) return Handle != 0 && revision != 0 && source._table.Current(Handle, revision) == 1;
        }

        public AppliedNumber? Read()
        {
            Row row = default;
            lock (_gate)
                if (Handle == 0 || source._table.Read(Handle, &row) != 1) return null;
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
