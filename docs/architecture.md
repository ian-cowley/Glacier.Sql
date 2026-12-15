# Glacier.Sql Architecture

`Glacier.Sql` is an embedded relational and analytical query engine compiled onto `Glacier.Polaris`. Queries flow through a span-based lexer, Pratt/recursive-descent parser, immutable parameter binder, and cost-aware `QueryPlanner` backed by an in-memory buffer pool and CRC32 Write-Ahead Log.

---

## End-to-End Execution Pipeline

```mermaid
%%{init: {'theme': 'base', 'themeVariables': {
  'background': '#0f1014',
  'primaryColor': '#181a20',
  'primaryTextColor': '#e5e7eb',
  'primaryBorderColor': '#06b6d4',
  'lineColor': '#8b93a3',
  'secondaryColor': '#131419',
  'tertiaryColor': '#1e2028',
  'fontFamily': 'Inter, Segoe UI, sans-serif'
}}}%%
flowchart TD
    Sql["SQL Script / PreparedSqlStatement / MCP Call"] --> Lexer["SqlLexer (Span Tokenizer)"]
    Lexer --> Parser["TSqlParser (Pratt + Recursive Descent AST)"]
    Parser --> Binder["SqlParameterBinder (@p / $p / ?)"]
    Binder --> Engine["SqlEngine (Tx, Constraints, Triggers)"]
    Engine -->|SELECT / CTE / SetOp| Planner["QueryPlanner v2"]
    Planner -->|WITH + RECURSIVE| Cte["CteScope Fixed-Point Evaluator"]
    Planner -->|Leaves| Sources["Catalog Tables + Views + Derived Tables + Parquet/CSV/IPC Scans"]
    Sources -->|Predicate & Projection Pushdown + Cost Reorder| Joins["Polaris Hash Joins + Hybrid Equi/Range/Inequality Joins"]
    Joins -->|GROUP BY / HAVING -> Window -> ORDER BY / OFFSET| Lazy["Polaris LazyFrame Graph + Columnar Evaluator"]
    Lazy -->|Vectorized SIMD Execution| Pool["TableBufferPool (CommittedSnapshot)"]
    Engine -->|INSERT / UPDATE / DELETE| Entry["TableBufferEntry Staging"]
    Entry -->|CRC32 Frames| Wal["WalWriter -> glacier.wal"]
    Pool -->|Checkpoint| Ipc["Atomic *.ipc Arrow Files"]
```

---

## Key Subsystems

### 1. Lexer, AST & Pratt Parser (`SqlLexer`, `TSqlParser`, `SqlAst`)

- `SqlLexer` tokenizes T-SQL identifiers, bracketed/quoted strings, numeric literals, comments, operators (including `%`), and parameter tokens (`@name`, `$name`, `?` when enabled via `Prepare` / parameterized `ExecuteAsync`).
- `TSqlParser` uses recursive descent for statements (`CREATE`/`ALTER`/`DROP`, `INSERT`/`UPDATE`/`DELETE`, `WITH` CTEs, `SELECT`, set operations `UNION`/`UNION ALL`/`INTERSECT`/`EXCEPT`, `BEGIN`/`COMMIT`/`ROLLBACK`, `VIEW`, `TRIGGER`) paired with precedence-climbing Pratt parsing for arithmetic, boolean, comparison, `CASE`, `CAST`/`TRY_CAST`, `BETWEEN`, `LIKE`, `IN`, `EXISTS`, and `OVER (...)` window specifications.

### 2. Prepared Statements & Parameter Binding (`PreparedSqlStatement`, `SqlParameterBinder`)

- `SqlEngine.Prepare(string)` tokenizes and parses a SQL statement once into an immutable `PreparedSqlStatement` containing extracted named and positional parameter metadata.
- On each execution, `SqlParameterBinder` produces a fresh rewritten AST substituting bound `SqlLiteral` values so concurrent threads can share one prepared statement safely without SQL injection risks.

### 3. Cost-Aware `QueryPlanner` (`QueryPlanner.*.cs`)

- **CTEs & Recursive Queries (`QueryPlanner.SetOpsAndCtes.cs`):** Evaluates non-recursive `WITH` chains in scoped order and runs `WITH [RECURSIVE]` fixed-point `UNION ALL` / `UNION` loops up to `OPTION (MAXRECURSION n)` / `ExecutionContext.MaxRecursionDepth`.
- **Leaf Sources & Direct File Queries:** Resolves catalog tables, views, derived subqueries in `FROM`/`JOIN`, and external `.parquet`, `.csv`, and `.ipc` files (subject to `ExecutionContext.AllowExternalFileQueries` and `ExternalFileBaseDirectory` guards) using `LazyFrame.ScanParquet`, `LazyFrame.ScanCsv`, and `TableStorage.ReadFromFile`.
- **Predicate Pushdown & Cost-Based Join Reordering (`QueryPlanner.Optimizer.cs`):** Partitions single-leaf `WHERE` conjuncts safely (respecting `LEFT`/`RIGHT`/`FULL` outer-join preservation boundaries), pushes projections into Parquet/CSV scans, and reorders connected `INNER JOIN` graphs based on live buffer-pool row counts and predicate selectivity (`QueryPlanner.ExplainOptimizationPlan`).
- **Equi, Hybrid & Range Joins (`QueryPlanner.Joins.cs`):** Delegates pure equality joins to Polaris hash joins, accelerates range/inequality joins (`<`, `<=`, `>`, `>=`, `BETWEEN`) with binary-search range sweeps, and preserves unmatched rows across `INNER`, `LEFT`, `RIGHT`, and `FULL OUTER` joins.
- **Window Functions & Columnar Expressions (`QueryPlanner.Windows.cs`, `QueryPlanner.ColumnarEval.cs`):** Evaluates `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, and framed/running `SUM`/`AVG`/`MIN`/`MAX`/`COUNT` over `PARTITION BY` (`NULL == NULL`), `ORDER BY`, and `ROWS`/`RANGE BETWEEN` frames (returning `0` for `COUNT` and `NULL` for other aggregates on empty frames). Evaluates `CASE`, `COALESCE`, `NULLIF`, `CAST`, `TRY_CAST`, `IIF`, `LIKE`, and `%` with full `ValidityMask` NULL propagation while keeping pure predicates in Polaris `Expr`.

### 4. Buffer Pool, WAL & Async Concurrency (`TableBufferPool`, `glacier.wal`, `AsyncReaderWriterLock`)

- `TableBufferPool` loads Arrow `.ipc` snapshots on demand into `TableBufferEntry` instances tracked by `Guid TableId`, keeping `CommittedSnapshot` isolated from active transactional mutations.
- `WalWriter` / `WalReader` protect `glacier.wal` frames with IEEE 802.3 CRC32 checksums and fail-closed startup recovery.
- `AsyncReaderWriterLock` provides deadlock-free queue-ordered async locking across `await` boundaries, with canonical alphabetical multi-table lock ordering and read-only lock skipping for CTEs and external file sources.
