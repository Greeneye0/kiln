// SPDX-License-Identifier: MIT
// Private bridge to the appended kiln.characters v1 rows. The game owns all buffers across this boundary.
// No player object, mod callback, or reference into an upload is retained by native code.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln;

internal static unsafe class ServerCharacterNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Exchange
    {
        internal uint Size, Handle;
        internal ulong Account;
        internal fixed byte Id[16];
        internal NativeStr Name;
        internal byte* Body;
        internal nuint Length;
        internal byte* Replacement;
        internal nuint Capacity;
        internal uint Operation, Final, OverrideSpawn, Scene;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Table
    {
        internal ServiceHeader Header;
        internal nint Status, ByHandle, BySlot, Simulate;
        internal delegate* unmanaged[Cdecl]<NativeStr*, uint*, int> Availability;
        internal delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<Exchange*, nuint>, int> Enable;
    }

    private sealed record Handlers(Func<uint, CharacterKey, string, byte[], byte[]?> Swap,
        Action<uint, CharacterKey, byte[], bool> Save);

    private static Handlers? _handlers;
    private static readonly object Startup = new();

    private static Table* Transport => Services.Get<Table>("kiln.characters", 1);

    private static string? Inspect(Table* table, out bool enabled)
    {
        enabled = false;
        if (table == null || table->Availability == null || table->Enable == null)
            return "kiln.characters has no server character transport. Install the matching server runtime.";
        NativeStr message = default;
        uint active = 0;
        if (table->Availability(&message, &active) != 0)
            return message.Len == 0 ? "The server character transport is unavailable." : message.ToString();
        enabled = active != 0;
        return null;
    }

    /// <summary>Null when the dedicated runtime can install the complete transport, or it is already installed.</summary>
    internal static string? UnavailableReason => Inspect(Transport, out _);

    /// <summary>Only true after every transport hook and both managed callbacks have been installed.</summary>
    internal static bool Enabled => Inspect(Transport, out var enabled) is null && enabled;

    /// <summary>Called once at dedicated startup. A null swap result refuses that upload. Save receives the real
    /// server snapshot, including the final-save flag. Both callbacks get independent, uncompressed upload bodies.</summary>
    internal static string? Enable(Func<uint, CharacterKey, string, byte[], byte[]?> swap,
        Action<uint, CharacterKey, byte[], bool> save)
    {
        ArgumentNullException.ThrowIfNull(swap);
        ArgumentNullException.ThrowIfNull(save);
        lock (Startup)
        {
            var table = Transport;
            if (Inspect(table, out var enabled) is { } reason) return reason;
            if (enabled) return _handlers is { } h && h.Swap == swap && h.Save == save
                ? null : "A server character transport is already registered.";
            Volatile.Write(ref _handlers, new Handlers(swap, save));
            if (table->Enable(&Dispatch) == 0) return null;
            Volatile.Write(ref _handlers, null);
            return Inspect(table, out _) ?? "Could not install the server character transport.";
        }
    }

    [ThreadStatic] private static Exchange* _joining;

    /// <summary>Choose the default start (zero) or a resolved spawn scene during this character's creation.
    /// No call leaves the world's known_users choice intact. The choice is discarded if swap rejects the upload.</summary>
    internal static string? SetSpawn(uint handle, uint scene)
    {
        var joining = _joining;
        if (joining == null || joining->Handle != handle) return "Spawn can only be selected during this character's upload.";
        joining->Scene = scene;
        joining->OverrideSpawn = 1;
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static nuint Dispatch(Exchange* call)
    {
        try
        {
            if (call == null || call->Size < sizeof(Exchange) || call->Handle == 0 ||
                Volatile.Read(ref _handlers) is not { } handlers)
                return 0;
            var key = new CharacterKey(call->Account, new Guid(new ReadOnlySpan<byte>(call->Id, 16)));
            if (key.Id == Guid.Empty || key.Account == 0) return 0;
            if (call->Operation == 3)
            {
                if (call->Length != 0 || call->Replacement != null) return 0;
                var scene = ServerCharacters.PlanSpawn(call->Handle, key, call->Name.ToString());
                call->OverrideSpawn = scene.HasValue ? 1u : 0u;
                call->Scene = scene.GetValueOrDefault();
                return 1;
            }
            if (call->Body == null || call->Length == 0 || call->Length > int.MaxValue) return 0;
            var data = new ReadOnlySpan<byte>(call->Body, (int)call->Length).ToArray();
            if (call->Operation == 1)
            {
                if (call->Replacement == null) return 0;
                var previous = _joining;
                _joining = call;
                byte[]? result;
                try { result = handlers.Swap(call->Handle, key, call->Name.ToString(), data); }
                finally { _joining = previous; }
                if (result is not { Length: > 0 } || (nuint)result.Length > call->Capacity) return 0;
                result.AsSpan().CopyTo(new Span<byte>(call->Replacement, result.Length));
                return (nuint)result.Length;
            }
            if (call->Operation != 2) return 0;
            handlers.Save(call->Handle, key, data, call->Final != 0);
            return 1;
        }
        catch (Exception error)
        {
            // Exceptions must never cross the unmanaged boundary, even while the logger is shutting down.
            try { SavesRuntime.Log(LogLevel.Error, $"Server character exchange failed: {error.Message}"); }
            catch (Exception) { }
            return 0;
        }
    }
}
