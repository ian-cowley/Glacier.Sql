# Tutorial 01: Getting Started with Glacier.Sql

This tutorial walks you through setting up an embedded `Glacier.Sql` database in `.NET 10`, executing transactional T-SQL statements, and persisting table checkpoints to disk.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Step 1: Create a Console Project

```bash
dotnet new console -n SqlQuickstart
cd SqlQuickstart
dotnet add package Glacier.Sql
```

If developing against a local repository clone:

```bash
dotnet add reference ../Glacier.Sql/src/Glacier.Sql/Glacier.Sql.csproj
```

## Step 2: Initialize a Catalog and Run DDL/DML

`CatalogManager` manages metadata (`catalog.json`), per-table `.ipc` snapshots, and the CRC32 Write-Ahead Log (`glacier.wal`) inside your chosen directory:

```csharp
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;

using var catalog = new CatalogManager("./orders_db");
var engine = new SqlEngine(catalog);
var ctx = new ExecutionContext(catalog);

await engine.ExecuteAsync("""
    CREATE TABLE orders (
        order_id INT PRIMARY KEY,
        customer VARCHAR NOT NULL,
        total DOUBLE CHECK (total >= 0)
    );
    """, ctx);

await engine.ExecuteAsync("""
    BEGIN TRANSACTION;
    INSERT INTO orders VALUES (101, 'Ada', 149.50), (102, 'Linus', 89.00);
    COMMIT;
    """, ctx);
```

## Step 3: Query, Window Analytics, Prepared Statements & Checkpoint

Query the committed table using analytical window functions or prepared parameters, and flush dirty snapshots to `.ipc` files with `Checkpoint()`:

```csharp
ExecuteResult result = await engine.ExecuteAsync("""
    SELECT
        customer,
        total,
        RANK() OVER (ORDER BY total DESC) AS spend_rank,
        CASE WHEN total >= 100 THEN 'Priority' ELSE 'Standard' END AS tier
    FROM orders
    ORDER BY spend_rank ASC;
    """, ctx);

if (result.Success && result.DataFrame is not null)
{
    Console.WriteLine($"Matched {result.DataFrame.RowCount} row(s).");
    Console.WriteLine(result.DataFrame);
}

PreparedSqlStatement lookup = engine.Prepare("SELECT customer, total FROM orders WHERE total >= @minTotal;");
ExecuteResult highValue = await lookup.ExecuteAsync(ctx, new Dictionary<string, object?> { ["minTotal"] = 100.0 });

catalog.Checkpoint();
```

Run `dotnet run -c Release`, or run the bundled sample (`dotnet run --project samples/Glacier.Sql.Demo/Glacier.Sql.Demo.csproj -c Release`). Re-running against `./orders_db` reloads your checkpointed tables and replays any uncheckpointed committed WAL frames automatically.

## Next Steps

- Continue to [Tutorial 02: Glacier.Sql v2.0.0 Deep Dive](02_v2_deep_dive.md) for recursive CTEs, window frames, range joins, external Parquet/IPC scans, and WAL checkpointing.
- Read the [SQL & API Manual](../manual.md) for CTEs, window functions, set operations, range joins, direct Parquet/CSV/IPC file queries, views, and `AFTER` / `INSTEAD OF` triggers.
- Connect an AI client to `Glacier.Sql.Host` using the [MCP Server Setup](../mcp.md) guide.
- Check [Architecture](../architecture.md) to see how `QueryPlanner` lowers SQL ASTs into `Glacier.Polaris` `LazyFrame` graphs.
