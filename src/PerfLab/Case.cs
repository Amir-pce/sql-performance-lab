namespace PerfLab;

/// <summary>
/// One experiment: a query that is slow for a named reason, the change that fixes it,
/// and the query afterwards. <see cref="Fast"/> is usually the same query — the fix is
/// an index, not a rewrite — but some cases need both.
/// </summary>
public record Case
{
    public required string Name { get; init; }

    /// <summary>What is actually wrong, in one line.</summary>
    public required string Problem { get; init; }

    /// <summary>What the fix is, in one line.</summary>
    public required string Fix { get; init; }

    /// <summary>
    /// DDL applied before the slow run. Only some cases need it: the implicit-conversion
    /// case has to have a usable index in place, because what it demonstrates is a query
    /// failing to use one that exists.
    /// </summary>
    public string? Setup { get; init; }

    public required string Slow { get; init; }

    /// <summary>DDL applied between the two runs. Null when the fix is a rewrite alone.</summary>
    public string? Change { get; init; }

    public required string Fast { get; init; }

    public static IReadOnlyList<Case> All =>
    [
        new()
        {
            Name = "Missing index",
            Problem = "Filtering on a column with no index. Every row is read to find a few hundred.",
            Fix = "A covering index on the filter column, including the columns the query returns.",
            Slow = """
                SELECT Id, Name, Country
                FROM dbo.Customers
                WHERE Reference = 'CUST-012345';
                """,
            Change = """
                CREATE INDEX IX_Customers_Reference
                    ON dbo.Customers (Reference)
                    INCLUDE (Name, Country);
                """,
            Fast = """
                SELECT Id, Name, Country
                FROM dbo.Customers
                WHERE Reference = 'CUST-012345';
                """
        },

        new()
        {
            Name = "Non-SARGable predicate",
            Problem = "Wrapping the indexed column in a function. The index cannot be seeked, only scanned.",
            Fix = "Rewrite as a half-open range so the column stays bare on the left of the comparison.",
            Slow = """
                SELECT COUNT(*)
                FROM dbo.Orders
                WHERE YEAR(PlacedOn) = 2026 AND MONTH(PlacedOn) = 8;
                """,
            Change = """
                CREATE INDEX IX_Orders_PlacedOn ON dbo.Orders (PlacedOn);
                """,
            Fast = """
                SELECT COUNT(*)
                FROM dbo.Orders
                WHERE PlacedOn >= '2026-08-01' AND PlacedOn < '2026-09-01';
                """
        },

        new()
        {
            Name = "Implicit conversion",
            Problem = "An nvarchar parameter against a varchar column. SQL Server converts the column, not the value, so the index is unusable.",
            Fix = "Declare the parameter as the column's own type. No schema change, no index change.",
            Setup = """
                CREATE INDEX IX_Customers_Reference
                    ON dbo.Customers (Reference)
                    INCLUDE (Name);
                """,
            Slow = """
                DECLARE @ref nvarchar(20) = N'CUST-023456';
                SELECT Id, Name FROM dbo.Customers WHERE Reference = @ref;
                """,
            Fast = """
                DECLARE @ref varchar(20) = 'CUST-023456';
                SELECT Id, Name FROM dbo.Customers WHERE Reference = @ref;
                """
        },

        new()
        {
            Name = "Sort without a supporting index",
            Problem = "Newest-first inside a filter, with nothing to read the order from. The server sorts the whole matching set to return 25 rows.",
            Fix = "A composite index in exactly the query's order: equality column first, then the sort column descending.",
            Slow = """
                SELECT TOP (25) Id, CustomerId, PlacedOn, Total
                FROM dbo.Orders
                WHERE Status = 2
                ORDER BY PlacedOn DESC;
                """,
            Change = """
                CREATE INDEX IX_Orders_Status_PlacedOn
                    ON dbo.Orders (Status, PlacedOn DESC)
                    INCLUDE (CustomerId, Total);
                """,
            Fast = """
                SELECT TOP (25) Id, CustomerId, PlacedOn, Total
                FROM dbo.Orders
                WHERE Status = 2
                ORDER BY PlacedOn DESC;
                """
        },

        // Kept in deliberately, and it is the most useful case here: the "fix" makes the
        // query slower. Left as a counter-example rather than tuned until it looked good.
        new()
        {
            Name = "Aggregate — where the fix backfires",
            Problem = "Summing over 40% of a wide table. The obvious answer is a narrow covering index.",
            Fix = "Adding it cuts logical reads to a fifth — and makes the query several times slower. See the README.",
            Slow = """
                SELECT SUM(Quantity * UnitPrice)
                FROM dbo.OrderLines
                WHERE Quantity >= 4;
                """,
            Change = """
                CREATE INDEX IX_OrderLines_Quantity
                    ON dbo.OrderLines (Quantity)
                    INCLUDE (UnitPrice);
                """,
            Fast = """
                SELECT SUM(Quantity * UnitPrice)
                FROM dbo.OrderLines
                WHERE Quantity >= 4;
                """
        }
    ];
}
