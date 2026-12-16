# Tutorial 02: Glacier.Sql v2.0.0 Deep Dive

`Glacier.Sql` `2.0.0` compiles T-SQL queries directly onto `Glacier.Polaris` columnar `LazyFrame` execution graphs while backing ACID mutations with per-table `AsyncReaderWriterLock` isolation and a CRC32-checked Write-Ahead Log (`glacier.wal`). This guide walks through window analytics, recursive CTEs, inequality joins, external file scans, prepared statements, and transaction recovery.

## 1. Recursive CTEs, Window Frames, and Range Joins

`QueryPlanner` evaluates `WITH RECURSIVE` CTEs up to `ExecutionContext.MaxRecursionDepth` (default `100`, overridden per query via `OPTION (MAXRECURSION n)`), full `OVER (PARTITION BY ... ORDER BY ... ROWS BETWEEN ...)` window frames, and inequality or `BETWEEN` range joins without dropping to row-by-row loops.

```csharp
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;

using var catalog = new CatalogManager("./analytics_db");
var engine = new SqlEngine(catalog);
var ctx = new ExecutionContext(catalog) { MaxRecursionDepth = 64 };

await engine.ExecuteAsync("""
    CREATE TABLE salaries (emp VARCHAR NOT NULL, dept VARCHAR NOT NULL, pay INT);
    CREATE TABLE bands (band VARCHAR PRIMARY KEY, min_pay INT, max_pay INT);
    INSERT INTO salaries VALUES ('Ada', 'Core', 140), ('Linus', 'Core', 165), ('Grace', 'Data', 155);
    INSERT INTO bands VALUES ('L4', 120, 149), ('L5', 150, 180);
    """, ctx);

ExecuteResult ranked = await engine.ExecuteAsync("""
    SELECT
        s.emp,
        s.dept,
        b.band,
        DENSE_RANK() OVER (PARTITION BY s.dept ORDER BY s.pay DESC) AS dept_rank,
        SUM(s.pay) OVER (PARTITION BY s.dept ORDER BY s.pay DESC
            ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_pay
    FROM salaries s
    LEFT JOIN bands b ON s.pay BETWEEN b.min_pay AND b.max_pay
    ORDER BY s.dept ASC, dept_rank ASC;
    """, ctx);
```

Set operations (`UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT`) promote numeric types automatically (`INT` -> `BIGINT` -> `FLOAT`) and treat SQL `NULL == NULL` as equal during `DISTINCT` and `PARTITION BY` grouping—the one corner where SQL decides two unknowns are suddenly identical.

## 2. Direct Parquet, IPC, and CSV Queries with Path Sandboxing

Query external `.parquet`, `.ipc`, and `.csv` files inline via `FROM './path.parquet'` or `READ_PARQUET('...')` without importing them into `CatalogManager` first. When hosting untrusted SQL (such as an MCP server), set `ExecutionContext.ExternalFileBaseDirectory` or disable external scans completely.

```csharp
var restrictedCtx = new ExecutionContext(catalog)
{
    AllowExternalFileQueries = true,
    ExternalFileBaseDirectory = Path.GetFullPath("./approved_exports")
};

ExecuteResult fileScan = await engine.ExecuteAsync("""
    SELECT region, SUM(amount) AS total
    FROM READ_PARQUET('./approved_exports/q4_orders.parquet')
    GROUP BY region
    HAVING SUM(amount) > 1000;
    """, restrictedCtx);
```

## 3. Prepared Statements, Parameters, and Diagnostics

Use `engine.Prepare(sql)` for recurring parameterized lookups so lexer and AST parsing run once up front. Both `@name`/`$name` dictionaries and positional `?` arguments bind safely without string concatenation.

```csharp
using Glacier.Sql.Diagnostics;

GlacierSqlDiagnostics.SetLogger(new ConsoleGlacierLogger(LogLevel.Warning));

PreparedSqlStatement lookup = engine.Prepare(
    "SELECT emp, pay FROM salaries WHERE dept = @dept AND TRY_CAST(pay AS FLOAT) >= @minPay;");

ExecuteResult coreHigh = await lookup.ExecuteAsync(ctx, new Dictionary<string, object?>
{
    ["dept"] = "Core",
    ["minPay"] = 150.0
});
```

Diagnostics default to `NullGlacierLogger`, keeping hot paths silent until you attach a `ConsoleGlacierLogger` or `DelegateGlacierLogger`.

## 4. Transactions, Triggers, and WAL Checkpointing

Wrap multi-table writes in `BEGIN TRANSACTION` / `COMMIT` / `ROLLBACK`. Committed transactions stay durable in `glacier.wal` immediately; `catalog.Checkpoint()` (or `await engine.CheckpointAsync()`) flushes dirty `TableBufferPool` snapshots to `.ipc` files and truncates old WAL frames. `AFTER` and `INSTEAD OF` triggers see `inserted` and `deleted` virtual tables inside the active transaction scope.

## 5. Debugging Pitfalls

- **Unbounded `WITH RECURSIVE` loops:** Cycles in parent-child data stop cleanly with an error once depth hits `MaxRecursionDepth`; inspect the join predicate before bumping `OPTION (MAXRECURSION ...)`.
- **`CAST` vs `TRY_CAST` on dirty CSV/VARCHAR columns:** `CAST('n/a' AS INT)` aborts the statement, while `TRY_CAST('n/a' AS INT)` yields `NULL` cleanly.
- **External file path rejections:** When `ExternalFileBaseDirectory` is set, relative paths resolve against that root and traversal outside it fails by design.
- **Forgetting `using var catalog`:** Leaving `CatalogManager` undisposed skips buffer-pool cleanup and holds file handles open on `glacier.wal` under Windows.

## Next Step

Run the full `Glacier.Sql` Release suite and check zero analyzer warnings:

```powershell
dotnet test Glacier.Sql.slnx -c Release -p:NuGetAudit=false
```
