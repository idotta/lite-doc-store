using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace LiteDocumentStore;

/// <summary>
/// Turns a property-access expression into the JSON path the store's own serializer writes.
/// </summary>
/// <remarks>
/// <para>
/// Every segment is resolved through <see cref="JsonSerializerOptions.GetTypeInfo(Type)"/> — the
/// same metadata <see cref="JsonHelper"/> serializes through — so the path an index is created
/// over is by construction the path the documents carry. Reading the CLR member name instead
/// makes a <c>[JsonPropertyName]</c> or a naming policy produce an index over an expression that
/// is NULL in every row, which SQLite accepts: a UNIQUE index over it then enforces nothing.
/// </para>
/// <para>
/// Only member names are read from the expression tree and only <see cref="JsonTypeInfo"/> is
/// consulted, so this stays AOT/trim safe.
/// </para>
/// </remarks>
internal static class JsonPathResolver
{
    /// <summary>
    /// Resolves the serialized JSON path for a property-access expression, e.g.
    /// <c>x => x.Email</c> or <c>x => x.Address.City</c>.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when the expression is not a property access, when the serializer has no metadata
    /// for a type along the path, when a member is not serialized, or when its serialized name
    /// cannot be expressed as a JSON path.
    /// </exception>
    internal static string Resolve<T>(
        Expression<Func<T, object>> expression,
        JsonSerializerOptions serializerOptions,
        string paramName)
    {
        // Collected innermost-first, so the walk out of the expression tree can be reversed into
        // document order without re-resolving anything.
        var hops = new List<(Type Container, string Member)>();
        var current = Unwrap(expression.Body);

        while (current is MemberExpression memberExpr)
        {
            var container = memberExpr.Expression?.Type ?? memberExpr.Member.DeclaringType;
            if (container is null)
            {
                break;
            }

            hops.Add((container, memberExpr.Member.Name));
            current = Unwrap(memberExpr.Expression);
        }

        // The chain has to bottom out at the lambda's own parameter. One rooted anywhere else —
        // a captured local, a static — describes a document this store never wrote, and would
        // otherwise be reported against the compiler-generated closure class it walks into.
        if (hops.Count == 0 || current is not ParameterExpression)
        {
            throw new ArgumentException(
                "Expression must be a property access rooted at the lambda parameter " +
                "(e.g., x => x.Email or x => x.Address.City).",
                paramName);
        }

        var path = new StringBuilder("$");

        for (var i = hops.Count - 1; i >= 0; i--)
        {
            var (container, member) = hops[i];

            // Rendered through SqlGenerator, the owner of the canonical rendering, so a serialized
            // name needing the $."quoted" form comes out byte-identical to what ValidateJsonPath
            // would make of the same key written as a string. Anything else would create an index
            // over one spelling and query another.
            path.Append('.');
            SqlGenerator.AppendCanonicalMember(
                path,
                SerializedName(container, member, serializerOptions, paramName));
        }

        return path.ToString();
    }

    /// <summary>
    /// Resolves the declared CLR type a validated JSON path reaches in <paramref name="root"/>'s
    /// serialized shape, or null when the metadata does not describe it or a custom converter
    /// writes any part of it.
    /// </summary>
    /// <remarks>
    /// Walks the same <see cref="JsonTypeInfo"/> the serializer writes through, matching each
    /// member on its serialized name. Declared types only: a polymorphic member resolves to its
    /// declared type, and a key only a derived type writes resolves to null. A custom converter —
    /// on the property, on the type, or in the options — decides the stored shape itself, so the
    /// declared type says nothing about it: a <see cref="DateTime"/> written as epoch millis is a
    /// JSON number, and treating it as a date would order it arbitrarily.
    /// </remarks>
    internal static Type? ResolvePathType(Type root, string jsonPath, JsonSerializerOptions serializerOptions)
    {
        if (ResolvePathLeaf(root, jsonPath, serializerOptions) is not { PropertyConverter: null } leaf)
        {
            return null;
        }

        // The built-in Nullable<T> converter wraps whatever converter the options hold for T.
        var underlying = Nullable.GetUnderlyingType(leaf.Type);
        return HasBuiltInConverter(leaf.Type, serializerOptions)
            && (underlying is null || HasBuiltInConverter(underlying, serializerOptions))
            ? leaf.Type
            : null;
    }

    /// <summary>
    /// Resolves the declared type a validated JSON path ends on, and the converter its property
    /// declares, or null when the metadata does not describe the path.
    /// </summary>
    /// <remarks>
    /// Unlike <see cref="ResolvePathType"/> this tolerates a custom converter at the <em>leaf</em>
    /// — whoever binds a value there serializes it through that converter, which is exactly how
    /// the stored shape is learned. A custom converter on anything the path passes <em>through</em>
    /// still fails the walk: it writes everything beneath it, so the members below are not the
    /// metadata's to describe.
    /// </remarks>
    internal static PathLeaf? ResolvePathLeaf(Type root, string jsonPath, JsonSerializerOptions serializerOptions)
    {
        var current = root;
        JsonConverter? propertyConverter = null;
        var segments = SqlGenerator.SplitJsonPath(jsonPath, nameof(jsonPath));
        for (var i = 0; i < segments.Count; i++)
        {
            var member = segments[i];
            JsonTypeInfo typeInfo;
            try
            {
                typeInfo = serializerOptions.GetTypeInfo(current);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            {
                return null;
            }

            if (!IsBuiltIn(typeInfo.Converter))
            {
                return null;
            }

            Type? next;
            switch (typeInfo.Kind, member)
            {
                case (JsonTypeInfoKind.Enumerable, null):
                case (JsonTypeInfoKind.Dictionary, not null):
                    next = typeInfo.ElementType;
                    break;
                case (JsonTypeInfoKind.Object, not null):
                    var property = typeInfo.Properties
                        .FirstOrDefault(p => string.Equals(p.Name, member, StringComparison.Ordinal));
                    if (property?.CustomConverter is { } converter)
                    {
                        if (i != segments.Count - 1)
                        {
                            return null;
                        }

                        propertyConverter = converter;
                    }

                    next = property?.PropertyType;
                    break;
                default:
                    next = null;
                    break;
            }

            if (next is null)
            {
                return null;
            }

            current = next;
        }

        return new PathLeaf(current, propertyConverter);
    }

    private static bool HasBuiltInConverter(Type type, JsonSerializerOptions serializerOptions)
    {
        try
        {
            return IsBuiltIn(serializerOptions.GetTypeInfo(type).Converter);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsBuiltIn(JsonConverter converter) =>
        converter.GetType().Assembly == typeof(JsonSerializer).Assembly;

    /// <summary>
    /// Strips the <c>Convert</c> the compiler inserts to box a value type into <c>object</c>, and
    /// the one an explicit cast to a base type adds mid-chain.
    /// </summary>
    private static Expression? Unwrap(Expression? expression) =>
        expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary
            ? unary.Operand
            : expression;

    private static string SerializedName(
        Type container,
        string memberName,
        JsonSerializerOptions serializerOptions,
        string paramName)
    {
        JsonTypeInfo typeInfo;
        try
        {
            typeInfo = serializerOptions.GetTypeInfo(container);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            throw new ArgumentException(
                $"The configured JsonSerializerOptions provide no metadata for '{container.Name}', " +
                $"so the serialized name of '{memberName}' cannot be resolved. Register the type with " +
                "the source-generated JsonSerializerContext, or pass the JSON path as a string.",
                paramName,
                ex);
        }

        JsonPropertyInfo? property = null;
        foreach (var candidate in typeInfo.Properties)
        {
            if ((candidate.AttributeProvider as MemberInfo)?.Name == memberName)
            {
                property = candidate;
                break;
            }
        }

        if (property is null)
        {
            throw new ArgumentException(
                $"'{container.Name}.{memberName}' has no serialized counterpart in the configured " +
                "JsonSerializerOptions, so no stored document carries it. Pass the JSON path as a string " +
                "if the field is written by something other than this type's serializer.",
                paramName);
        }

        // A [JsonIgnore]d member keeps its JsonPropertyInfo but loses its getter, so it is never
        // written: an index over it would be NULL in every row.
        if (property.Get is null)
        {
            throw new ArgumentException(
                $"'{container.Name}.{memberName}' is not serialized (it is [JsonIgnore]d or has no getter), " +
                "so no stored document carries it.",
                paramName);
        }

        // [JsonExtensionData] has a getter and a name, but its entries are written into the
        // containing object rather than under that name — {"Name":"n","k":"v"}, never
        // {"Extra":{"k":"v"}} — so the member itself names nothing. Its keys are only reachable
        // as paths in their own right, through the string overloads.
        if (property.IsExtensionData)
        {
            throw new ArgumentException(
                $"'{container.Name}.{memberName}' is [JsonExtensionData]: its entries serialize into " +
                $"'{container.Name}' itself, not under '{property.Name}', so no stored document carries " +
                "that path. Name the extension key directly as a JSON path string.",
                paramName);
        }

        return ValidPathMember(property.Name, container, memberName, paramName);
    }

    /// <summary>
    /// Checks the resolved name against the member rule <see cref="SqlGenerator.MemberFault"/>
    /// owns, so a serialized name the path grammar cannot express is reported against the member
    /// that produced it rather than as an opaque bad path.
    /// </summary>
    /// <remarks>
    /// The rule itself is stated once, beside <see cref="SqlGenerator.MemberFault"/>; this is the
    /// second of its two callers and differs from <see cref="SqlGenerator.ValidateJsonPath"/> only
    /// in how it words the refusal. A name carrying a '.', a '[' or no characters at all is
    /// addressable through the <c>$."quoted"</c> form, and
    /// <see cref="SqlGenerator.AppendCanonicalMember"/> writes it that way — unless it also
    /// carries a <c>"</c>, which the minimum supported SQLite cannot unescape inside those quotes.
    /// </remarks>
    private static string ValidPathMember(string name, Type container, string memberName, string paramName)
    {
        var fault = SqlGenerator.MemberFault(name);

        // Worded apart from the two character exclusions below, because it is not one: the key is
        // perfectly expressible, and on the engine this library ships against it resolves. What
        // refuses it is the oldest JSONB engine - 3.45.1 does not unescape a quoted member name, so
        // an index over such a key would be built over a path no row has there. The measurement,
        // and why it still applies above the 3.54.1 guard floor, is recorded beside
        // SqlGenerator.MemberFault.
        if (fault == SqlGenerator.PathMemberFault.QuoteInQuotedMember)
        {
            throw new ArgumentException(
                $"'{container.Name}.{memberName}' serializes as '{name}', which has no unquoted " +
                "spelling as a JSON path member and also contains a '\"'. SQLite 3.45.x, the " +
                "first release with JSONB, does not unescape a quoted member name, so the " +
                "key would resolve on a newer engine and silently match nothing on an older one. " +
                "Index it through ExecuteRawAsync.",
                paramName);
        }

        if (fault != SqlGenerator.PathMemberFault.None)
        {
            // The recovery differs by reason, because only one of these is a limitation of this
            // library. An apostrophe is addressable by a path SQLite accepts - measured, a bound
            // '$.a''b' reads its own key - so ExecuteRawAsync genuinely reaches it. A U+0000 member
            // is addressable by nothing: it terminates the string sqlite3_prepare reads, and
            // quoting does not rescue it either, so pointing the caller at raw SQL would send them
            // somewhere that cannot work. The fault names the *offending* character, not the last
            // one scanned, so a name like "a'b\0c" faults on the apostrophe and keeps the pointer.
            var recovery = fault == SqlGenerator.PathMemberFault.Nul
                ? "No JSON path can address it, in this library or through raw SQL."
                : "Index it through ExecuteRawAsync.";

            throw new ArgumentException(
                $"'{container.Name}.{memberName}' serializes as '{name}', which is not expressible as a " +
                $"JSON path member (it may contain neither U+0000 nor an apostrophe). {recovery}",
                paramName);
        }

        return name;
    }
}

/// <summary>
/// The declared type a JSON path ends on, and the converter its property declares, if any.
/// </summary>
internal readonly record struct PathLeaf(Type Type, JsonConverter? PropertyConverter);
