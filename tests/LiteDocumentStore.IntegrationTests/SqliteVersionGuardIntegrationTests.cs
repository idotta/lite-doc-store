using LiteDocumentStore.Exceptions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LiteDocumentStore.IntegrationTests;

/// <summary>
/// Regression tests for the SQLite 3.54.1+ guard: the store must refuse an old library when a
/// connection is opened, instead of failing later on the first write with
/// <c>no such function: jsonb</c> or running on an engine with known CVEs.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqliteVersionGuardIntegrationTests
{
    private sealed record Doc(string Name, int Value);

    /// <summary>
    /// A factory whose connections report an arbitrary version. SQLite allows a user-defined
    /// function to override a built-in of the same name, which is the only way to exercise the
    /// too-old path without an actually-old native library.
    /// </summary>
    private sealed class VersionSpoofingConnectionFactory(string reportedVersion) : IConnectionFactory
    {
        private readonly DefaultConnectionFactory _inner = new();

        public SqliteConnection CreateConnection(DocumentStoreOptions options)
        {
            var connection = _inner.CreateConnection(options);
            Spoof(connection);
            return connection;
        }

        public async Task<SqliteConnection> CreateConnectionAsync(
            DocumentStoreOptions options,
            CancellationToken cancellationToken = default)
        {
            var connection = await _inner.CreateConnectionAsync(options, cancellationToken);
            Spoof(connection);
            return connection;
        }

        private void Spoof(SqliteConnection connection) =>
            connection.CreateFunction("sqlite_version", () => reportedVersion);
    }

    private static SqliteConnectionPool CreatePool(IConnectionFactory factory) =>
        new(DocumentStoreOptions.ForInMemory(), factory, NullLogger.Instance);

    [Fact]
    public async Task Pool_WithATooOldSqlite_ThrowsWhenTheConnectionIsOpened()
    {
        using var pool = CreatePool(new VersionSpoofingConnectionFactory("3.44.2"));

        var ex = await Assert.ThrowsAsync<UnsupportedSqliteVersionException>(() => pool.InitializeAsync());

        Assert.Equal("3.44.2", ex.ActualVersion);
        Assert.Equal(new Version(3, 54, 1), ex.MinimumVersion);

        // The rejected connection must not be counted or leaked into the idle bag.
        Assert.Equal(0, pool.ConnectionCount);
    }

    [Fact]
    public void Pool_WithATooOldSqlite_ThrowsOnTheSynchronousOpenPath()
    {
        using var pool = CreatePool(new VersionSpoofingConnectionFactory("3.44.2"));

        Assert.Throws<UnsupportedSqliteVersionException>(() => pool.Initialize());
        Assert.Equal(0, pool.ConnectionCount);
    }

    [Fact]
    public async Task Pool_WithATooOldSqlite_ReleasesTheSlotSoTheFailureIsNotAPoolLeak()
    {
        var options = DocumentStoreOptions.ForInMemory();
        options.MaxPoolSize = 1;

        using var pool = new SqliteConnectionPool(
            options, new VersionSpoofingConnectionFactory("3.44.2"), NullLogger.Instance);

        // Two attempts on a single-slot pool: the second can only run if the first handed its
        // slot back, and it must report the version rather than time out.
        await Assert.ThrowsAsync<UnsupportedSqliteVersionException>(() => pool.RentAsync().AsTask());

        var second = await Assert.ThrowsAsync<UnsupportedSqliteVersionException>(
            () => pool.RentAsync(TimeSpan.FromSeconds(5)).AsTask());

        Assert.Equal("3.44.2", second.ActualVersion);
    }

    [Fact]
    public async Task Pool_WithAnUnparsableVersion_Throws()
    {
        using var pool = CreatePool(new VersionSpoofingConnectionFactory("definitely not a version"));

        var ex = await Assert.ThrowsAsync<UnsupportedSqliteVersionException>(() => pool.InitializeAsync());

        Assert.Equal("definitely not a version", ex.ActualVersion);
    }

    [Fact]
    public async Task Store_OnTheBundledSqlite_OpensAndTheReportedVersionSupportsJsonb()
    {
        await using var store = await new DocumentStoreFactory().CreateAsync(DocumentStoreOptions.ForInMemory());
        await store.CreateTableAsync<Doc>();

        // The write itself is the guard's premise: it goes through jsonb().
        await store.UpsertAsync("a", new Doc("first", 1));
        Assert.Equal(new Doc("first", 1), await store.GetAsync<Doc>("a"));

        var reported = await store.ExecuteRawAsync(
            (connection, ct) => new SchemaIntrospector(connection).GetSqliteVersionAsync(ct));

        Assert.True(Version.Parse(reported) >= new Version(3, 45, 0), $"SQLite {reported} is too old for JSONB");
        Assert.True(await store.IsHealthyAsync());
    }

    [Fact]
    public async Task BundledEngine_IsTheDirectlyReferencedSQLitePackage()
    {
        // A raw SqliteConnection, so the guard never runs and this sees the engine the package
        // graph actually loads. At least 3.55.0 proves the direct `SQLite` reference wins over the
        // 3.53.4 SQLitePCLRaw.bundle_e_sqlite3 asks for, and that no older e_sqlite3 (such as
        // SQLitePCLRaw.lib.e_sqlite3, which stops at 3.53.3) came back; a later bump still passes.
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var reported = (string?)await command.ExecuteScalarAsync();

        Assert.True(Version.TryParse(reported, out var version), $"unparsable sqlite_version(): '{reported}'");
        Assert.True(version >= new Version(3, 55, 0),
            $"the loaded SQLite is {version}; expected the direct 3.55.0+ reference");
    }

    [Fact]
    public async Task IsHealthyAsync_WithATooOldSqlite_ReturnsFalseInsteadOfThrowing()
    {
        var options = DocumentStoreOptions.ForInMemory();
        options.MaxPoolSize = 1;

        // The store is built on a healthy factory so it can open at all, then the version is
        // spoofed on the connection it already holds — that is what the health check re-reads.
        // The spoof goes on through the factory's own record of the connection rather than
        // through ExecuteRawAsync, which would retire that connection before the check ran.
        var factory = new CapturingConnectionFactory();
        await using var store = await new DocumentStoreFactory(factory).CreateAsync(options);
        await store.CreateTableAsync<Doc>();

        factory.Last.CreateFunction("sqlite_version", () => "3.44.2");

        Assert.False(await store.IsHealthyAsync());
    }

    /// <summary>
    /// Hands out ordinary connections and keeps a reference to the last one, so a test can change
    /// session state on a pooled connection without going through <c>ExecuteRawAsync</c>.
    /// </summary>
    private sealed class CapturingConnectionFactory : IConnectionFactory
    {
        private readonly DefaultConnectionFactory _inner = new();

        public SqliteConnection Last { get; private set; } = null!;

        public SqliteConnection CreateConnection(DocumentStoreOptions options) =>
            Last = _inner.CreateConnection(options);

        public async Task<SqliteConnection> CreateConnectionAsync(
            DocumentStoreOptions options,
            CancellationToken cancellationToken = default) =>
            Last = await _inner.CreateConnectionAsync(options, cancellationToken);
    }
}
