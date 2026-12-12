using Microsoft.Data.Sqlite;
using LiteDocumentStore.Exceptions;

namespace LiteDocumentStore;

/// <summary>
/// Verifies that the SQLite library behind a connection is new enough: it must provide
/// <c>jsonb()</c>, which every document write depends on, and carry the security fixes of the
/// 3.54 line.
/// </summary>
/// <remarks>
/// <para>
/// The floor is 3.54.1, not 3.45.0 (the first release with <c>jsonb()</c>). SQLite 3.54.0 fixes
/// the memory-safety and limit-bypass CVEs listed at https://www.sqlite.org/cves.html (FTS5 and
/// session-extension heap overflows, R-Tree and FTS3 use-after-free, stack exhaustion past
/// <c>SQLITE_LIMIT_EXPR_DEPTH</c>), and 3.54.1 adds a fix for a heap-buffer overflow on 32-bit
/// builds. A library that opens on an older engine would pass the functional check and still
/// fail a security review, so the guard refuses it.
/// </para>
/// <para>
/// The check runs once per physical connection, in <see cref="SqliteConnectionPool"/> rather
/// than in <see cref="DefaultConnectionFactory"/>: <see cref="IConnectionFactory"/> is public,
/// so a consumer-supplied factory would otherwise open unguarded connections. The pool is the
/// single place every connection the store uses comes from.
/// </para>
/// <para>
/// The reported version is a property of the loaded native library, so it cannot differ
/// between connections in one process and the result could be cached. It is not: a pool opens
/// at most <see cref="DocumentStoreOptions.MaxPoolSize"/> connections for the store's whole
/// lifetime, so the cache would save a handful of sub-microsecond queries in exchange for
/// process-wide mutable state.
/// </para>
/// </remarks>
internal static class SqliteVersionGuard
{
    /// <summary>
    /// The oldest SQLite version the store accepts: the first patch release of the 3.54 line,
    /// which carries the 3.54.0 CVE fixes plus a 32-bit heap-overflow fix.
    /// </summary>
    public static readonly Version MinimumVersion = new(3, 54, 1);

    /// <summary>
    /// The first SQLite version that ships the <c>jsonb()</c> function. Below it every write
    /// fails, which the error message says, on top of the security floor.
    /// </summary>
    internal static readonly Version JsonbVersion = new(3, 45, 0);

    /// <summary>
    /// Reads the version from an open connection and throws when it is too old.
    /// </summary>
    /// <returns>The validated version, for logging.</returns>
    /// <exception cref="UnsupportedSqliteVersionException">
    /// The library is older than <see cref="MinimumVersion"/>, or reported a version string that
    /// could not be parsed.
    /// </exception>
    public static async Task<Version> EnsureSupportedAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        var introspector = new SchemaIntrospector(connection);
        var reported = await introspector.GetSqliteVersionAsync(cancellationToken).ConfigureAwait(false);
        return Validate(reported);
    }

    /// <inheritdoc cref="EnsureSupportedAsync" />
    public static Version EnsureSupported(SqliteConnection connection)
    {
        // SchemaIntrospector is async-only, and its sole caller-facing method here would need a
        // synchronous twin for this one call site. The query is the same one it runs.
        return Validate(connection.QueryFirstString("SELECT sqlite_version()"));
    }

    /// <summary>
    /// Validates a version string as reported by <c>SELECT sqlite_version()</c>.
    /// </summary>
    /// <remarks>
    /// Internal so the grammar can be tested without an old SQLite library to hand.
    /// </remarks>
    internal static Version Validate(string? reported)
    {
        if (!Version.TryParse(reported, out var version))
        {
            throw new UnsupportedSqliteVersionException(
                $"Could not determine the SQLite version (SELECT sqlite_version() returned " +
                $"'{reported ?? "<null>"}'). LiteDocumentStore requires SQLite {MinimumVersion} or " +
                "later.",
                reported,
                MinimumVersion);
        }

        if (version < MinimumVersion)
        {
            var consequence = version < JsonbVersion
                ? $"Documents are stored with the jsonb() function, which SQLite {JsonbVersion} " +
                  "introduced, so every write would fail with 'no such function: jsonb'."
                : "Releases before 3.54.0 carry memory-safety CVEs it fixes " +
                  $"(see https://www.sqlite.org/cves.html), and {MinimumVersion} adds a fix for a " +
                  "heap-buffer overflow on 32-bit builds.";
            throw new UnsupportedSqliteVersionException(
                $"LiteDocumentStore requires SQLite {MinimumVersion} or later, but the loaded " +
                $"library reports {version}. {consequence} Update the SQLite package reference " +
                "(the native engine SQLitePCLRaw.bundle_e_sqlite3 3.x loads), or the system SQLite " +
                "library if the application provides its own.",
                version.ToString(),
                MinimumVersion);
        }

        return version;
    }
}
