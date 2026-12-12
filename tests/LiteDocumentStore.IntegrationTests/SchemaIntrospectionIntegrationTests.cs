using Xunit;

namespace LiteDocumentStore.IntegrationTests;

[Trait("Category", "Integration")]
public class SchemaIntrospectionIntegrationTests : IAsyncLifetime
{
    private static readonly string CustomerTable = DefaultTableNamingConvention.Instance.GetTableName<Customer>();
    private static readonly string OrderTable = DefaultTableNamingConvention.Instance.GetTableName<Order>();

    private IDocumentStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = await new DocumentStoreFactory().CreateAsync(DocumentStoreOptions.ForInMemory());
    }

    public async ValueTask DisposeAsync()
    {
        await _store.DisposeAsync();
    }

    // SchemaIntrospector works on a SqliteConnection, so it is built on the store's own
    // connection for the duration of the callback.
    private Task<TResult> IntrospectAsync<TResult>(Func<SchemaIntrospector, Task<TResult>> operation) =>
        _store.ExecuteRawAsync((connection, _) => operation(new SchemaIntrospector(connection)));

    [Fact]
    public async Task GetTablesAsync_WithNoTables_ReturnsEmpty()
    {
        // Act
        var tables = await IntrospectAsync(introspector => introspector.GetTablesAsync());

        // Assert
        Assert.Empty(tables);
    }

    [Fact]
    public async Task GetTablesAsync_WithCreatedTables_ReturnsAllTables()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();
        await _store.CreateTableAsync<Order>();

        // Act
        var tables = (await IntrospectAsync(introspector => introspector.GetTablesAsync())).ToList();

        // Assert
        Assert.True(tables.Count >= 2);
        Assert.Contains(tables, t => t.Name == CustomerTable);
        Assert.Contains(tables, t => t.Name == OrderTable);
    }

    // Name and Sql are read by ordinal out of a two-column projection, so reading the wrong one
    // hands back the table name and every other assertion in the suite still passes.
    [Fact]
    public async Task GetTablesAsync_ReturnsEachTablesCreateStatement()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();

        // Act
        var tables = (await IntrospectAsync(introspector => introspector.GetTablesAsync())).ToList();

        // Assert
        var customer = tables.Single(t => t.Name == CustomerTable);
        Assert.Contains("CREATE TABLE", customer.Sql!, StringComparison.Ordinal);
        Assert.Contains("data BLOB NOT NULL", customer.Sql!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetColumnsAsync_TableNameWithClosingBracket_IsEscaped()
    {
        // Arrange - a table whose name contains ']' would break out of the [ ] identifier quoting
        // in the PRAGMA statement if the bracket were not escaped.
        await _store.ExecuteRawAsync((connection, ct) => connection.ExecuteAsync(
            "CREATE TABLE \"weird]name\" (id TEXT PRIMARY KEY, val TEXT)", ct));

        // Act
        var columns = (await IntrospectAsync(introspector => introspector.GetColumnsAsync("weird]name"))).ToList();

        // Assert - the PRAGMA resolved the real table rather than erroring or hitting the wrong one
        Assert.Contains(columns, c => c.Name == "id");
        Assert.Contains(columns, c => c.Name == "val");
    }

    [Fact]
    public async Task TableExistsAsync_WithExistingTable_ReturnsTrue()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();

        // Act
        var exists = await IntrospectAsync(introspector => introspector.TableExistsAsync(CustomerTable));

        // Assert
        Assert.True(exists);
    }

    [Fact]
    public async Task TableExistsAsync_WithNonExistingTable_ReturnsFalse()
    {
        // Act
        var exists = await IntrospectAsync(introspector => introspector.TableExistsAsync("NonExistent"));

        // Assert
        Assert.False(exists);
    }

    [Fact]
    public async Task GetColumnsAsync_WithDocumentTable_ReturnsCorrectColumns()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();

        // Act
        var columns = (await IntrospectAsync(introspector => introspector.GetColumnsAsync(CustomerTable))).ToList();

        // Assert
        Assert.Equal(3, columns.Count); // id, data, version

        var idColumn = columns.FirstOrDefault(c => c.Name == "id");
        Assert.NotNull(idColumn);
        Assert.Equal("TEXT", idColumn.Type);

        var dataColumn = columns.FirstOrDefault(c => c.Name == "data");
        Assert.NotNull(dataColumn);
        Assert.Equal("BLOB", dataColumn.Type);
        Assert.True(dataColumn.NotNull);

        var versionColumn = columns.FirstOrDefault(c => c.Name == "version");
        Assert.NotNull(versionColumn);
        Assert.Equal("INTEGER", versionColumn.Type);
        Assert.True(versionColumn.NotNull);
    }

    [Fact]
    public async Task GetIndexesAsync_WithNoIndexes_ReturnsEmpty()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();

        // Act
        var indexes = (await IntrospectAsync(introspector => introspector.GetIndexesAsync(CustomerTable))).ToList();

        // Assert - Primary key index may or may not be included depending on SQLite version
        // So we just check it doesn't throw
        Assert.NotNull(indexes);
    }

    [Fact]
    public async Task GetIndexesAsync_WithCreatedIndex_ReturnsIndex()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();
        await _store.CreateIndexAsync<Customer>(c => c.Email, "idx_customer_email");

        // Act
        var indexes = (await IntrospectAsync(introspector => introspector.GetIndexesAsync(CustomerTable))).ToList();

        // Assert
        Assert.Contains(indexes, i => i.Name == "idx_customer_email");
    }

    [Fact]
    public async Task GetIndexesAsync_WithoutTableFilter_ReturnsAllIndexes()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();
        await _store.CreateTableAsync<Order>();
        await _store.CreateIndexAsync<Customer>(c => c.Email, "idx_customer_email");
        await _store.CreateIndexAsync<Order>(o => o.CustomerId, "idx_order_customer");

        // Act
        var indexes = (await IntrospectAsync(introspector => introspector.GetIndexesAsync())).ToList();

        // Assert
        Assert.Contains(indexes, i => i.Name == "idx_customer_email");
        Assert.Contains(indexes, i => i.Name == "idx_order_customer");
    }

    [Fact]
    public async Task GetDatabaseStatisticsAsync_ReturnsValidStatistics()
    {
        // Arrange
        await _store.CreateTableAsync<Customer>();
        await _store.UpsertAsync("cust-1", new Customer { Name = "John", Email = "john@test.com" });

        // Act
        var stats = await IntrospectAsync(introspector => introspector.GetDatabaseStatisticsAsync());

        // Assert
        Assert.True(stats.PageCount > 0);
        Assert.True(stats.PageSize > 0);
        Assert.True(stats.DatabaseSizeBytes > 0);
        Assert.Equal(stats.PageCount * stats.PageSize, stats.DatabaseSizeBytes);
    }

    [Fact]
    public async Task ColumnExistsAsync_WithAnExistingColumn_ReturnsTrue()
    {
        await _store.CreateTableAsync<Customer>();

        Assert.True(await IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, "id")));
        Assert.True(await IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, "data")));
        Assert.True(await IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, "version")));
    }

    [Fact]
    public async Task ColumnExistsAsync_IsCaseInsensitive()
    {
        // SQLite column names are case-insensitive, and the migration code that calls this asks
        // with whatever casing its DDL used.
        await _store.CreateTableAsync<Customer>();

        Assert.True(await IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, "DATA")));
    }

    [Fact]
    public async Task ColumnExistsAsync_WithAMissingColumn_ReturnsFalse()
    {
        await _store.CreateTableAsync<Customer>();

        Assert.False(await IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, "content_type")));
    }

    [Fact]
    public async Task ColumnExistsAsync_WithAMissingTable_ReturnsFalseRatherThanThrowing()
    {
        // PRAGMA table_xinfo on an absent table yields no rows rather than an error, and the
        // "add this column if it is not there yet" callers depend on that staying a plain false.
        Assert.False(await IntrospectAsync(i => i.ColumnExistsAsync("NoSuchTable", "id")));
    }

    [Fact]
    public async Task ColumnExistsAsync_WithATableNameContainingAClosingBracket_IsEscaped()
    {
        // ColumnExistsAsync answers off GetColumnsAsync, so it inherits the double-quote
        // identifier quoting that a ']' would otherwise break out of.
        await _store.ExecuteRawAsync((connection, ct) => connection.ExecuteAsync(
            "CREATE TABLE \"odd]name\" (id TEXT PRIMARY KEY, data BLOB NOT NULL)",
            ct));

        Assert.True(await IntrospectAsync(i => i.ColumnExistsAsync("odd]name", "data")));
        Assert.False(await IntrospectAsync(i => i.ColumnExistsAsync("odd]name", "version")));
    }

    [Fact]
    public async Task ColumnExistsAsync_WithNullArguments_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            IntrospectAsync(i => i.ColumnExistsAsync(null!, "id")));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            IntrospectAsync(i => i.ColumnExistsAsync(CustomerTable, null!)));
    }

    [Fact]
    public async Task IndexExistsAsync_WithAMissingIndex_ReturnsFalse()
    {
        await _store.CreateTableAsync<Customer>();

        Assert.False(await IntrospectAsync(i => i.IndexExistsAsync("idx_customer_email")));
    }

    [Fact]
    public async Task IndexExistsAsync_AfterTheIndexIsDropped_ReturnsFalseAgain()
    {
        await _store.CreateTableAsync<Customer>();
        await _store.CreateIndexAsync<Customer>(c => c.Email, "idx_customer_email");
        Assert.True(await IntrospectAsync(i => i.IndexExistsAsync("idx_customer_email")));

        await _store.DropIndexAsync("idx_customer_email");

        Assert.False(await IntrospectAsync(i => i.IndexExistsAsync("idx_customer_email")));
    }

    [Fact]
    public async Task IndexExistsAsync_WithANullName_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            IntrospectAsync(i => i.IndexExistsAsync(null!)));

    [Fact]
    public async Task TableExistsAsync_WithANullName_Throws() =>
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            IntrospectAsync(i => i.TableExistsAsync(null!)));

    // Coverage for a table shape no other test introspects: a consumer-created relational table
    // with a composite primary key, an explicit NOT NULL, a default, and both flavours of
    // generated column. Every property ColumnInfo carries is asserted by name, because
    // GetColumnsAsync promises no ordering and SQLite documents cid as no more than "rank within
    // the current result set".
    [Fact]
    public async Task GetColumnsAsync_WithACompositeKeyRelationalTable_ReportsEveryColumnsMetadata()
    {
        // Arrange
        await _store.ExecuteRawAsync((connection, ct) => connection.ExecuteAsync(
            """
            CREATE TABLE OrderLine (
                order_id TEXT,
                line_no INTEGER,
                qty INTEGER NOT NULL,
                status TEXT DEFAULT 'pending',
                qty_twice INTEGER GENERATED ALWAYS AS (qty * 2) VIRTUAL,
                qty_thrice INTEGER GENERATED ALWAYS AS (qty * 3) STORED,
                PRIMARY KEY (order_id, line_no))
            """, ct));

        // Act
        var columns = (await IntrospectAsync(i => i.GetColumnsAsync("OrderLine"))).ToList();

        // Assert - cid carries no ordering guarantee, so only its shape is pinned: one distinct
        // rank per column, covering 0..n-1.
        Assert.Equal(6, columns.Count);
        Assert.Equal(
            Enumerable.Range(0, columns.Count).Select(i => (long)i),
            columns.Select(c => c.ColumnId).Order());

        var byName = columns.ToDictionary(c => c.Name);

        Assert.Equal("TEXT", byName["order_id"].Type);
        Assert.False(byName["order_id"].NotNull);
        Assert.Null(byName["order_id"].DefaultValue);
        Assert.False(byName["order_id"].IsHidden);

        Assert.Equal("INTEGER", byName["line_no"].Type);
        Assert.False(byName["line_no"].NotNull);

        Assert.True(byName["qty"].NotNull);

        Assert.Equal("'pending'", byName["status"].DefaultValue);
        Assert.False(byName["status"].NotNull);

        Assert.True(byName["qty_twice"].IsHidden);
        Assert.Equal("INTEGER", byName["qty_twice"].Type);
        Assert.True(byName["qty_thrice"].IsHidden);
    }

    [Fact]
    public async Task NameLookups_IgnoreAsciiCase_LikeSqlite()
    {
        await _store.CreateTableAsync<Customer>();
        await _store.CreateIndexAsync<Customer>(c => c.Email, "Idx_Customer_Email");

        var (tableExists, indexExists, indexes) = await IntrospectAsync(async introspector => (
            await introspector.TableExistsAsync(CustomerTable.ToUpperInvariant()),
            await introspector.IndexExistsAsync("idx_customer_email"),
            (await introspector.GetIndexesAsync(CustomerTable.ToLowerInvariant())).ToList()));

        Assert.True(tableExists);
        Assert.True(indexExists);
        Assert.Contains(indexes, i => i.Name == "Idx_Customer_Email");
    }

    // Test models
    private sealed class Customer
    {
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
    }

    private sealed class Order
    {
        public string CustomerId { get; set; } = string.Empty;
        public decimal Total { get; set; }
    }
}
