// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Kiln;

internal sealed class LibraryGameContractInfo
{
    private static readonly HashSet<string> ValidModes = new(StringComparer.Ordinal)
    {
        "after", "before", "call", "cancel", "edit", "observe", "override",
    };

    public string Id { get; }
    public LibraryRole Role { get; }
    public bool IsQuery { get; }
    public bool HasCallMode { get; }
    public JsonElement InputShape { get; }
    public JsonElement OutputShape { get; }

    private LibraryGameContractInfo(
        string id,
        LibraryRole role,
        bool isQuery,
        bool hasCallMode,
        JsonElement inputShape,
        JsonElement outputShape)
    {
        Id = id;
        Role = role;
        IsQuery = isQuery;
        HasCallMode = hasCallMode;
        InputShape = inputShape;
        OutputShape = outputShape;
    }

    public static LibraryGameContractInfo Parse(string id, string contract, ModContext owner, string api)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException($"{api}: game function key id is required.", nameof(id));
        if (string.IsNullOrWhiteSpace(contract))
            throw new ArgumentException($"{api}: game function contract JSON is required.", nameof(contract));

        var ownerPrefix = owner.Info.Id + ":";
        if (!id.StartsWith(ownerPrefix, StringComparison.Ordinal) || id.Length <= ownerPrefix.Length)
            throw new ArgumentException($"{api}: '{id}' is not owned by mod '{owner.Info.Id}'.", nameof(id));

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(contract, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"{api}: malformed contract JSON for '{id}': {ex.Message}", nameof(contract), ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"{api}: contract JSON for '{id}' must be a JSON object.", nameof(contract));

            if (GetRequiredString(root, "kind", api, id) != LibraryGameHooks.Kind)
                throw new ArgumentException($"{api}: contract for '{id}' must have kind '{LibraryGameHooks.Kind}'.", nameof(contract));

            if (GetRequiredString(root, "id", api, id) != id)
                throw new ArgumentException($"{api}: contract id does not match key '{id}'.", nameof(contract));

            if (GetRequiredString(root, "scope", api, id) != "world")
                throw new ArgumentException($"{api}: contract for '{id}' must have scope 'world'.", nameof(contract));

            var effect = GetRequiredString(root, "effect", api, id);
            if (effect is not ("query" or "mutation"))
                throw new ArgumentException($"{api}: contract for '{id}' has unsupported effect '{effect}'.", nameof(contract));

            var roleText = GetRequiredString(root, "role", api, id);
            LibraryRole role;
            string expectedThread;
            if (roleText == "authority")
            {
                role = LibraryRole.Authority;
                expectedThread = "serverTick";
                if (owner.Info.Side == ModSide.Client)
                    throw new ArgumentException($"{api}: authority game function '{id}' cannot be declared by client-only mod '{owner.Info.Id}'.", nameof(contract));
            }
            else if (roleText == "client")
            {
                role = LibraryRole.Client;
                expectedThread = "clientTick";
                if (owner.Info.Side == ModSide.Server)
                    throw new ArgumentException($"{api}: client game function '{id}' cannot be declared by server-only mod '{owner.Info.Id}'.", nameof(contract));
            }
            else
            {
                throw new ArgumentException($"{api}: contract for '{id}' has unsupported role '{roleText}'.", nameof(contract));
            }

            var threadText = GetRequiredString(root, "thread", api, id);
            if (threadText != expectedThread)
                throw new ArgumentException($"{api}: contract for '{id}' requires thread '{expectedThread}' for role '{roleText}'.", nameof(contract));

            if (!root.TryGetProperty("modes", out var modesEl) || modesEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"{api}: contract for '{id}' is missing a valid modes array.", nameof(contract));

            var count = modesEl.GetArrayLength();
            if (count is < 1 or > 7)
                throw new ArgumentException($"{api}: contract for '{id}' must declare 1 to 7 modes.", nameof(contract));

            string? prior = null;
            bool hasBefore = false, hasCall = false, hasCancel = false, hasEdit = false;
            foreach (var item in modesEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } mode || !ValidModes.Contains(mode))
                    throw new ArgumentException($"{api}: contract for '{id}' contains an unsupported mode.", nameof(contract));
                if (prior is not null && string.CompareOrdinal(prior, mode) >= 0)
                    throw new ArgumentException($"{api}: contract for '{id}' has duplicate or unsorted modes.", nameof(contract));
                prior = mode;
                switch (mode)
                {
                    case "before": hasBefore = true; break;
                    case "call": hasCall = true; break;
                    case "cancel": hasCancel = true; break;
                    case "edit": hasEdit = true; break;
                }
            }
            if ((hasCancel || hasEdit) && !hasBefore)
                throw new ArgumentException($"{api}: contract for '{id}' declares cancel/edit without before.", nameof(contract));

            if (!root.TryGetProperty("input", out var inputEl))
                throw new ArgumentException($"{api}: contract for '{id}' is missing input shape.", nameof(contract));
            if (!root.TryGetProperty("output", out var outputEl))
                throw new ArgumentException($"{api}: contract for '{id}' is missing output shape.", nameof(contract));

            return new LibraryGameContractInfo(
                id,
                role,
                effect == "query",
                hasCall,
                inputEl.Clone(),
                outputEl.Clone());
        }
    }

    private static string GetRequiredString(JsonElement root, string name, string api, string id)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
            throw new ArgumentException($"{api}: contract for '{id}' is missing required string '{name}'.");
        return text;
    }
}

/// <summary>
/// Portable CLR type validator for <see cref="LibraryGameBridge{TRequest, TReply}"/> and
/// <see cref="LibraryGameSigCodec{TRequest, TReply}"/>. Mirrors <c>Kiln.Host.LibraryProjection</c>
/// and <c>LibraryManifest</c> shape constraints so unsupported types, malformed shapes, null non-nullable
/// values, out-of-range bounds, invalid enums, invalid identifiers/UTF-8, and non-finite floats fail closed.
/// </summary>
internal static class LibraryGamePortableTypes
{
    private static readonly Type[] ValueTupleTypes =
    [
        typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>), typeof(ValueTuple<,,,,>),
        typeof(ValueTuple<,,,,,>), typeof(ValueTuple<,,,,,,>),
    ];

    public static Func<T, bool> ValidateAndCompile<T>(JsonElement shape, string roleLabel, string api)
    {
        var expected = ExpectedClrType(shape, api, roleLabel);
        if (typeof(T) != expected)
        {
            if (IsObviouslyNonPortable(typeof(T)))
                throw new NotSupportedException($"{api}: {roleLabel} type '{typeof(T).Name}' is not a portable library type.");
            throw new ArgumentException($"{api}: {roleLabel} CLR type '{typeof(T).Name}' does not match contract shape (expected '{expected.Name}').");
        }

        return CompileValidatorCore<T>(shape, expected, api, roleLabel) ?? (static _ => true);
    }

    public static Func<T, bool>? CompileConstraintValidator<T>(JsonElement shape, string roleLabel, string api) =>
        CompileValidatorCore<T>(shape, typeof(T), api, roleLabel);

    internal static bool IsObviouslyNonPortable(Type t)
    {
        if (t.IsPointer || t.IsByRef || t.IsByRefLike || t == typeof(nint) || t == typeof(nuint) || t == typeof(object) || t.IsEnum)
            return true;
        if (typeof(Delegate).IsAssignableFrom(t))
            return true;
        return false;
    }

    private static Type ExpectedClrType(JsonElement shape, string api, string roleLabel)
    {
        if (shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("fields", out var fieldsEl))
        {
            if (fieldsEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"{api}: {roleLabel} record shape has invalid fields.");
            var count = fieldsEl.GetArrayLength();
            if (count is < 2 or > 7)
                throw new NotSupportedException($"{api}: {roleLabel} record shape must have 2 to 7 fields.");
            var types = new Type[count];
            var i = 0;
            foreach (var field in fieldsEl.EnumerateArray())
                types[i++] = ExpectedAtomType(field, isField: true, api, roleLabel);
            return ValueTupleTypes[count - 2].MakeGenericType(types);
        }
        return ExpectedAtomType(shape, isField: false, api, roleLabel);
    }

    private static Type ExpectedAtomType(JsonElement shape, bool isField, string api, string roleLabel)
    {
        ValidateOptionalBoolFlags(shape, isField, api, roleLabel);
        var atom = AtomName(shape, api, roleLabel);
        var type = atom switch
        {
            "i8" => typeof(sbyte),
            "u8" => typeof(byte),
            "i16" => typeof(short),
            "u16" => typeof(ushort),
            "i32" or "enum" => typeof(int),
            "u32" => typeof(uint),
            "i64" => typeof(long),
            "u64" => typeof(ulong),
            "f32" => typeof(float),
            "f64" => typeof(double),
            "bool" => typeof(bool),
            "playerKey" or "contentId" or "text" => typeof(string),
            "bytes" => typeof(LibraryBytes),
            _ => throw new NotSupportedException($"{api}: {roleLabel} uses unsupported portable atom '{atom}'."),
        };
        if (HasTrueFlag(shape, "nullable") && type.IsValueType)
            type = typeof(Nullable<>).MakeGenericType(type);
        if (HasTrueFlag(shape, "optional"))
            type = typeof(LibraryOptional<>).MakeGenericType(type);
        return type;
    }

    private static Func<T, bool>? CompileValidatorCore<T>(JsonElement shape, Type expected, string api, string roleLabel)
    {
        var param = Expression.Parameter(expected, "value");
        var check = BuildShapeCheck(shape, param, api, roleLabel);
        if (check is null) return null;
        return Expression.Lambda<Func<T, bool>>(check, param).Compile();
    }

    private static Expression? BuildShapeCheck(JsonElement shape, Expression value, string api, string roleLabel)
    {
        if (shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("fields", out var fieldsEl))
        {
            Expression? combined = null;
            var i = 1;
            foreach (var field in fieldsEl.EnumerateArray())
            {
                var sub = BuildAtomCheck(field, isField: true, Expression.Field(value, "Item" + i), api, $"{roleLabel}[{i - 1}]");
                if (sub is not null)
                    combined = combined is null ? sub : Expression.AndAlso(combined, sub);
                i++;
            }
            return combined;
        }
        return BuildAtomCheck(shape, isField: false, value, api, roleLabel);
    }

    private static Expression? BuildAtomCheck(JsonElement shape, bool isField, Expression value, string api, string roleLabel)
    {
        ValidateOptionalBoolFlags(shape, isField, api, roleLabel);
        var atom = AtomName(shape, api, roleLabel);
        var optional = HasTrueFlag(shape, "optional");
        var field = optional ? Expression.Property(value, "Value") : value;
        var wrapped = Nullable.GetUnderlyingType(field.Type) is not null;
        var item = wrapped ? Expression.Property(field, "Value") : field;

        var inner = BuildValueCheck(shape, atom, item, api, roleLabel);
        Expression? check;
        if (wrapped)
        {
            check = inner is null
                ? null
                : Expression.OrElse(Expression.Not(Expression.Property(field, "HasValue")), inner);
        }
        else if (!field.Type.IsValueType)
        {
            var absent = Expression.ReferenceEqual(field, Expression.Constant(null, field.Type));
            if (HasTrueFlag(shape, "nullable"))
                check = inner is null ? null : Expression.OrElse(absent, inner);
            else
                check = inner is null
                    ? Expression.Not(absent)
                    : Expression.AndAlso(Expression.Not(absent), inner);
        }
        else
        {
            check = inner;
        }

        if (check is null) return null;
        return optional ? Expression.OrElse(Expression.Not(Expression.Property(value, "HasValue")), check) : check;
    }

    private static Expression? BuildValueCheck(JsonElement shape, string atom, Expression item, string api, string roleLabel)
    {
        if (IntegerLimits(atom) is { } limits)
        {
            if (shape.ValueKind != JsonValueKind.Object) return null;
            var hasMin = shape.TryGetProperty("min", out _);
            var hasMax = shape.TryGetProperty("max", out _);
            if (!hasMin && !hasMax) return null;

            var minVal = hasMin ? ParseDecimal(shape, "min", limits.Min, limits.Max, api, roleLabel) : limits.Min;
            var maxVal = hasMax ? ParseDecimal(shape, "max", minVal, limits.Max, api, roleLabel) : limits.Max;
            var wide = atom == "u64" ? typeof(ulong) : typeof(long);
            var number = Expression.Convert(item, wide);
            Expression? bounds = null;
            if (hasMin)
                bounds = Expression.GreaterThanOrEqual(number, ConstantWide(minVal, wide));
            if (hasMax)
            {
                var hi = Expression.LessThanOrEqual(number, ConstantWide(maxVal, wide));
                bounds = bounds is null ? hi : Expression.AndAlso(bounds, hi);
            }
            return bounds;
        }

        switch (atom)
        {
            case "f32":
            case "f64":
                return Expression.Call(item.Type, "IsFinite", null, item);

            case "bool":
                return null;

            case "enum":
            {
                if (shape.ValueKind != JsonValueKind.Object || !shape.TryGetProperty("values", out var valuesEl) ||
                    valuesEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"{api}: {roleLabel} enum shape is missing a valid values object.");
                var seen = new HashSet<int>();
                Expression? match = null;
                foreach (var pair in valuesEl.EnumerateObject())
                {
                    var v = (int)ParseDecimal(valuesEl, pair.Name, int.MinValue, int.MaxValue, api, roleLabel);
                    if (!seen.Add(v))
                        throw new ArgumentException($"{api}: {roleLabel} enum shape contains duplicate value '{v}'.");
                    var eq = Expression.Equal(item, Expression.Constant(v));
                    match = match is null ? eq : Expression.OrElse(match, eq);
                }
                if (seen.Count is < 1 or > 64)
                    throw new ArgumentException($"{api}: {roleLabel} enum shape must declare 1 to 64 values.");
                return match;
            }

            case "text":
            {
                var maxBytes = ReadMaxBytes(shape, api, roleLabel);
                return Expression.Call(typeof(LibraryGamePortableTypes), nameof(IsValidUtf8), null, item, Expression.Constant(maxBytes));
            }

            case "bytes":
            {
                var maxBytes = ReadMaxBytes(shape, api, roleLabel);
                return Expression.LessThanOrEqual(Expression.Property(item, nameof(LibraryBytes.Length)), Expression.Constant(maxBytes));
            }

            case "playerKey":
            case "contentId":
                return Expression.Call(typeof(LibraryGamePortableTypes), nameof(IsValidIdentifier), null, item, Expression.Constant(atom == "contentId"));

            default:
                throw new NotSupportedException($"{api}: {roleLabel} uses unsupported portable atom '{atom}'.");
        }
    }

    private static (Int128 Min, Int128 Max)? IntegerLimits(string type) => type switch
    {
        "i8" => (sbyte.MinValue, sbyte.MaxValue),
        "u8" => (byte.MinValue, byte.MaxValue),
        "i16" => (short.MinValue, short.MaxValue),
        "u16" => (ushort.MinValue, ushort.MaxValue),
        "i32" => (int.MinValue, int.MaxValue),
        "u32" => (uint.MinValue, uint.MaxValue),
        "i64" => (long.MinValue, long.MaxValue),
        "u64" => (ulong.MinValue, ulong.MaxValue),
        _ => null,
    };

    private static Int128 ParseDecimal(JsonElement obj, string key, Int128 lo, Int128 hi, string api, string roleLabel)
    {
        if (!obj.TryGetProperty(key, out var prop) || prop.ValueKind != JsonValueKind.String ||
            prop.GetString() is not { Length: > 0 } text ||
            !Int128.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value) ||
            value < lo || value > hi || value.ToString(CultureInfo.InvariantCulture) != text)
            throw new ArgumentException($"{api}: {roleLabel} has invalid decimal constraint '{key}'.");
        return value;
    }

    private static ConstantExpression ConstantWide(Int128 value, Type wide) =>
        wide == typeof(ulong)
            ? Expression.Constant((ulong)value, typeof(ulong))
            : Expression.Constant((long)value, typeof(long));

    private static int ReadMaxBytes(JsonElement shape, string api, string roleLabel)
    {
        if (shape.ValueKind != JsonValueKind.Object || !shape.TryGetProperty("maxBytes", out var prop) ||
            prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var maxBytes) ||
            maxBytes is < 1 or > 65536 || prop.GetRawText() != maxBytes.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException($"{api}: {roleLabel} requires integer maxBytes in 1..65536.");
        return maxBytes;
    }

    private static void ValidateOptionalBoolFlags(JsonElement shape, bool isField, string api, string roleLabel)
    {
        if (shape.ValueKind != JsonValueKind.Object) return;
        if (shape.TryGetProperty("nullable", out var n) && n.ValueKind != JsonValueKind.True)
            throw new ArgumentException($"{api}: {roleLabel} must omit 'nullable' unless true.");
        if (shape.TryGetProperty("optional", out var o))
        {
            if (!isField)
                throw new ArgumentException($"{api}: {roleLabel} may only use 'optional' on record fields.");
            if (o.ValueKind != JsonValueKind.True)
                throw new ArgumentException($"{api}: {roleLabel} must omit 'optional' unless true.");
        }
    }

    // Mirrors Kiln.Host.LibraryProjection.Utf8: rejects broken UTF-16 surrogates and UTF-8 over-budget strings.
    private static bool IsValidUtf8(string value, int budget)
    {
        if (value.Length > budget) return false;
        var text = value.AsSpan();
        while (!text.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(text, out var rune, out var n) != OperationStatus.Done) return false;
            budget -= rune.Utf8SequenceLength;
            if (budget < 0) return false;
            text = text[n..];
        }
        return true;
    }

    // Mirrors Kiln.Host.LibraryProjection.Identifier.
    private static bool IsValidIdentifier(string value, bool qualified)
    {
        if (value.Length is 0 or > 256) return false;
        var colon = -1;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-') continue;
            if (c != ':' || i == 0 || i == value.Length - 1 || (qualified && colon >= 0)) return false;
            colon = i;
        }
        return !qualified || colon is > 0 and <= 64;
    }

    internal static string AtomName(JsonElement shape, string api, string roleLabel)
    {
        if (shape.ValueKind == JsonValueKind.String && shape.GetString() is { Length: > 0 } s) return s;
        if (shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("type", out var t) &&
            t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } name)
            return name;
        throw new ArgumentException($"{api}: {roleLabel} has an invalid portable shape.");
    }

    internal static bool HasTrueFlag(JsonElement shape, string key) =>
        shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.True;
}

/// <summary>
/// Strictly validated zero-allocation by-value Win64 scalar/tuple codec bridging a mod-owned <see cref="SigDescriptor"/>
/// with a portable <see cref="LibraryGameFunction{TRequest, TReply}"/>. Rejects pointers, by-value structs, sret
/// buffers, void returns, 0/&gt;7 arguments, non-portable CLR types and non-finite floats fail-closed.
/// </summary>
internal sealed unsafe class LibraryGameSigCodec<TRequest, TReply>
{
    public const int MaxArgs = 7;

    private delegate TRequest TupleUnpacker(ulong s0, ulong s1, ulong s2, ulong s3, ulong s4, ulong s5, ulong s6);
    private delegate void TuplePacker(TRequest value, out ulong s0, out ulong s1, out ulong s2, out ulong s3, out ulong s4, out ulong s5, out ulong s6);

    private static readonly Type[] ValueTupleTypes =
    [
        typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>), typeof(ValueTuple<,,,,>),
        typeof(ValueTuple<,,,,,>), typeof(ValueTuple<,,,,,,>),
    ];

    private readonly SigKind[] _argKinds;
    private readonly SigKind _retKind;
    private readonly TupleUnpacker? _unpackTuple;
    private readonly TuplePacker? _packTuple;
    private readonly Func<TRequest, bool>? _validRequest;
    private readonly Func<TReply, bool>? _validReply;

    public int ArgCount => _argKinds.Length;

    private LibraryGameSigCodec(
        SigKind[] argKinds,
        SigKind retKind,
        TupleUnpacker? unpackTuple,
        TuplePacker? packTuple,
        Func<TRequest, bool>? validRequest,
        Func<TReply, bool>? validReply)
    {
        _argKinds = argKinds;
        _retKind = retKind;
        _unpackTuple = unpackTuple;
        _packTuple = packTuple;
        _validRequest = validRequest;
        _validReply = validReply;
    }

    public static LibraryGameSigCodec<TRequest, TReply> Create(
        SigDescriptor sig,
        LibraryGameContractInfo contract,
        ModContext owner,
        string api)
    {
        ValidateOwnerSymbol(sig.Symbol, owner, api);

        if (contract.HasCallMode && sig.Invoke == SigInvoke.None)
            throw new ArgumentException(
                $"{api}: contract '{contract.Id}' allows direct 'call' mode, but descriptor '{sig.Symbol}' has SigInvoke.None (hook-only).",
                nameof(sig));

        if (sig.Sret)
            throw new NotSupportedException($"{api}: descriptor '{sig.Symbol}' uses sret struct return; only portable by-value scalar returns are supported by direct Attach.");

        if (!TryScalarClrType(sig.Ret, out var expectedRet))
            throw new NotSupportedException($"{api}: descriptor '{sig.Symbol}' has unsupported return kind '{sig.Ret}'; only portable by-value scalar kinds are supported.");

        var argc = sig.Args.Count;
        if (argc is < 1 or > MaxArgs)
            throw new NotSupportedException($"{api}: descriptor '{sig.Symbol}' has {argc} argument(s); direct Attach supports 1 to {MaxArgs} portable by-value scalar arguments.");

        var argKinds = new SigKind[argc];
        var argClrTypes = new Type[argc];
        for (var i = 0; i < argc; i++)
        {
            var arg = sig.Args[i];
            if (!TryScalarClrType(arg.Kind, out var clr))
                throw new NotSupportedException($"{api}: descriptor '{sig.Symbol}' argument '{arg.Name}' has unsupported kind '{arg.Kind}'; pointers and native structs are not permitted on portable contracts.");
            argKinds[i] = arg.Kind;
            argClrTypes[i] = clr;
        }

        if (LibraryGamePortableTypes.IsObviouslyNonPortable(typeof(TReply)))
            throw new NotSupportedException($"{api}: reply type '{typeof(TReply).Name}' is not a portable by-value scalar type.");
        if (typeof(TReply) != expectedRet)
            throw new ArgumentException($"{api}: reply type '{typeof(TReply).Name}' does not match descriptor '{sig.Symbol}' return kind '{sig.Ret}' (expected '{expectedRet.Name}').");

        var expectedReq = argc == 1 ? argClrTypes[0] : ValueTupleTypes[argc - 2].MakeGenericType(argClrTypes);
        if (LibraryGamePortableTypes.IsObviouslyNonPortable(typeof(TRequest)))
            throw new NotSupportedException($"{api}: request type '{typeof(TRequest).Name}' is not a portable by-value type.");
        if (typeof(TRequest) != expectedReq)
            throw new ArgumentException($"{api}: request type '{typeof(TRequest).Name}' does not match descriptor '{sig.Symbol}' argument shape (expected '{expectedReq.Name}').");

        ValidateContractMatchesDescriptor(contract.InputShape, argKinds, "input", api, sig.Symbol);
        ValidateContractMatchesDescriptor(contract.OutputShape, [sig.Ret], "output", api, sig.Symbol);

        var validRequest = LibraryGamePortableTypes.CompileConstraintValidator<TRequest>(contract.InputShape, "input", api);
        var validReply = LibraryGamePortableTypes.CompileConstraintValidator<TReply>(contract.OutputShape, "output", api);

        if (argc == 1)
            return new LibraryGameSigCodec<TRequest, TReply>(argKinds, sig.Ret, null, null, validRequest, validReply);

        var (unpack, pack) = CompileTupleAccessors(expectedReq, argKinds);
        return new LibraryGameSigCodec<TRequest, TReply>(argKinds, sig.Ret, unpack, pack, validRequest, validReply);
    }

    private static void ValidateOwnerSymbol(string symbol, ModContext owner, string api)
    {
        var prefix = owner.Info.Id + "/";
        if (!symbol.StartsWith(prefix, StringComparison.Ordinal) || symbol.Length <= prefix.Length)
            throw new ArgumentException(
                $"{api}: descriptor symbol '{symbol}' must be owned by mod '{owner.Info.Id}' (expected prefix '{prefix}'). Core and foreign symbols are not permitted.");
        for (var i = prefix.Length; i < symbol.Length; i++)
        {
            var c = symbol[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c))
                throw new ArgumentException($"{api}: descriptor symbol '{symbol}' contains invalid characters.");
        }
    }

    private static void ValidateContractMatchesDescriptor(
        JsonElement shape,
        SigKind[] expectedKinds,
        string roleLabel,
        string api,
        string symbol)
    {
        if (expectedKinds.Length == 1)
        {
            if (shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("fields", out _))
                throw new ArgumentException($"{api}: contract {roleLabel} is a multi-field record, but descriptor '{symbol}' has 1 scalar slot.");
            ValidateScalarAtomMatchesKind(shape, expectedKinds[0], roleLabel, api, symbol);
            return;
        }

        if (shape.ValueKind != JsonValueKind.Object || !shape.TryGetProperty("fields", out var fieldsEl) ||
            fieldsEl.ValueKind != JsonValueKind.Array || fieldsEl.GetArrayLength() != expectedKinds.Length)
            throw new ArgumentException($"{api}: contract {roleLabel} field count does not match descriptor '{symbol}' ({expectedKinds.Length} arguments).");

        var i = 0;
        foreach (var field in fieldsEl.EnumerateArray())
        {
            ValidateScalarAtomMatchesKind(field, expectedKinds[i], $"{roleLabel}[{i}]", api, symbol);
            i++;
        }
    }

    private static void ValidateScalarAtomMatchesKind(
        JsonElement shape,
        SigKind kind,
        string label,
        string api,
        string symbol)
    {
        if (LibraryGamePortableTypes.HasTrueFlag(shape, "nullable") || LibraryGamePortableTypes.HasTrueFlag(shape, "optional"))
            throw new NotSupportedException($"{api}: contract {label} uses nullable/optional which cannot be mapped directly to Win64 scalar descriptor '{symbol}'.");

        var atom = LibraryGamePortableTypes.AtomName(shape, api, label);
        var mapped = atom switch
        {
            "i8" => SigKind.S8,
            "u8" => SigKind.U8,
            "i16" => SigKind.S16,
            "u16" => SigKind.U16,
            "i32" or "enum" => SigKind.S32,
            "u32" => SigKind.U32,
            "i64" => SigKind.S64,
            "u64" => SigKind.U64,
            "f32" => SigKind.F32,
            "f64" => SigKind.F64,
            "bool" => SigKind.Bool,
            _ => throw new NotSupportedException($"{api}: contract {label} atom '{atom}' is not a portable by-value scalar supported by direct SigDescriptor Attach."),
        };

        if (mapped != kind)
            throw new ArgumentException($"{api}: contract {label} atom '{atom}' does not match descriptor '{symbol}' kind '{kind}'.");
    }

    private static bool TryScalarClrType(SigKind kind, out Type clrType)
    {
        clrType = kind switch
        {
            SigKind.S8 => typeof(sbyte),
            SigKind.U8 => typeof(byte),
            SigKind.S16 => typeof(short),
            SigKind.U16 => typeof(ushort),
            SigKind.S32 => typeof(int),
            SigKind.U32 => typeof(uint),
            SigKind.S64 => typeof(long),
            SigKind.U64 => typeof(ulong),
            SigKind.F32 => typeof(float),
            SigKind.F64 => typeof(double),
            SigKind.Bool => typeof(bool),
            _ => null!,
        };
        return clrType is not null;
    }

    private static (TupleUnpacker Unpack, TuplePacker Pack) CompileTupleAccessors(Type tupleType, SigKind[] kinds)
    {
        // Unpacker: (ulong s0..s6) => new ValueTuple<T1, ...>(Decode(s0), ...)
        var inParams = new ParameterExpression[MaxArgs];
        for (var i = 0; i < MaxArgs; i++)
            inParams[i] = Expression.Parameter(typeof(ulong), "s" + i);

        var ctorArgs = new Expression[kinds.Length];
        var ctorTypes = new Type[kinds.Length];
        for (var i = 0; i < kinds.Length; i++)
        {
            ctorArgs[i] = BuildDecodeFromSlot(inParams[i], kinds[i]);
            ctorTypes[i] = ctorArgs[i].Type;
        }
        var ctor = tupleType.GetConstructor(ctorTypes)!;
        var unpack = Expression.Lambda<TupleUnpacker>(Expression.New(ctor, ctorArgs), inParams).Compile();

        // Packer: (TRequest value, out ulong s0..s6) => { s0 = Encode(value.Item1); ...; s_rest = 0UL; }
        var valParam = Expression.Parameter(tupleType, "value");
        var outParams = new ParameterExpression[MaxArgs];
        for (var i = 0; i < MaxArgs; i++)
            outParams[i] = Expression.Parameter(typeof(ulong).MakeByRefType(), "s" + i);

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

    private static Expression BuildDecodeFromSlot(Expression slot, SigKind kind) => kind switch
    {
        SigKind.S8 => Expression.Convert(slot, typeof(sbyte)),
        SigKind.U8 => Expression.Convert(slot, typeof(byte)),
        SigKind.S16 => Expression.Convert(slot, typeof(short)),
        SigKind.U16 => Expression.Convert(slot, typeof(ushort)),
        SigKind.S32 => Expression.Convert(slot, typeof(int)),
        SigKind.U32 => Expression.Convert(slot, typeof(uint)),
        SigKind.S64 => Expression.Convert(slot, typeof(long)),
        SigKind.U64 => slot,
        SigKind.Bool => Expression.NotEqual(Expression.Convert(slot, typeof(byte)), Expression.Constant((byte)0)),
        SigKind.F32 => Expression.Call(typeof(BitConverter), nameof(BitConverter.UInt32BitsToSingle), null, Expression.Convert(slot, typeof(uint))),
        SigKind.F64 => Expression.Call(typeof(BitConverter), nameof(BitConverter.UInt64BitsToDouble), null, slot),
        _ => throw new NotSupportedException($"Unsupported kind {kind}."),
    };

    private static Expression BuildEncodeToSlot(Expression value, SigKind kind) => kind switch
    {
        SigKind.S8 or SigKind.S16 or SigKind.S32 or SigKind.S64 => Expression.Convert(Expression.Convert(value, typeof(long)), typeof(ulong)),
        SigKind.U8 or SigKind.U16 or SigKind.U32 => Expression.Convert(value, typeof(ulong)),
        SigKind.U64 => value,
        SigKind.Bool => Expression.Condition(value, Expression.Constant(1UL), Expression.Constant(0UL)),
        SigKind.F32 => Expression.Convert(Expression.Call(typeof(BitConverter), nameof(BitConverter.SingleToUInt32Bits), null, value), typeof(ulong)),
        SigKind.F64 => Expression.Call(typeof(BitConverter), nameof(BitConverter.DoubleToUInt64Bits), null, value),
        _ => throw new NotSupportedException($"Unsupported kind {kind}."),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSlotFinite(SigKind kind, ulong raw) => kind switch
    {
        SigKind.F32 => float.IsFinite(BitConverter.UInt32BitsToSingle(unchecked((uint)raw))),
        SigKind.F64 => double.IsFinite(BitConverter.UInt64BitsToDouble(raw)),
        _ => true,
    };

    public bool IsFiniteReply(TReply value) => _retKind switch
    {
        SigKind.F32 => float.IsFinite(Unsafe.As<TReply, float>(ref value)),
        SigKind.F64 => double.IsFinite(Unsafe.As<TReply, double>(ref value)),
        _ => true,
    };

    public bool IsValidReply(TReply value) =>
        IsFiniteReply(value) && (_validReply is null || _validReply(value));

    public bool ReadRequest(SigCall call, ulong* savedRawArgs, out TRequest request)
    {
        ulong s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0, s5 = 0, s6 = 0;
        var argc = _argKinds.Length;
        for (var i = 0; i < argc; i++)
        {
            var kind = _argKinds[i];
            var raw = kind switch
            {
                SigKind.F32 => (ulong)BitConverter.SingleToUInt32Bits(call.F32(i)),
                SigKind.F64 => BitConverter.DoubleToUInt64Bits(call.F64(i)),
                _ => call.Int(i),
            };
            savedRawArgs[i] = raw;
            if (!IsSlotFinite(kind, raw))
            {
                request = default!;
                return false;
            }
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

        var decoded = argc == 1
            ? DecodeScalar<TRequest>(_argKinds[0], s0)
            : _unpackTuple!(s0, s1, s2, s3, s4, s5, s6);
        if (_validRequest is not null && !_validRequest(decoded))
        {
            request = default!;
            return false;
        }
        request = decoded;
        return true;
    }

    public bool WriteRequest(SigCall call, TRequest request)
    {
        if (!PackToSlots(request, out var s0, out var s1, out var s2, out var s3, out var s4, out var s5, out var s6))
            return false;

        var argc = _argKinds.Length;
        for (var i = 0; i < argc; i++)
        {
            var raw = i switch
            {
                0 => s0, 1 => s1, 2 => s2, 3 => s3, 4 => s4, 5 => s5, _ => s6,
            };
            WriteCallArg(call, i, _argKinds[i], raw);
        }
        return true;
    }

    public void WriteRawArgs(SigCall call, ulong* savedRawArgs)
    {
        var argc = _argKinds.Length;
        for (var i = 0; i < argc; i++)
            WriteCallArg(call, i, _argKinds[i], savedRawArgs[i]);
    }

    public bool WriteFrame(ref SigFrame frame, TRequest request)
    {
        if (!PackToSlots(request, out var s0, out var s1, out var s2, out var s3, out var s4, out var s5, out var s6))
            return false;

        var argc = _argKinds.Length;
        for (var i = 0; i < argc; i++)
        {
            var raw = i switch
            {
                0 => s0, 1 => s1, 2 => s2, 3 => s3, 4 => s4, 5 => s5, _ => s6,
            };
            switch (_argKinds[i])
            {
                case SigKind.F32: frame.SetF32(i, BitConverter.UInt32BitsToSingle(unchecked((uint)raw))); break;
                case SigKind.F64: frame.SetF64(i, BitConverter.UInt64BitsToDouble(raw)); break;
                default: frame.SetInt(i, raw); break;
            }
        }
        return true;
    }

    public ulong ReadRawReturn(SigCall call) => _retKind switch
    {
        SigKind.F32 => (ulong)BitConverter.SingleToUInt32Bits(call.RetF32),
        SigKind.F64 => BitConverter.DoubleToUInt64Bits(call.RetF64),
        _ => call.RetInt,
    };

    public void WriteRawReturn(SigCall call, ulong raw)
    {
        switch (_retKind)
        {
            case SigKind.F32: call.SetRetF32(BitConverter.UInt32BitsToSingle(unchecked((uint)raw))); break;
            case SigKind.F64: call.SetRetF64(BitConverter.UInt64BitsToDouble(raw)); break;
            default: call.SetRetInt(raw); break;
        }
    }

    public bool DecodeReturn(ulong raw, out TReply reply)
    {
        if (!IsSlotFinite(_retKind, raw))
        {
            reply = default!;
            return false;
        }
        var decoded = DecodeScalar<TReply>(_retKind, raw);
        if (_validReply is not null && !_validReply(decoded))
        {
            reply = default!;
            return false;
        }
        reply = decoded;
        return true;
    }

    public bool ReadFrameReturn(in SigFrame frame, out TReply reply)
    {
        var raw = _retKind switch
        {
            SigKind.F32 => (ulong)BitConverter.SingleToUInt32Bits(frame.RetF32),
            SigKind.F64 => BitConverter.DoubleToUInt64Bits(frame.RetF64),
            _ => frame.RetInt,
        };
        return DecodeReturn(raw, out reply);
    }

    public void WriteReturn(SigCall call, TReply reply)
    {
        var raw = EncodeScalar(_retKind, reply);
        WriteRawReturn(call, raw);
    }

    private bool PackToSlots(
        TRequest request,
        out ulong s0, out ulong s1, out ulong s2, out ulong s3, out ulong s4, out ulong s5, out ulong s6)
    {
        if (_validRequest is not null && !_validRequest(request))
        {
            s0 = s1 = s2 = s3 = s4 = s5 = s6 = 0;
            return false;
        }

        if (_argKinds.Length == 1)
        {
            s0 = EncodeScalar(_argKinds[0], request);
            s1 = s2 = s3 = s4 = s5 = s6 = 0;
            return IsSlotFinite(_argKinds[0], s0);
        }

        _packTuple!(request, out s0, out s1, out s2, out s3, out s4, out s5, out s6);
        var argc = _argKinds.Length;
        for (var i = 0; i < argc; i++)
        {
            var raw = i switch
            {
                0 => s0, 1 => s1, 2 => s2, 3 => s3, 4 => s4, 5 => s5, _ => s6,
            };
            if (!IsSlotFinite(_argKinds[i], raw)) return false;
        }
        return true;
    }

    private static void WriteCallArg(SigCall call, int pos, SigKind kind, ulong raw)
    {
        switch (kind)
        {
            case SigKind.F32: call.SetF32(pos, BitConverter.UInt32BitsToSingle(unchecked((uint)raw))); break;
            case SigKind.F64: call.SetF64(pos, BitConverter.UInt64BitsToDouble(raw)); break;
            default: call.SetInt(pos, raw); break;
        }
    }

    private static T DecodeScalar<T>(SigKind kind, ulong raw)
    {
        switch (kind)
        {
            case SigKind.S8: { var v = unchecked((sbyte)raw); return Unsafe.As<sbyte, T>(ref v); }
            case SigKind.U8: { var v = unchecked((byte)raw); return Unsafe.As<byte, T>(ref v); }
            case SigKind.S16: { var v = unchecked((short)raw); return Unsafe.As<short, T>(ref v); }
            case SigKind.U16: { var v = unchecked((ushort)raw); return Unsafe.As<ushort, T>(ref v); }
            case SigKind.S32: { var v = unchecked((int)raw); return Unsafe.As<int, T>(ref v); }
            case SigKind.U32: { var v = unchecked((uint)raw); return Unsafe.As<uint, T>(ref v); }
            case SigKind.S64: { var v = unchecked((long)raw); return Unsafe.As<long, T>(ref v); }
            case SigKind.U64: { var v = raw; return Unsafe.As<ulong, T>(ref v); }
            case SigKind.Bool: { var v = unchecked((byte)raw) != 0; return Unsafe.As<bool, T>(ref v); }
            case SigKind.F32: { var v = BitConverter.UInt32BitsToSingle(unchecked((uint)raw)); return Unsafe.As<float, T>(ref v); }
            case SigKind.F64: { var v = BitConverter.UInt64BitsToDouble(raw); return Unsafe.As<double, T>(ref v); }
            default: throw new NotSupportedException($"Unsupported kind {kind}.");
        }
    }

    private static ulong EncodeScalar<T>(SigKind kind, T value) => kind switch
    {
        SigKind.S8 => unchecked((ulong)(long)Unsafe.As<T, sbyte>(ref value)),
        SigKind.U8 => Unsafe.As<T, byte>(ref value),
        SigKind.S16 => unchecked((ulong)(long)Unsafe.As<T, short>(ref value)),
        SigKind.U16 => Unsafe.As<T, ushort>(ref value),
        SigKind.S32 => unchecked((ulong)(long)Unsafe.As<T, int>(ref value)),
        SigKind.U32 => Unsafe.As<T, uint>(ref value),
        SigKind.S64 => unchecked((ulong)Unsafe.As<T, long>(ref value)),
        SigKind.U64 => Unsafe.As<T, ulong>(ref value),
        SigKind.Bool => Unsafe.As<T, bool>(ref value) ? 1UL : 0UL,
        SigKind.F32 => BitConverter.SingleToUInt32Bits(Unsafe.As<T, float>(ref value)),
        SigKind.F64 => BitConverter.DoubleToUInt64Bits(Unsafe.As<T, double>(ref value)),
        _ => throw new NotSupportedException($"Unsupported kind {kind}."),
    };
}
