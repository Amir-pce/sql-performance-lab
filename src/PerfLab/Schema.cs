namespace PerfLab;

/// <summary>
/// Builds the test database: a small order system with enough rows that a bad plan
/// is actually slow. Everything is set-based — seeding a million rows one INSERT at
/// a time would itself take longer than the experiments.
/// </summary>
public static class Schema
{
    public const int Customers  = 40_000;
    public const int Orders     = 400_000;
    public const int OrderLines = 1_600_000;

    /// <summary>
    /// Drops every non-clustered index, leaving only the primary keys.
    ///
    /// Run between cases so each one starts from the same state. Without it a case
    /// measures indexes an earlier case happened to create: the sort case looked
    /// instant because the non-SARGable case had already built an index on PlacedOn
    /// that the optimiser could walk backwards.
    /// </summary>
    public const string DropAddedIndexes = """
        DECLARE @sql nvarchar(max) = N'';

        SELECT @sql = @sql + N'DROP INDEX ' + QUOTENAME(i.name)
                            + N' ON ' + QUOTENAME(SCHEMA_NAME(t.schema_id))
                            + N'.' + QUOTENAME(t.name) + N';' + CHAR(10)
        FROM sys.indexes i
        JOIN sys.tables  t ON t.object_id = i.object_id
        WHERE i.type_desc = 'NONCLUSTERED'
          AND i.is_primary_key = 0
          AND t.name IN ('Customers', 'Orders', 'OrderLines');

        IF @sql <> N'' EXEC sp_executesql @sql;
        """;

    public static string CreateAndSeed => $"""
        SET NOCOUNT ON;

        DROP TABLE IF EXISTS dbo.OrderLines;
        DROP TABLE IF EXISTS dbo.Orders;
        DROP TABLE IF EXISTS dbo.Customers;

        CREATE TABLE dbo.Customers (
            Id           int            NOT NULL IDENTITY PRIMARY KEY,
            Name         nvarchar(120)  NOT NULL,
            -- varchar, not nvarchar. The implicit-conversion case depends on this,
            -- and it mirrors the older schemas this pattern actually shows up in.
            Reference    varchar(20)    NOT NULL,
            Country      char(2)        NOT NULL,
            RegisteredOn datetime2      NOT NULL
        );

        CREATE TABLE dbo.Orders (
            Id         int       NOT NULL IDENTITY PRIMARY KEY,
            CustomerId int       NOT NULL REFERENCES dbo.Customers(Id),
            PlacedOn   datetime2 NOT NULL,
            Status     tinyint   NOT NULL,
            Total      decimal(12,2) NOT NULL
        );

        CREATE TABLE dbo.OrderLines (
            Id        int NOT NULL IDENTITY PRIMARY KEY,
            OrderId   int NOT NULL REFERENCES dbo.Orders(Id),
            Sku       varchar(32) NOT NULL,
            Quantity  int NOT NULL,
            UnitPrice decimal(10,2) NOT NULL
        );

        -- A numbers table built from system columns: the standard trick for generating
        -- rows without a loop.
        WITH n AS (
            SELECT TOP ({OrderLines}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i
            FROM sys.all_columns a CROSS JOIN sys.all_columns b
        )
        SELECT i INTO #n FROM n;

        INSERT INTO dbo.Customers (Name, Reference, Country, RegisteredOn)
        SELECT
            CONCAT('Customer ', i),
            CONCAT('CUST-', RIGHT('00000' + CAST(i AS varchar(6)), 6)),
            CHOOSE(1 + (i % 6), 'DE', 'NL', 'SE', 'AE', 'PL', 'GB'),
            DATEADD(day, -(i % 2000), '2026-09-01')
        FROM #n WHERE i <= {Customers};

        INSERT INTO dbo.Orders (CustomerId, PlacedOn, Status, Total)
        SELECT
            1 + (i % {Customers}),
            DATEADD(minute, -(i % 1000000), '2026-09-01'),
            CAST(i % 4 AS tinyint),
            CAST(20 + (i % 900) AS decimal(12,2))
        FROM #n WHERE i <= {Orders};

        INSERT INTO dbo.OrderLines (OrderId, Sku, Quantity, UnitPrice)
        SELECT
            1 + (i % {Orders}),
            CONCAT('SKU-', RIGHT('0000' + CAST(i % 5000 AS varchar(5)), 5)),
            1 + (i % 5),
            CAST(5 + (i % 200) AS decimal(10,2))
        FROM #n;

        DROP TABLE #n;

        -- Statistics are what the optimiser plans from. Without this the first runs
        -- would measure a stale estimate rather than the pattern under test.
        UPDATE STATISTICS dbo.Customers  WITH FULLSCAN;
        UPDATE STATISTICS dbo.Orders     WITH FULLSCAN;
        UPDATE STATISTICS dbo.OrderLines WITH FULLSCAN;
        """;
}
