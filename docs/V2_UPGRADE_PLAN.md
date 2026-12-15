# Glacier.Sql v2.0.0 Upgrade Plan

## 1. Executive Summary

`Glacier.Sql` (`v1.1.1`) provides an embedded, transactional T-SQL engine over `Glacier.Polaris` with a span-based lexer, Pratt expression parser, `AsyncReaderWriterLock` concurrency, CRC32 Write-Ahead Log (`glacier.wal`), Apache Arrow `.ipc` checkpoints, and a Native AOT stdio MCP host (`Glacier.Sql.Host`).

Version `2.0.0` expands `Glacier.Sql` into an analytical and general-purpose SQL query engine while maintaining **100% backward compatibility** with all `v1.1.1` public APIs (`SqlEngine`, `CatalogManager`, `ExecutionContext`, `ExecuteResult`, `SqlTransaction`, `SqlMcpServer`, `GlacierSqlDiagnostics`) and strict `.NET 10+` Native AOT compliance (`IsAotCompatible=true`, `EnableTrimAnalyzer=true`, `EnableAotAnalyzer=true`, zero `System.Reflection` anywhere in `src/`).

Key `v2.0.0` capabilities:
- **Common Table Expressions (CTEs):** `WITH` clauses, chained multiple CTEs, column-list aliasing (`WITH cte(a, b) AS (...)`), and `WITH [RECURSIVE]` fixed-point `UNION ALL` / `UNION` recursive CTEs with cycle/depth guards.
- **Window Functions:** `OVER (PARTITION BY ... ORDER BY ... ROWS/RANGE BETWEEN ...)` with `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, and running/framed `SUM`, `AVG`, `MIN`, `MAX`, `COUNT`.
- **Set Operations & Derived Tables:** `UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT` with SQL distinct/NULL semantics and branch type promotion, plus derived subqueries in `FROM (SELECT ...)` and `JOIN (SELECT ...)`.
- **Inequality & Range Joins + Rich Expressions:** Multi-predicate, inequality (`<`, `<=`, `>`, `>=`, `<>`), and range (`BETWEEN`) joins across `INNER`, `LEFT`, `RIGHT`, and `FULL OUTER`; searched & simple `CASE WHEN ... THEN ... ELSE ... END`, `COALESCE`, `NULLIF`, `CAST`, `TRY_CAST`, `IIF`, `BETWEEN`, `LIKE`, `%` modulo, `DISTINCT`, and `BIGINT`/`INT64` SQL support.
- **Direct External File Queries:** `SELECT ... FROM 'path.parquet'`, `'path.csv'`, and `'path.ipc'` (and joins against catalog tables or other files) backed by `Glacier.Polaris` `LazyFrame.ScanParquet`, `LazyFrame.ScanCsv`, and Arrow IPC readers.
- **Parameterized & Prepared Statements:** `@name`, `$name`, and positional `?` parameter binding via additive `SqlEngine.ExecuteAsync(..., parameters)` overloads and thread-safe `SqlEngine.Prepare(sql)` -> `PreparedSqlStatement`.
- **Cost-Based Join Reordering & Predicate Pushdown:** Cardinality-aware inner-join reordering and safe `WHERE` predicate + projection pushdown directly into `Glacier.Polaris` `LazyFrame` scans.

---

## 2. Current-State Audit (`v1.1.1`)

Verified against `Glacier.Sql` on branch `feat/v2-major-upgrade` (baseline `dotnet test Glacier.Sql.slnx -c Release -p:NuGetAudit=false`: **93/93 tests passing**, 0 failures, 0 skipped):

| Component | File & Verified Range | Current State & Gaps |
| :--- | :--- | :--- |
| **Project Files & CI** | `src/Glacier.Sql/Glacier.Sql.csproj` (`L1-31`)<br>`src/Glacier.Sql.Host/Glacier.Sql.Host.csproj` (`L1-24`)<br>`Directory.Packages.props` (`L1-21`)<br>`.github/workflows/publish-nuget.yml` (`L1-90`) | Version `1.1.1`; `IsAotCompatible=true` is set, but `EnableTrimAnalyzer` and `EnableAotAnalyzer` are not explicitly enabled in `.csproj`. `Glacier.Polaris` pinned at `1.2.7` (or local `ProjectReference`). CI builds, tests, audits, and packs `Glacier.Sql.csproj`. |
| **Lexer** | `src/Glacier.Sql/Parser/SqlLexer.cs` (`L1-497`) | Trie-based ASCII keyword matcher (`KeywordTrieRoot`). Missing tokens/keywords for `WITH`, `RECURSIVE`, `UNION`, `INTERSECT`, `EXCEPT`, `ALL`, `OVER`, `PARTITION`, `ROWS`, `RANGE`, `UNBOUNDED`, `PRECEDING`, `FOLLOWING`, `CURRENT`, `ROW`, `CASE`, `WHEN`, `THEN`, `ELSE`, `END`, `CAST`, `TRY_CAST`, `COALESCE`, `NULLIF`, `IIF`, `DISTINCT`, `BETWEEN`, `LIKE`, `BIGINT`, `LIMIT`, `OFFSET`, `FETCH`, `NEXT`, `ONLY`, `OPTION`, `MAXRECURSION`, `%` modulo, and `@param` / `$param` / `?` parameter tokens. |
| **AST** | `src/Glacier.Sql/Parser/SqlAst.cs` (`L1-404`) | `SelectStatement` (`L86-98`) supports `Top`, `Projections`, `From`, `Joins`, `Where`, `GroupBy`, `Having`, `OrderBy`. No CTE list, no `IsDistinct`, no set-op chain, no `Offset`/`Fetch`, no `SqlDerivedTableSource` or `SqlFileTableSource`, no `SqlWindowExpression`/`SqlWindowSpec`/`SqlWindowFrame`, no `SqlCaseExpression`, `SqlCastExpression`, `SqlBetweenExpression`, `SqlLikeExpression`, or `SqlParameterExpression`. |
| **Parser** | `src/Glacier.Sql/Parser/TSqlParser.cs` (`L1-382`)<br>`TSqlParser.Dml.cs` (`L1-289`)<br>`TSqlParser.Expressions.cs` (`L1-227`) | Recursive descent + Pratt expression parser. `ParseTableRef` (`TSqlParser.Dml.cs:L268-287`) only accepts bare `Identifier[.Identifier]` table names. No `WITH` prefix on `SELECT`/`INSERT...SELECT`, no set operations, no `OVER (...)`, no `CASE`, no `CAST`/`TRY_CAST`, no `DISTINCT`, no `BETWEEN`/`LIKE`, no parameter tokens. |
| **Query Planner** | `src/Glacier.Sql/Engine/QueryPlanner.cs` (`L1-1097`)<br>`QueryPlanner.Analysis.cs` (`L1-901`)<br>`QueryPlanner.Expressions.cs` (`L1-881`) | `PlanQueryAsync` (`L57-60`) throws `NotSupportedException` if `From` is not `SqlTableSource`. Join loop (`L74-80`, `L117-125`) throws `NotSupportedException` if `join.Table` is not `SqlTableSource` or `join.On` is not a single `col = col` equality predicate. Evaluates joins strictly in textual order with no predicate pushdown before joins, no cost-based join reordering, no CTEs, no set ops, and no window execution. |
| **Engine & Concurrency** | `src/Glacier.Sql/Engine/SqlEngine.cs` (`L328-429`)<br>`SqlEngine.ExecutionSupport.cs` (`L411-745`)<br>`SqlEngine.Dml.cs` (`L1-810`) | `ExecuteAsync(sql, context)` only; no parameter dictionary or `PreparedSqlStatement`. `CollectSelectLockRequests` (`L649-697`) assumes table sources are `SqlTableSource`. `ConvertValue`/`CreateNullSeries`/`ConvertSeries` lack `BIGINT` (`Int64Series`) mapping. |
| **MCP Host** | `src/Glacier.Sql.Host/Mcp/SqlMcpServer.cs` (`L1-599`)<br>`src/Glacier.Sql.Host/Program.cs` (`L1-115`) | `SqlMcpServer.cs:L5, L123-135` imports `System.Reflection` and calls `GetCustomAttribute<AssemblyInformationalVersionAttribute>()`. Removing this yields **zero `System.Reflection` across all of `src/`**. |
| **Benchmarks & Tests** | `benchmarks/Glacier.Sql.Benchmarks/`<br>`tests/Glacier.Sql.Tests/` | Microbenchmarks cover lexer, parser, and simple/join/agg planning. Tests cover 93 cases across `SqlEngineTests`, `SqlHostTests`, `DiagnosticsTests`, `WalAndBufferPoolTests`, `HardeningVerificationTests`, `RemediationVerificationTests`, `AdversarialStressTests`, and `ChallengerSqlStressTests`. |

---

## 3. Target Architecture (`v2.0.0`)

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
    Sql["SQL Text / PreparedSqlStatement + Parameters"] --> Lexer["SqlLexer (V2 Keywords, @/$/? Params, %)"]
    Lexer --> Parser["TSqlParser (CTEs, SetOps, Windows, Derived/File Sources, CASE/CAST)"]
    Parser --> Binder["SqlParameterBinder (Immutable AST Rewriter)"]
    Binder --> Engine["SqlEngine (Tx, Constraints, Triggers, Lock Collector)"]
    Engine -->|SELECT / CTE / SetOp| Planner["QueryPlanner v2"]
    Planner -->|1. Scope & Bind| CteExec["CTE & Recursive Fixed-Point Evaluator"]
    Planner -->|2. Leaf Sources| Sources["Catalog Tables + Views + Derived Subqueries + Parquet/CSV/IPC Scans"]
    Planner -->|3. Cost Optimizer| Opt["Predicate Pushdown + Cost-Based Inner Join Reordering"]
    Opt -->|4. Join Pipeline| Joins["Polaris Hash Joins + Hybrid Equi/Range/Inequality Join Operator"]
    Joins -->|5. Analytics| Analytics["GROUP BY / HAVING -> Window Operator (PARTITION/ORDER/FRAME) -> DISTINCT / ORDER BY / TOP / OFFSET"]
    Analytics -->|6. Set Operations| SetOps["UNION / UNION ALL / INTERSECT / EXCEPT"]
    SetOps -->|7. Vectorized Execution| Polaris["Glacier.Polaris LazyFrame & QueryOptimizer"]
```

### Design Invariants
1. **100% Backward Compatibility:** Existing `v1.1.1` constructors, methods, properties, AST types (`SelectStatement`, `SqlTableSource`, `SqlJoin`, etc.), `CatalogManager`, `ExecutionContext`, `ExecuteResult`, and `SqlMcpServer` tool contracts remain unchanged.
2. **Native AOT & Trimming Safety:** Both `Glacier.Sql` and `Glacier.Sql.Host` set `<IsAotCompatible>true</IsAotCompatible>`, `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>`, and `<EnableAotAnalyzer>true</EnableAotAnalyzer>`, with **zero `System.Reflection`** in `src/` and zero unannotated `RequiresDynamicCode`/`RequiresUnreferencedCode` paths.
3. **Immutable Prepared Plans:** `PreparedSqlStatement` caches the parsed AST and parameter metadata once; binding parameters creates a lightweight rewritten statement/expression tree so concurrent callers never mutate shared AST state.

---

## 4. Prioritized Implementation Workstreams

### P0: Core Lexer, Parser & Expression Completeness
1. **Lexer & Token Extensions (`src/Glacier.Sql/Parser/SqlLexer.cs`):**
   - Add keywords to `KeywordTrieRoot`: `WITH`, `RECURSIVE`, `UNION`, `INTERSECT`, `EXCEPT`, `ALL`, `OVER`, `PARTITION`, `ROWS`, `RANGE`, `UNBOUNDED`, `PRECEDING`, `FOLLOWING`, `CURRENT`, `ROW`, `CASE`, `WHEN`, `THEN`, `ELSE`, `END`, `CAST`, `TRY_CAST`, `COALESCE`, `NULLIF`, `IIF`, `DISTINCT`, `BETWEEN`, `LIKE`, `ESCAPE`, `BIGINT`, `INT64`, `LIMIT`, `OFFSET`, `FETCH`, `NEXT`, `ONLY`, `OPTION`, `MAXRECURSION`.
   - Support `%` (`TokenType.Modulo`), `@ident` / `$ident` (`TokenType.Parameter`), and `?` (`TokenType.PositionalParameter`).
   - Preserve `SqlLexer.IsKeyword` behavior for existing callers and `ReconstructSqlFromTokens` identifier bracketing.
2. **AST Extensions (`src/Glacier.Sql/Parser/SqlAst.cs`):**
   - `CteDefinition(string Name, List<string>? ColumnNames, SelectStatement Query, bool IsRecursive)`
   - `SetOperationKind` (`Union`, `UnionAll`, `Intersect`, `Except`) + `SetOperationClause(SetOperationKind Kind, SelectStatement Right)`
   - Extend `SelectStatement` (keeping parameterless constructor and existing properties intact): `WithCtes`, `IsRecursiveWith`, `MaxRecursion`, `IsDistinct`, `SetOperations`, `Offset`, `Fetch` (plus `LIMIT` alias alongside `TOP`).
   - New `SqlTableRef` subclasses:
     - `SqlDerivedTableSource(SelectStatement Subquery, string? Alias)`
     - `SqlFileTableSource(string FilePath, string Format, string? Alias)` (supports `'path.parquet'`, `'path.csv'`, `'path.ipc'`, and `READ_PARQUET('...')` / `READ_CSV('...')` / `READ_IPC('...')`)
   - New `SqlExpression` subclasses:
     - `SqlCaseExpression(SqlExpression? InputExpression, List<SqlCaseWhen> WhenClauses, SqlExpression? ElseExpression)`
     - `SqlCastExpression(SqlExpression Expression, string TargetType, bool TryCast)`
     - `SqlBetweenExpression(SqlExpression Expression, SqlExpression Low, SqlExpression High, bool Negated)`
     - `SqlLikeExpression(SqlExpression Expression, SqlExpression Pattern, char? EscapeChar, bool Negated)`
     - `SqlParameterExpression(string Name, int? PositionalIndex)`
     - `SqlWindowExpression(SqlFunctionCall Function, SqlWindowSpec Over)` with `SqlWindowSpec(List<SqlExpression> PartitionBy, List<SqlOrderBy> OrderBy, SqlWindowFrame? Frame)` and `SqlWindowFrame(WindowFrameUnit Unit, WindowFrameBound Start, WindowFrameBound End)`.
3. **Parser Extensions (`TSqlParser.cs`, `TSqlParser.Dml.cs`, `TSqlParser.Expressions.cs`):**
   - Parse `WITH [RECURSIVE] ...` before `SELECT` (and inside `INSERT INTO ... WITH ... SELECT ...` and `CREATE VIEW ... AS WITH ...`).
   - Parse set operations (`UNION [ALL]`, `INTERSECT`, `EXCEPT`) with standard SQL precedence (`INTERSECT` binds tighter than `UNION`/`EXCEPT`, or left-to-right with parentheses).
   - Parse `FROM (SELECT ...) [AS] alias`, `JOIN (SELECT ...) [AS] alias ON ...`, `FROM 'file.parquet' [AS] alias`, and `READ_PARQUET(...)` / `READ_CSV(...)` / `READ_IPC(...)`.
   - Parse `SELECT DISTINCT`, `OFFSET n ROWS [FETCH NEXT m ROWS ONLY]`, `LIMIT n [OFFSET m]`, `OPTION (MAXRECURSION n)`.
   - Parse `CASE ... END`, `CAST(x AS type)`, `TRY_CAST(x AS type)`, `COALESCE(...)`, `NULLIF(...)`, `IIF(...)`, `x [NOT] BETWEEN a AND b`, `x [NOT] LIKE pattern [ESCAPE 'c']`, `%` modulo, `@p`/`$p`/`?`, and `fn(...) OVER (...)`.
4. **Expression Compilation (`QueryPlanner.Expressions.cs`):**
   - Compile `SqlCaseExpression` -> nested Polaris `Expr.When(...).Then(...).Otherwise(...)` with SQL 3-valued `NULL` handling and numeric/string type promotion.
   - Compile `IIF(c, t, f)` -> `CASE WHEN c THEN t ELSE f END`.
   - Compile `COALESCE(e1, e2, ...)` -> null-safe typed chain (`Expr.Coalesce` or `When(IsNotNull).Then(...)`) handling all-NULL branches and mixed `INT`/`FLOAT`.
   - Compile `NULLIF(a, b)` -> `CASE WHEN a = b THEN NULL ELSE a END`.
   - Compile `CAST` and `TRY_CAST` across `INT`, `BIGINT`, `FLOAT`, `VARCHAR`, `BIT`, `DATETIME` (both scalar-folded and vectorized `ISeries` paths; `CAST` throws on invalid literal/row conversion while `TRY_CAST` yields `NULL`).
   - Compile `BETWEEN`, `LIKE` (wildcard `%` and `_` compiled without regex reflection or allocations via span matching), `%` modulo, and `BIGINT` (`Int64Series`) across `TableStorage` / `SqlEngine.ExecutionSupport.cs`.

### P0: CTEs, Derived Tables, Set Operations & Direct File Queries
1. **Scoped CTE Resolution & Recursive Fixed-Point (`QueryPlanner.Ctes.cs`):**
   - Thread an immutable/scoped `CteScope` (`Dictionary<string, CteBoundFrame>`) through `PlanQueryAsync`, `MaterializeSubqueriesInExpressionAsync`, `SqlDerivedTableSource`, and `SqlSetOperation`.
   - Non-recursive CTEs: evaluate sequentially in declaration order, enforce explicit CTE column-list renaming if specified (`WITH c(x, y) AS (...)`), and make bound schema + `DataFrame`/`LazyFrame` visible to subsequent CTEs and the main query.
   - Recursive CTEs: validate anchor + `UNION [ALL]` recursive structure; iterate working set $W_k$ with `cteName` bound to $W_k$, accumulate rows into $R$, deduplicate on `UNION` (distinct) or concatenate on `UNION ALL`, enforce `MaxRecursionDepth` (default 100, override via `OPTION (MAXRECURSION n)` or `ExecutionContext.MaxRecursionDepth`), and detect empty fixed-point convergence.
2. **Derived Subqueries in `FROM` / `JOIN`:**
   - Resolve `SqlDerivedTableSource` recursively via `PlanQueryAsync`, infer `TableMetadata` from the materialized/planned schema, and assign physical column maps identically to base tables.
   - Update `CollectSelectLockRequests` (`SqlEngine.ExecutionSupport.cs`) to recurse into CTEs, set-op branches, derived tables, and skip CTE names & file sources.
3. **Set Operations (`UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT`):**
   - Validate matching column counts across branches; align column types via SQL type promotion (`INT` -> `BIGINT` -> `FLOAT`, `NULL` -> partner type).
   - `UNION ALL`: concatenate frames preserving order and 0-row schema.
   - `UNION`: concatenate + distinct-row deduplication treating `NULL == NULL`.
   - `INTERSECT` / `EXCEPT`: hash-set row-key probing with SQL `NULL == NULL` set semantics, preserving left-branch column names and deduplicating output rows.
4. **Direct File Queries (`'path.parquet'`, `'path.csv'`, `'path.ipc'`):**
   - Detect file format from extension (`.parquet`, `.csv`, `.ipc`) or explicit `READ_PARQUET` / `READ_CSV` / `READ_IPC`.
   - Use `LazyFrame.ScanParquet(path)` (schema peek via `ParquetReader.PeekHeaders` or 0-row probe), `LazyFrame.ScanCsv(path)` (schema peek via `CsvReader.PeekHeaders`), and `TableStorage.ReadFromFile(path).Lazy()` for `.ipc`.
   - Support predicate pushdown (`LazyFrame.Filter`) and projection pushdown directly into `Glacier.Polaris`'s `QueryOptimizer` (`ScanParquetPlanNode` / `ScanCsvPlanNode` column pruning & CSV `NRows` pushdown).

### P0: Window Functions & Inequality / Range Joins
1. **Window Execution Engine (`QueryPlanner.Windows.cs`):**
   - Detect `SqlWindowExpression` nodes in `SELECT` projections and `ORDER BY` (rejecting window functions inside `WHERE`/`GROUP BY`/`HAVING` with a clear SQL diagnostic error).
   - Run window evaluation after `FROM`/`JOIN`/`WHERE`/`GROUP BY`/`HAVING`:
     - Assign deterministic `__win_row_id` if multiple window specs differ in partitioning/ordering so original or final `ORDER BY` semantics remain exact.
     - Partition rows by `PARTITION BY` keys (preserving `NULL == NULL` partition grouping); sort each partition by `ORDER BY` keys (`ASC`/`DESC`).
     - Evaluate:
       - Ranking: `ROW_NUMBER()`, `RANK()`, `DENSE_RANK()`
       - Value navigation: `LAG(expr [, offset [, default]])`, `LEAD(expr [, offset [, default]])`, `FIRST_VALUE(expr)`, `LAST_VALUE(expr)` (respecting frame bounds!)
       - Framed aggregates: `SUM`, `AVG`, `MIN`, `MAX`, `COUNT` (including `COUNT(*)`) over:
         - Default frame (whole partition when no `ORDER BY`; `RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW` when `ORDER BY` is present)
         - `ROWS BETWEEN <start> AND <end>` (O(n) sliding/prefix evaluation where applicable)
         - `RANGE BETWEEN <start> AND <end>` (peer-group boundaries on single numeric/temporal `ORDER BY` key or `UNBOUNDED`/`CURRENT ROW`).
2. **Inequality & Range Joins (`QueryPlanner.Joins.cs`):**
   - Decompose `join.On` into `AND`-conjuncts:
     - **Hybrid Equi + Residual Predicate Join:** When at least one `leftCol = rightCol` equality conjunct exists, run Polaris hash join on equality key(s) and evaluate residual inequality/compound predicates:
       - `INNER`: filter joined rows with residual predicate.
       - `LEFT`: track matched left row indices; emit matched rows passing residual predicate + `NULL`-padded right columns for left rows with zero passing matches.
       - `RIGHT` / `FULL`: symmetrically track matched left and right row indices so unmatched rows are preserved with `NULL`s rather than silently dropped!
     - **Pure Inequality / Range Join (no equality keys):** Supports `<`, `<=`, `>`, `>=`, `<>`, `BETWEEN`, and arbitrary boolean expressions over `(left, right)`:
       - Optimize single-range/inequality predicates (`left.k >= right.lo AND left.k <= right.hi` or `left.k < right.k`) via sorted binary-search range sweep ($O((N + M) \log M + K)$) where applicable, with a general block-evaluated fallback for arbitrary compound predicates, preserving full `INNER`, `LEFT`, `RIGHT`, and `FULL OUTER` semantics.

### P1: Cost-Based Join Reordering, Predicate Pushdown & Parameterized/Prepared Statements
1. **Cost-Based Optimizer (`QueryCostOptimizer.cs`):**
   - **Predicate Pushdown:**
     - Split `WHERE` into `AND` conjuncts.
     - Identify single-source conjuncts (referencing columns of exactly one leaf source) and push them directly onto that source's `LazyFrame` (`Filter(...)`) *before* joins (so `Glacier.Polaris.QueryOptimizer` pushes column/filter evaluation down to `ScanParquet`/`ScanCsv`/base frames).
     - Strictly preserve outer-join semantics: push predicates only to the preserved side (`Left` for `LEFT JOIN`, `Right` for `RIGHT JOIN`, neither for `FULL JOIN`), and push to both sides for `INNER JOIN`.
   - **Projection Pushdown:**
     - Compute required columns per leaf (referenced in `SELECT`, `JOIN ON`, `WHERE`, `GROUP BY`, `HAVING`, `ORDER BY`) and push column subsets to file scans (`ScanParquet`/`ScanCsv`) when no `*` wildcard is present.
   - **Cost-Based Inner-Join Reordering:**
     - Estimate leaf cardinalities using live `TableBufferEntry.RowCount` (or `CardinalityEstimator` / `0.33` selectivity per pushed filter predicate).
     - For contiguous `INNER JOIN` graphs of $N \ge 2$ relations with equality predicates, compute optimal join order (DP over bitmasks for $N \le 8$, greedy smallest-intermediate-output for $N > 8$) so small filtered tables are joined first, while keeping exact `ActiveTableInfo` / output column order intact.
   - **Expose Explain/Plan Inspection Helper (Additive):** Optional `QueryPlanner.ExplainPlan(SelectStatement)` / `EXPLAIN` summary or `PlanQueryAsync` hook for verification tests confirming pushdown & join order decisions.
2. **Parameterized & Prepared Statements (`PreparedSqlStatement.cs`, `SqlParameterBinder.cs`, `SqlEngine.cs`):**
   - Public API additions on `SqlEngine`:
     - `ExecuteAsync(string sqlText, ExecutionContext context, IReadOnlyDictionary<string, object?>? parameters)`
     - `ExecuteAsync(string sqlText, ExecutionContext context, params object?[] positionalParameters)`
     - `PreparedSqlStatement Prepare(string sqlText)`
   - `PreparedSqlStatement`: holds pre-parsed `SqlStatement` AST, declared parameter names/positions, and `ExecuteAsync(ExecutionContext, ...)` overloads. Supports `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `WITH`, and DML expressions (`EvaluateInsertExpression` handles bound parameters cleanly).
3. **Zero `System.Reflection` Audit & Version Bump:**
   - Replace `Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()` in `src/Glacier.Sql.Host/Mcp/SqlMcpServer.cs` (`L5, L123-135`) with an explicit version constant (`"2.0.0"`) so `src/` has **zero `System.Reflection`**.
   - Bump `<Version>` in `src/Glacier.Sql/Glacier.Sql.csproj` and `src/Glacier.Sql.Host/Glacier.Sql.Host.csproj` to `2.0.0`, add `<EnableTrimAnalyzer>true</EnableTrimAnalyzer>` and `<EnableAotAnalyzer>true</EnableAotAnalyzer>` to both, and update `<PackageReleaseNotes>`.

---

## 5. Cross-Repo Contracts

| Partner / Consumer | Contract Details | Compatibility Guarantee |
| :--- | :--- | :--- |
| **`Glacier.Polaris` (`1.2.7+`)** | `Glacier.Sql` consumes `LazyFrame` (`Filter`, `Select`, `WithColumns`, `GroupBy`, `Agg`, `Join`, `Sort`, `Limit`, `Slice`, `Unique`, `ScanParquet`, `ScanCsv`), `Expr` (`Col`, `Lit`, `When/Then/Otherwise`, `Coalesce`, `Cast`, `IsIn`, `IsNull`, `IsNotNull`), `DataFrame` (`Concat`, `FromArrowIpc`, `ToArrowIpc`), and `QueryOptimizer`. | Read-only dependency; no changes required in `Glacier.Polaris`. |
| **`Glacier.Notebook`** | Downstream SQL cell execution relies on `CatalogManager`, `SqlEngine.ExecuteAsync(string, ExecutionContext)`, `ExecuteResult`, and `DataFrame` output columns. | 100% backward-compatible v1.1.1 signatures; additive parameter/prepare overloads only. |
| **MCP Clients (`Glacier.Sql.Host`)** | Stdio JSON-RPC `2024-11-05` tools `execute_sql`, `list_tables`, `get_table_schema` preserve schemas and pagination (`maxResults`, `offset`). | `initialize` reports `version: "2.0.0"`; all existing tool contracts preserved. |

---

## 6. Verification, Benchmark & Documentation Plan

1. **Test Suite (`tests/Glacier.Sql.Tests/V2UpgradeTests.cs` + existing 93 tests):**
   - CTEs: single, chained multi-CTE, column lists, CTE shadowing catalog table, recursive `UNION ALL` (hierarchy traversal, Fibonacci/series generation, `MAXRECURSION` error bound), recursive `UNION` deduplication.
   - Window functions: `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `LAG`/`LEAD` with offsets & defaults, `FIRST_VALUE`/`LAST_VALUE`, running & framed `SUM`/`AVG`/`MIN`/`MAX`/`COUNT` with `PARTITION BY`, `ORDER BY`, `ROWS BETWEEN`, and `RANGE BETWEEN` (including peer ties and NULLs).
   - Set operations & derived tables: `UNION`, `UNION ALL`, `INTERSECT`, `EXCEPT` (type promotion, NULL handling, `ORDER BY`/`TOP`), derived subqueries in `FROM` and `JOIN`.
   - Inequality & range joins: `<`, `<=`, `>`, `>=`, `BETWEEN`, hybrid equi+inequality `INNER`/`LEFT`/`RIGHT`/`FULL` joins (including 0-match outer rows).
   - Expressions: searched & simple `CASE WHEN`, `COALESCE`, `NULLIF`, `CAST`, `TRY_CAST` (valid + invalid returning `NULL`), `IIF`, `BETWEEN`, `LIKE`, `%`, `DISTINCT`, `BIGINT`.
   - Direct file queries: `SELECT ... FROM 'file.parquet'`, `'file.csv'`, `'file.ipc'`, joined with catalog tables and filtered with pushdown.
   - Parameterized & prepared statements: named `@p`/`$p`, positional `?`, reuse across concurrent/sequential executions, SQL injection safety (`' OR 1=1` bound as literal string), `INSERT`/`UPDATE`/`DELETE`/`SELECT` binding.
   - Cost-based optimizer & predicate pushdown: verify single-table predicates push before joins, outer-join pushdown safety, and large-vs-small table inner-join reordering improves join execution / produces identical results.
   - Backward compatibility & MCP host tests: all 93 existing tests pass unmodified; `SqlHostTests` updated/verified for `2.0.0`.
2. **Release Build, Native AOT Smoke Check & Security Audit:**
   - `dotnet build Glacier.Sql.slnx -c Release -p:NuGetAudit=false` (`0` warnings, `0` errors)
   - `dotnet test Glacier.Sql.slnx -c Release -p:NuGetAudit=false` (`100%` pass)
   - Native AOT publish smoke check on `src/Glacier.Sql.Host/Glacier.Sql.Host.csproj` (`-p:PublishAot=true -p:NuGetAudit=false ...`) -> `0` Glacier IL/trim/AOT warnings + execute smoke JSON-RPC queries.
   - `python ..\scripts\security_check.py .` -> exit `0`.
   - Zero `System.Reflection` check in `src/`.
3. **Release Benchmarks (`benchmarks/Glacier.Sql.Benchmarks/`):**
   - Retain all existing lexer/parser/planner benchmarks and add `v2.0.0` benchmarks covering CTE + recursive CTE planning, window function execution, set operations, range join, direct Parquet/CSV query, and cost-optimized multi-way join planning.
4. **Documentation Updates (after implementation & measured benchmarks):**
   - `README.md`, `CHANGELOG.md`, `docs/benchmarks.md`, `docs/architecture.md`, `docs/manual.md`, `docs/mcp.md`, `docs/tutorials/01_getting_started.md`, and `docs/V2_UPGRADE_PLAN.md`.

---

## 7. Risks & Mitigations

| Risk | Impact | Mitigation |
| :--- | :--- | :--- |
| **Native AOT / Trimmer Warnings in New Code** | Breaks `IsAotCompatible` / `PublishAot=true` | Enable `EnableTrimAnalyzer` & `EnableAotAnalyzer` in `.csproj`; forbid `System.Reflection` in `src/`; use explicit typed series switches; verify via `PublishAot=true` smoke build. |
| **Polaris Empty-DataFrame Join Edge Cases** | `ApplyJoin`/`Concat` errors on 0-row inputs | Reuse and extend `BuildZeroRowJoinResult` across derived tables, CTEs, range joins, and set operations; test 0-row inputs on every operator. |
| **Incorrect Outer-Join Predicate Pushdown or Range Join Semantics** | Silent wrong query results | Restrict outer-join pushdown to preserved side only; verify `LEFT`/`RIGHT`/`FULL` inequality joins against naive nested-loop oracle in tests. |
| **Infinite Recursive CTE Loops** | Hang / OOM | Enforce `MaxRecursionDepth` (default `100`, configurable) and fail loudly when exceeded. |
| **Breaking `v1.1.1` Public APIs or `SqlHostTests`** | Downstream regressions | Keep all `v1.1.1` signatures unchanged; run all 93 baseline tests intact alongside `V2UpgradeTests.cs`. |

---

## 8. Implementation & Verification Record (`v2.0.0`)

- **Branch:** `feat/v2-major-upgrade` (off `main`)
- **Build & Test:** `dotnet build Glacier.Sql.slnx -c Release --no-incremental -p:NuGetAudit=false` (`0` warnings, `0` errors) and `dotnet test Glacier.Sql.slnx -c Release --no-build -p:NuGetAudit=false` (**105/105 passed**, `0` failed, `0` skipped: 93 baseline + 12 in `V2UpgradeTests.cs`).
- **Native AOT & Reflection:** Zero `System.Reflection` across all 34 source files in `src/`. `dotnet publish src/Glacier.Sql.Host/Glacier.Sql.Host.csproj -c Release -r win-x64 -p:PublishAot=true -p:TreatWarningsAsErrors=false` emitted `0` warnings in `Glacier.Sql` / `Glacier.Sql.Host` (only 2 pre-existing transitive warnings in `Parquet.Net 5.6.1` `Parquet.dll`: `IL3053` and `IL2104`), and the compiled `Glacier.Sql.Host.exe` passed stdio JSON-RPC `initialize` (`version: 2.0.0`) + `execute_sql` CTE/window smoke execution.
- **Security & Naming Audit:** `python ..\scripts\security_check.py .` scanned 75 files with `0` findings; `0` prohibited naming occurrences.

