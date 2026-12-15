// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Compile a validated portable shape once. Reflection and JSON stay off the bound path. Build
/// the expected CLR type independently before looking at any field so no author getter or conversion can run.</summary>
internal static class LibraryProjection
{
    private static readonly Type[] Tuples =
    [
        typeof(ValueTuple<,>), typeof(ValueTuple<,,>), typeof(ValueTuple<,,,>), typeof(ValueTuple<,,,,>),
        typeof(ValueTuple<,,,,,>), typeof(ValueTuple<,,,,,,>)
    ];

    public static Func<T, bool> Compile<T>(JsonElement shape)
    {
        var fields = shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty("fields", out var list)
            ? list.EnumerateArray().ToArray() : null;
        var expected = fields is null ? TypeOf(shape)
            : Tuples[fields.Length - 2].MakeGenericType(fields.Select(TypeOf).ToArray());
        if (typeof(T) != expected)
            throw new InvalidDataException("ContractMismatch: unexpected C# type for this portable value. Regenerate the typed key.");

        var value = Expression.Parameter(expected, "value");
        Expression body = fields is null ? Check(shape, value) : Expression.Constant(true);
        if (fields is not null)
            for (var i = 0; i < fields.Length; i++)
                body = Expression.AndAlso(body, Check(fields[i], Expression.Field(value, "Item" + (i + 1))));
        return Expression.Lambda<Func<T, bool>>(body, value).Compile();
    }

    private static string Atom(JsonElement shape) =>
        (shape.ValueKind == JsonValueKind.String ? shape : shape.GetProperty("type")).GetString()!;

    private static bool Has(JsonElement shape, string key) =>
        shape.ValueKind == JsonValueKind.Object && shape.TryGetProperty(key, out _);

    private static Type TypeOf(JsonElement shape)
    {
        var type = Atom(shape) switch
        {
            "i8" => typeof(sbyte), "u8" => typeof(byte), "i16" => typeof(short), "u16" => typeof(ushort),
            "i32" or "enum" => typeof(int), "u32" => typeof(uint), "i64" => typeof(long), "u64" => typeof(ulong),
            "f32" => typeof(float), "f64" => typeof(double), "bool" => typeof(bool),
            "playerKey" or "contentId" or "text" => typeof(string), "bytes" => typeof(LibraryBytes),
            _ => throw new InvalidDataException("Unsupported portable value."),
        };
        if (Has(shape, "nullable") && type.IsValueType) type = typeof(Nullable<>).MakeGenericType(type);
        return Has(shape, "optional") ? typeof(LibraryOptional<>).MakeGenericType(type) : type;
    }

    private static Expression Check(JsonElement shape, Expression value)
    {
        var optional = Has(shape, "optional");
        var field = optional ? Expression.Property(value, "Value") : value;
        var wrapped = Nullable.GetUnderlyingType(field.Type) is not null;
        var item = wrapped ? Expression.Property(field, "Value") : field;
        var check = Validate(shape, item);
        if (wrapped)
            check = Expression.OrElse(Expression.Not(Expression.Property(field, "HasValue")), check);
        else if (!field.Type.IsValueType)
        {
            var absent = Expression.ReferenceEqual(field, Expression.Constant(null, field.Type));
            check = Has(shape, "nullable") ? Expression.OrElse(absent, check)
                : Expression.AndAlso(Expression.Not(absent), check);
        }
        return optional ? Expression.OrElse(Expression.Not(Expression.Property(value, "HasValue")), check) : check;
    }

    private static Expression Validate(JsonElement shape, Expression item)
    {
        var type = Atom(shape);
        if (LibraryManifest.Limits(type) is not null)
        {
            var wide = type == "u64" ? typeof(ulong) : typeof(long);
            var number = Expression.Convert(item, wide);
            Expression Bound(string key) => Expression.Constant(Convert.ChangeType(shape.GetProperty(key).GetString(), wide, CultureInfo.InvariantCulture), wide);
            Expression check = Expression.Constant(true);
            if (Has(shape, "min")) check = Expression.GreaterThanOrEqual(number, Bound("min"));
            if (Has(shape, "max")) check = Expression.AndAlso(check, Expression.LessThanOrEqual(number, Bound("max")));
            return check;
        }
        return type switch
        {
            "enum" => shape.GetProperty("values").EnumerateObject()
                .Select(v => (Expression)Expression.Equal(item, Expression.Constant(int.Parse(v.Value.GetString()!, CultureInfo.InvariantCulture))))
                .Aggregate(Expression.OrElse),
            "f32" or "f64" => Expression.Call(item.Type, "IsFinite", null, item),
            "bool" => Expression.Constant(true),
            "text" => Expression.Call(typeof(LibraryProjection), nameof(Utf8), null, item, Expression.Constant(shape.GetProperty("maxBytes").GetInt32())),
            "bytes" => Expression.LessThanOrEqual(Expression.Property(item, "Length"), Expression.Constant(shape.GetProperty("maxBytes").GetInt32())),
            "playerKey" or "contentId" => Expression.Call(typeof(LibraryProjection), nameof(Identifier), null, item, Expression.Constant(type == "contentId")),
            _ => throw new InvalidDataException("Unsupported portable value."),
        };
    }

    // The default UTF-8 encoder would replace a broken surrogate. Reject it instead of changing the payload.
    private static bool Utf8(string value, int budget)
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

    private static bool Identifier(string value, bool qualified)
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
}
