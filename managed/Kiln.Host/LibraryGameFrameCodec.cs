// SPDX-License-Identifier: MIT
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Matches <c>KilnCallFrame</c> (native/core/abi/services/kiln_hooks.h, 144 bytes on x64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct KilnNativeCallFrame
{
    public fixed ulong Gpr[4];       // +0x00 rcx, rdx, r8, r9
    public fixed byte Xmm[64];       // +0x20 xmm0..xmm3 (16 bytes each)
    public ulong* Stack;             // +0x60 5th+ arguments
    public ulong Rax;                // +0x68 integer / bool return
    public fixed byte Xmm0R[16];     // +0x70 float / double return
    public ulong Slot;               // +0x80 handle of running link
    public ulong Reserved;           // +0x88 opaque
}

/// <summary>Matches <c>KilnGameFuncCall</c> (native/core/abi/services/kiln_gate_functions.h, 48 bytes on x64).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct KilnNativeGameFuncCall
{
    public uint Size;
    public uint Flags;
    public uint FuncId;
    public uint Pad;
    public KilnNativeCallFrame* Frame;
    public nuint Caller;
    public ulong Handle;
    public void* Reserved;
}

internal enum NativeScalarKind : byte
{
    None = 0,
    S8 = 1,
    U8 = 2,
    S16 = 3,
    U16 = 4,
    S32 = 5,
    U32 = 6,
    S64 = 7,
    U64 = 8,
    F32 = 9,
    F64 = 10,
    Bool = 11,
}

/// <summary>
/// Compiled Win64 <see cref="KilnNativeCallFrame"/> &lt;-&gt; <c>(TRequest, TReply)</c> codec covering
/// the full validated by-value scalar/tuple signature set of <c>LibraryGameAdapter.Attach</c>
/// (1..7 scalar args + 1 scalar return; no pointers, structs, sret, nullable, optional, strings, or bytes).
/// </summary>
internal sealed unsafe class LibraryGameFrameCodec<TRequest, TReply>
{
    internal const int MaxArgs = 7;

    private static readonly Type[] ValueTupleTypes =
    [
        typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>), typeof(ValueTuple<,,,,>),
        typeof(ValueTuple<,,,,,>), typeof(ValueTuple<,,,,,,>),
    ];

    private delegate TRequest TupleUnpacker(ulong s0, ulong s1, ulong s2, ulong s3, ulong s4, ulong s5, ulong s6);
    private delegate void TuplePacker(TRequest value, out ulong s0, out ulong s1, out ulong s2, out ulong s3,
        out ulong s4, out ulong s5, out ulong s6);

    private readonly NativeScalarKind[] _argKinds;
    private readonly NativeScalarKind _retKind;
    private readonly TupleUnpacker? _unpackTuple;
    private readonly TuplePacker? _packTuple;

    private LibraryGameFrameCodec(NativeScalarKind[] argKinds, NativeScalarKind retKind,
        TupleUnpacker? unpackTuple, TuplePacker? packTuple)
    {
        _argKinds = argKinds;
        _retKind = retKind;
        _unpackTuple = unpackTuple;
        _packTuple = packTuple;
    }

    internal int ArgCount => _argKinds.Length;
    internal int StackArgCount => _argKinds.Length > 4 ? _argKinds.Length - 4 : 0;

    internal static LibraryGameFrameCodec<TRequest, TReply>? TryCreate(JsonElement definition)
    {
        if (!definition.TryGetProperty("input", out var inputEl) ||
            !definition.TryGetProperty("output", out var outputEl))
            return null;

        if (!TryParseSingleScalar(outputEl, out var retKind, out var expectedRet))
            return null;
        if (typeof(TReply) != expectedRet)
            return null;

        if (!TryParseInputShape(inputEl, out var argKinds, out var expectedReq))
            return null;
        if (typeof(TRequest) != expectedReq)
            return null;

        if (argKinds.Length == 1)
            return new LibraryGameFrameCodec<TRequest, TReply>(argKinds, retKind, null, null);

        var (unpack, pack) = CompileTupleAccessors(expectedReq, argKinds);
        return new LibraryGameFrameCodec<TRequest, TReply>(argKinds, retKind, unpack, pack);
    }

    internal bool TryReadRequest(KilnNativeCallFrame* frame, out TRequest request)
    {
        request = default!;
        if (frame == null) return false;
        if (StackArgCount > 0 && frame->Stack == null) return false;

        ulong s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, s6 = 0;
        for (var i = 0; i < _argKinds.Length; i++)
        {
            var raw = ReadArgSlot(frame, i, _argKinds[i]);
            if (!IsSlotFinite(_argKinds[i], raw)) return false;
            switch (i)
            {
                case 0: s0 = raw; break;
                case 1: s1 = raw; break;
                case 2: s2 = raw; break;
                case 3: s3 = raw; break;
                case 4: s4 = raw; break;
                case 5: s5 = raw; break;
                case 6: s6 = raw; break;
            }
        }

        request = _argKinds.Length == 1
            ? DecodeSingle<TRequest>(_argKinds[0], s0)
            : _unpackTuple!(s0, s1, s2, s3, s4, s5, s6);
        return true;
    }

    internal bool TryWriteRequest(KilnNativeCallFrame* frame, TRequest request)
    {
        if (frame == null) return false;
        if (StackArgCount > 0 && frame->Stack == null) return false;

        ulong s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, s6 = 0;
        if (_argKinds.Length == 1)
            s0 = EncodeSingle(_argKinds[0], request);
        else
            _packTuple!(request, out s0, out s1, out s2, out s3, out s4, out s5, out s6);

        for (var i = 0; i < _argKinds.Length; i++)
        {
            var raw = i switch { 0 => s0, 1 => s1, 2 => s2, 3 => s3, 4 => s4, 5 => s5, _ => s6 };
            if (!IsSlotFinite(_argKinds[i], raw)) return false;
        }
        for (var i = 0; i < _argKinds.Length; i++)
        {
            var raw = i switch { 0 => s0, 1 => s1, 2 => s2, 3 => s3, 4 => s4, 5 => s5, _ => s6 };
            WriteArgSlot(frame, i, _argKinds[i], raw);
        }
        return true;
    }

    internal void SnapshotArgSlots(KilnNativeCallFrame* frame, ulong* savedSlots)
    {
        for (var i = 0; i < _argKinds.Length; i++)
            savedSlots[i] = ReadArgSlot(frame, i, _argKinds[i]);
    }

    internal bool ArgSlotsChanged(KilnNativeCallFrame* frame, ulong* savedSlots)
    {
        for (var i = 0; i < _argKinds.Length; i++)
        {
            if (ReadArgSlot(frame, i, _argKinds[i]) != savedSlots[i])
                return true;
        }
        return false;
    }

    internal bool TryReadReturn(KilnNativeCallFrame* frame, out TReply reply)
    {
        reply = default!;
        if (frame == null) return false;
        var raw = ReadReturnSlot(frame, _retKind);
        if (!IsSlotFinite(_retKind, raw)) return false;
        reply = DecodeSingle<TReply>(_retKind, raw);
        return true;
    }

    internal bool TryWriteReturn(KilnNativeCallFrame* frame, TReply reply)
    {
        if (frame == null) return false;
        var raw = EncodeSingle(_retKind, reply);
        if (!IsSlotFinite(_retKind, raw)) return false;
        WriteReturnSlot(frame, _retKind, raw);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadArgSlot(KilnNativeCallFrame* frame, int pos, NativeScalarKind kind)
    {
        if (pos < 4)
        {
            return kind switch
            {
                NativeScalarKind.F32 => *(uint*)(frame->Xmm + pos * 16),
                NativeScalarKind.F64 => *(ulong*)(frame->Xmm + pos * 16),
                _ => frame->Gpr[pos],
            };
        }
        var raw = frame->Stack[pos - 4];
        return kind == NativeScalarKind.F32 ? (uint)raw : raw;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteArgSlot(KilnNativeCallFrame* frame, int pos, NativeScalarKind kind, ulong raw)
    {
        if (pos < 4)
        {
            if (kind is NativeScalarKind.F32 or NativeScalarKind.F64)
            {
                var p = frame->Xmm + pos * 16;
                *(ulong*)p = kind == NativeScalarKind.F32 ? (uint)raw : raw;
                *(ulong*)(p + 8) = 0;
            }
            else
            {
                frame->Gpr[pos] = raw;
            }
            return;
        }
        frame->Stack[pos - 4] = kind == NativeScalarKind.F32 ? (uint)raw : raw;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadReturnSlot(KilnNativeCallFrame* frame, NativeScalarKind kind) => kind switch
    {
        NativeScalarKind.F32 => *(uint*)frame->Xmm0R,
        NativeScalarKind.F64 => *(ulong*)frame->Xmm0R,
        _ => frame->Rax,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteReturnSlot(KilnNativeCallFrame* frame, NativeScalarKind kind, ulong raw)
    {
        if (kind is NativeScalarKind.F32 or NativeScalarKind.F64)
        {
            *(ulong*)frame->Xmm0R = kind == NativeScalarKind.F32 ? (uint)raw : raw;
            *(ulong*)(frame->Xmm0R + 8) = 0;
        }
        else
        {
            frame->Rax = raw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSlotFinite(NativeScalarKind kind, ulong raw) => kind switch
    {
        NativeScalarKind.F32 => float.IsFinite(BitConverter.UInt32BitsToSingle(unchecked((uint)raw))),
        NativeScalarKind.F64 => double.IsFinite(BitConverter.UInt64BitsToDouble(raw)),
        _ => true,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T DecodeSingle<T>(NativeScalarKind kind, ulong raw)
    {
        switch (kind)
        {
            case NativeScalarKind.S8: { var v = unchecked((sbyte)raw); return Unsafe.As<sbyte, T>(ref v); }
            case NativeScalarKind.U8: { var v = unchecked((byte)raw); return Unsafe.As<byte, T>(ref v); }
            case NativeScalarKind.S16: { var v = unchecked((short)raw); return Unsafe.As<short, T>(ref v); }
            case NativeScalarKind.U16: { var v = unchecked((ushort)raw); return Unsafe.As<ushort, T>(ref v); }
            case NativeScalarKind.S32: { var v = unchecked((int)raw); return Unsafe.As<int, T>(ref v); }
            case NativeScalarKind.U32: { var v = unchecked((uint)raw); return Unsafe.As<uint, T>(ref v); }
            case NativeScalarKind.S64: { var v = unchecked((long)raw); return Unsafe.As<long, T>(ref v); }
            case NativeScalarKind.U64: { var v = raw; return Unsafe.As<ulong, T>(ref v); }
            case NativeScalarKind.Bool: { var v = unchecked((byte)raw) != 0; return Unsafe.As<bool, T>(ref v); }
            case NativeScalarKind.F32: { var v = BitConverter.UInt32BitsToSingle(unchecked((uint)raw)); return Unsafe.As<float, T>(ref v); }
            case NativeScalarKind.F64: { var v = BitConverter.UInt64BitsToDouble(raw); return Unsafe.As<double, T>(ref v); }
            default: throw new NotSupportedException($"Unsupported scalar kind {kind}.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong EncodeSingle<T>(NativeScalarKind kind, T value) => kind switch
    {
        NativeScalarKind.S8 => unchecked((ulong)(long)Unsafe.As<T, sbyte>(ref value)),
        NativeScalarKind.U8 => Unsafe.As<T, byte>(ref value),
        NativeScalarKind.S16 => unchecked((ulong)(long)Unsafe.As<T, short>(ref value)),
        NativeScalarKind.U16 => Unsafe.As<T, ushort>(ref value),
        NativeScalarKind.S32 => unchecked((ulong)(long)Unsafe.As<T, int>(ref value)),
        NativeScalarKind.U32 => Unsafe.As<T, uint>(ref value),
        NativeScalarKind.S64 => unchecked((ulong)Unsafe.As<T, long>(ref value)),
        NativeScalarKind.U64 => Unsafe.As<T, ulong>(ref value),
        NativeScalarKind.Bool => Unsafe.As<T, bool>(ref value) ? 1UL : 0UL,
        NativeScalarKind.F32 => BitConverter.SingleToUInt32Bits(Unsafe.As<T, float>(ref value)),
        NativeScalarKind.F64 => BitConverter.DoubleToUInt64Bits(Unsafe.As<T, double>(ref value)),
        _ => throw new NotSupportedException($"Unsupported scalar kind {kind}."),
    };

    private static bool TryParseInputShape(JsonElement shape, out NativeScalarKind[] kinds, out Type expectedType)
    {
        kinds = [];
        expectedType = typeof(void);
        if (shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("fields", out var fieldsEl))
        {
            if (fieldsEl.ValueKind != JsonValueKind.Array) return false;
            var count = fieldsEl.GetArrayLength();
            if (count is < 2 or > MaxArgs) return false;
            var arr = new NativeScalarKind[count];
            var types = new Type[count];
            var i = 0;
            foreach (var field in fieldsEl.EnumerateArray())
            {
                if (!TryParseSingleScalar(field, out arr[i], out types[i])) return false;
                i++;
            }
            kinds = arr;
            expectedType = ValueTupleTypes[count - 2].MakeGenericType(types);
            return true;
        }
        if (!TryParseSingleScalar(shape, out var singleKind, out var singleType)) return false;
        kinds = [singleKind];
        expectedType = singleType;
        return true;
    }

    private static bool TryParseSingleScalar(JsonElement shape, out NativeScalarKind kind, out Type clrType)
    {
        kind = NativeScalarKind.None;
        clrType = typeof(void);
        if (shape.ValueKind == JsonValueKind.Object)
        {
            if (shape.TryGetProperty("fields", out _)) return false;
            if (shape.TryGetProperty("nullable", out var nul) && nul.ValueKind == JsonValueKind.True) return false;
            if (shape.TryGetProperty("optional", out var opt) && opt.ValueKind == JsonValueKind.True) return false;
            if (!shape.TryGetProperty("type", out var t) || t.ValueKind != JsonValueKind.String) return false;
            return MapAtom(t.GetString(), out kind, out clrType);
        }
        if (shape.ValueKind == JsonValueKind.String)
            return MapAtom(shape.GetString(), out kind, out clrType);
        return false;
    }

    private static bool MapAtom(string? atom, out NativeScalarKind kind, out Type clrType)
    {
        switch (atom)
        {
            case "i8": kind = NativeScalarKind.S8; clrType = typeof(sbyte); return true;
            case "u8": kind = NativeScalarKind.U8; clrType = typeof(byte); return true;
            case "i16": kind = NativeScalarKind.S16; clrType = typeof(short); return true;
            case "u16": kind = NativeScalarKind.U16; clrType = typeof(ushort); return true;
            case "i32":
            case "enum": kind = NativeScalarKind.S32; clrType = typeof(int); return true;
            case "u32": kind = NativeScalarKind.U32; clrType = typeof(uint); return true;
            case "i64": kind = NativeScalarKind.S64; clrType = typeof(long); return true;
            case "u64": kind = NativeScalarKind.U64; clrType = typeof(ulong); return true;
            case "f32": kind = NativeScalarKind.F32; clrType = typeof(float); return true;
            case "f64": kind = NativeScalarKind.F64; clrType = typeof(double); return true;
            case "bool": kind = NativeScalarKind.Bool; clrType = typeof(bool); return true;
            default: kind = NativeScalarKind.None; clrType = typeof(void); return false;
        }
    }

    private static (TupleUnpacker Unpack, TuplePacker Pack) CompileTupleAccessors(Type tupleType, NativeScalarKind[] kinds)
    {
        var inParams = new ParameterExpression[MaxArgs];
        for (var i = 0; i < MaxArgs; i++) inParams[i] = Expression.Parameter(typeof(ulong), "s" + i);

        var ctorArgs = new Expression[kinds.Length];
        var ctorTypes = new Type[kinds.Length];
        for (var i = 0; i < kinds.Length; i++)
        {
            ctorArgs[i] = BuildDecodeFromSlot(inParams[i], kinds[i]);
            ctorTypes[i] = ctorArgs[i].Type;
        }
        var unpack = Expression.Lambda<TupleUnpacker>(Expression.New(tupleType.GetConstructor(ctorTypes)!, ctorArgs), inParams).Compile();

        var valParam = Expression.Parameter(tupleType, "value");
        var outParams = new ParameterExpression[MaxArgs];
        for (var i = 0; i < MaxArgs; i++) outParams[i] = Expression.Parameter(typeof(ulong).MakeByRefType(), "s" + i);

        var assigns = new Expression[MaxArgs];
        for (var i = 0; i < MaxArgs; i++)
        {
            assigns[i] = i < kinds.Length
                ? Expression.Assign(outParams[i], BuildEncodeToSlot(Expression.Field(valParam, "Item" + (i + 1)), kinds[i]))
                : Expression.Assign(outParams[i], Expression.Constant(0UL));
        }
        var packParams = new ParameterExpression[MaxArgs + 1];
        packParams[0] = valParam;
        Array.Copy(outParams, 0, packParams, 1, MaxArgs);
        var pack = Expression.Lambda<TuplePacker>(Expression.Block(assigns), packParams).Compile();

        return (unpack, pack);
    }

    private static Expression BuildDecodeFromSlot(Expression slot, NativeScalarKind kind) => kind switch
    {
        NativeScalarKind.S8 => Expression.Convert(slot, typeof(sbyte)),
        NativeScalarKind.U8 => Expression.Convert(slot, typeof(byte)),
        NativeScalarKind.S16 => Expression.Convert(slot, typeof(short)),
        NativeScalarKind.U16 => Expression.Convert(slot, typeof(ushort)),
        NativeScalarKind.S32 => Expression.Convert(slot, typeof(int)),
        NativeScalarKind.U32 => Expression.Convert(slot, typeof(uint)),
        NativeScalarKind.S64 => Expression.Convert(slot, typeof(long)),
        NativeScalarKind.U64 => slot,
        NativeScalarKind.Bool => Expression.NotEqual(Expression.Convert(slot, typeof(byte)), Expression.Constant((byte)0)),
        NativeScalarKind.F32 => Expression.Call(typeof(BitConverter), nameof(BitConverter.UInt32BitsToSingle), null, Expression.Convert(slot, typeof(uint))),
        NativeScalarKind.F64 => Expression.Call(typeof(BitConverter), nameof(BitConverter.UInt64BitsToDouble), null, slot),
        _ => throw new NotSupportedException($"Unsupported kind {kind}."),
    };

    private static Expression BuildEncodeToSlot(Expression value, NativeScalarKind kind) => kind switch
    {
        NativeScalarKind.S8 or NativeScalarKind.S16 or NativeScalarKind.S32 or NativeScalarKind.S64 =>
            Expression.Convert(Expression.Convert(value, typeof(long)), typeof(ulong)),
        NativeScalarKind.U8 or NativeScalarKind.U16 or NativeScalarKind.U32 =>
            Expression.Convert(value, typeof(ulong)),
        NativeScalarKind.U64 => value,
        NativeScalarKind.Bool => Expression.Condition(value, Expression.Constant(1UL), Expression.Constant(0UL)),
        NativeScalarKind.F32 => Expression.Convert(Expression.Call(typeof(BitConverter), nameof(BitConverter.SingleToUInt32Bits), null, value), typeof(ulong)),
        NativeScalarKind.F64 => Expression.Call(typeof(BitConverter), nameof(BitConverter.DoubleToUInt64Bits), null, value),
        _ => throw new NotSupportedException($"Unsupported kind {kind}."),
    };
}
