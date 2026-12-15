![Glacier.Sql Banner](assets/banner.jpg)

# Glacier.Sql

[![CI](https://github.com/ian-cowley/Glacier.Sql/actions/workflows/publish-nuget.yml/badge.svg)](https://github.com/ian-cowley/Glacier.Sql/actions/workflows/publish-nuget.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Sql` lets you run transactional T-SQL queries directly inside a .NET 10+ process with no external database daemon or native C bindings. Store tables locally, enforce constraints and triggers, and query your data with familiar SQL syntax—or connect AI coding assistants straight to the built-in stdio MCP host (`Glacier.Sql.Host`).

Instead of stepping row by row through a volcano iterator, `SqlEngine` compiles queries via a span-based `SqlLexer` and Pratt `TSqlParser` straight into vectorized `Glacier.Polaris` `LazyFrame` pipelines. Mutations stage in `TableBufferPool` behind `AsyncReaderWriterLock`, log to a CRC32-verified Write-Ahead Log (`glacier.wal`), and checkpoint atomically to Apache Arrow IPC files.

![Glacier.Sql Overview](assets/overview.jpg)

## Quick Start

Install the package or clone and test the solution:

```bash
dotnet add package Glacier.Sql
```

Create a catalog, define a table with constraints, insert rows, and run a `SELECT` query:

```csharp
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;

using var catalog = new CatalogManager("./my_glacier_db");
var engine = new SqlEngine(catalog);
var context = new ExecutionContext(catalog);

await engine.ExecuteAsync("""
    CREATE TABLE customers (
        customer_id INT PRIMARY KEY,
        name VARCHAR NOT NULL,
        age INT CHECK (age >= 18)
    );
    """, context);

await engine.ExecuteAsync(
    "INSERT INTO customers VALUES (1, 'Alice', 30), (2, 'Bob', 24);",
    context);

ExecuteResult res = await engine.ExecuteAsync(
    "SELECT name, age FROM customers WHERE age >= 25 ORDER BY age DESC;",
    context);

Console.WriteLine($"Returned {res.DataFrame?.RowCount ?? 0} row(s).");
catalog.Checkpoint();
```

## Key Capabilities

| Area | Supported Features | Mechanics |
| :--- | :--- | :--- |
| **T-SQL Engine** | DDL, DML, `TOP`/`LIMIT`, `OFFSET`/`FETCH`, `DISTINCT`, `INNER`/`LEFT`/`RIGHT`/`FULL`/`CROSS JOIN`, inequality & range joins, `GROUP BY`, `HAVING`, `ORDER BY` | Cost-based inner-join reordering + predicate pushdown into `Glacier.Polaris` `LazyFrame` plans, plus hybrid equi/range join kernels |
| **Analytical SQL (v2.0)** | `WITH` & `WITH RECURSIVE` CTEs, window functions (`OVER (PARTITION BY ... ORDER BY ... ROWS/RANGE BETWEEN ...)`, `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, framed `SUM`/`AVG`/`MIN`/`MAX`/`COUNT`), `UNION`/`UNION ALL`/`INTERSECT`/`EXCEPT`, derived subqueries | Fixed-point CTE evaluator, deterministic partitioned window evaluator, and schema-harmonized set operations |
| **Expressions & Types** | `INT`, `BIGINT`, `FLOAT`, `BIT`, `VARCHAR`, `DATETIME`; `CASE WHEN`, `COALESCE`, `NULLIF`, `CAST`, `TRY_CAST`, `IIF`, `BETWEEN`, `LIKE`, `%` | Pure Polaris `Expr` compilation with columnar null-safe expression evaluation fallback |
| **Direct File & Prepared Queries** | `FROM 'path.parquet'` / `'path.csv'` / `'path.ipc'`, `SqlEngine.Prepare(...)`, named (`@p`/`$p`) & positional (`?`) parameters | `LazyFrame.ScanParquet` / `ScanCsv` projection & filter pushdown + immutable thread-safe `SqlParameterBinder` |
| **Integrity & Automation** | `PRIMARY KEY`, `UNIQUE`, `NOT NULL`, `CHECK`, views, `AFTER` / `INSTEAD OF` triggers | Virtual `inserted`/`deleted` DataFrames and recursive view expansion |
| **Subqueries** | Scalar subqueries, `IN` / `NOT IN` (3-valued `NULL`), correlated `EXISTS` / `NOT EXISTS` | Lowered to semi-/anti-join reductions in `QueryPlanner` |
| **ACID Durability** | `BEGIN TRANSACTION`, `COMMIT`, `ROLLBACK`, `INFORMATION_SCHEMA` | `TableBufferPool` staging + CRC32 `glacier.wal` + atomic `.ipc` checkpoints |
| **MCP Integration** | JSON-RPC stdio server via `Glacier.Sql.Host` (`--data-dir ./db`) | Exposes `execute_sql`, `list_tables`, and `get_table_schema` |

## Benchmarks

Measured in `Release` on Windows 11 with an AMD Ryzen AI 9 HX 370 (Zen 5, AVX-512):

| Pipeline Stage | Workload | Throughput | Latency | Allocation |
| :--- | :--- | ---: | ---: | ---: |
| `SqlLexer.Tokenize` | Simple `SELECT` | 802,675 ops/s | 1.25 us | 1,184.0 B/op |
| `SqlLexer.Tokenize` | v2.0 Analytical (`CTE+Window+CASE`) | 511,599 ops/s | 1.95 us | 7,016.0 B/op |
| `TSqlParser.Parse` | Simple `SELECT` AST | 885,206 ops/s | 1.13 us | 752.0 B/op |
| `TSqlParser.Parse` | v2.0 Analytical AST (`CTE+Window`) | 1,018,308 ops/s | 0.98 us | 2,864.0 B/op |
| `QueryPlanner.PlanQuery` | Plan v2.0 Cost-Reordered 3-Join | 87,302 ops/s | 11.45 us | 37,208.5 B/op |
| `SqlEngine.ExecuteAsync` | Exec v2.0 Prepared Statement (200 rows) | 55,887 ops/s | 17.89 us | 39,641.0 B/op |
| `SqlEngine.ExecuteAsync` | Exec v2.0 Window Partition+RunSum (200 rows) | 7,130 ops/s | 140.24 us | 246,608.1 B/op |

Reproduce with `dotnet run --project benchmarks/Glacier.Sql.Benchmarks/Glacier.Sql.Benchmarks.csproj -c Release`, or inspect all 20 measured operations in [Benchmarks](docs/benchmarks.md).

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — create tables, run transactions, and test crash-safe checkpoints
- [SQL & API Manual](docs/manual.md) — T-SQL syntax, CTEs, window functions, set operations, range joins, file queries, prepared statements, and C# API
- [Architecture](docs/architecture.md) — Pratt parser, cost-based `QueryPlanner`, window & set-op pipelines, `TableBufferPool`, WAL v2 recovery, and `AsyncReaderWriterLock`
- [MCP Server Setup](docs/mcp.md) — configure `Glacier.Sql.Host` for AI coding tools
- [v2.0.0 Upgrade Plan](docs/V2_UPGRADE_PLAN.md) — design architecture, cross-repo contracts, and verification gates
- [Benchmarks](docs/benchmarks.md) and [Changelog](CHANGELOG.md) — Release microbenchmarks and release history
- [Sample Demo](samples/Glacier.Sql.Demo/Glacier.Sql.Demo.csproj) — runnable `Glacier.Polaris` + T-SQL `GROUP BY` console example

## Part of the Glacier Ecosystem

`Glacier.Sql` layers a relational T-SQL interface over the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem), sharing columnar memory and file storage with neighboring libraries:

- [Glacier.Polaris](https://github.com/ian-cowley/Glacier.Polaris) — columnar DataFrame engine executing every compiled SQL plan
- [Glacier.Formats](https://github.com/ian-cowley/Glacier.Formats) — compact Arrow IPC format used for checkpointed table snapshots
- [Glacier.Storage](https://github.com/ian-cowley/Glacier.Storage) — unmanaged buffer pool and ALP floating-point storage kernel
- [Glacier.Notebook](https://github.com/ian-cowley/Glacier.Notebook) — interactive C# + SQL + Markdown notebook IDE with built-in SQL cells

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
