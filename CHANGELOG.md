# Changelog

All notable changes to `Glacier.Sql` are documented here.

## v2.0.0

- **Common Table Expressions (CTEs):** Added `WITH` clauses, chained CTEs, column-list aliasing (`WITH cte(a, b) AS (...)`), and `WITH [RECURSIVE]` fixed-point `UNION ALL` / `UNION` recursive CTEs with `OPTION (MAXRECURSION n)` and `ExecutionContext.MaxRecursionDepth` guards.
- **Window Functions:** Added `OVER (PARTITION BY ... ORDER BY ... ROWS/RANGE BETWEEN ...)` with `ROW_NUMBER`, `RANK`, `DENSE_RANK`, `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, and running/framed `SUM`, `AVG`, `MIN`, `MAX`, and `COUNT` (including SQL empty-frame and `NULL == NULL` partitioning semantics).
- **Set Operations & Derived Tables:** Added `UNION`, `UNION ALL`, `INTERSECT`, and `EXCEPT` with branch schema harmonization, `SELECT DISTINCT`, `LIMIT`/`OFFSET`/`FETCH NEXT`, and derived subqueries in `FROM` and `JOIN`.
- **Inequality & Range Joins + Rich Expressions:** Added inequality (`<`, `<=`, `>`, `>=`, `<>`) and `BETWEEN` range joins across `INNER`, `LEFT`, `RIGHT`, and `FULL OUTER`; added `CASE WHEN`, `COALESCE`, `NULLIF`, `CAST`, `TRY_CAST`, `IIF`, `BETWEEN`, `LIKE`, `%` modulo, and `BIGINT` (`Int64Series`).
- **Direct File Queries & Prepared Statements:** Added direct queries on `.parquet`, `.csv`, and `.ipc` files (`FROM 'path.parquet'` / `READ_PARQUET('...')`) with `AllowExternalFileQueries` and `ExternalFileBaseDirectory` guards; added `SqlEngine.Prepare(sql)` (`PreparedSqlStatement`) and parameterized `ExecuteAsync` overloads (`@name`, `$name`, `?`).
- **Cost-Based Optimizer & Native AOT Hardening:** Added single-leaf `WHERE` predicate pushdown, external scan projection pushdown, and cost-based inner-join reordering (`QueryPlanner.ExplainOptimizationPlan`). Removed `System.Reflection` from `SqlMcpServer`, enabled `EnableTrimAnalyzer` and `EnableAotAnalyzer` across `src/`, and bumped `Glacier.Sql` and `Glacier.Sql.Host` to `2.0.0`.

## v1.1.1

- Fixed SQL execution and expression binding edge cases in `QueryPlanner` and `SqlEngine`.
- Updated `Glacier.Polaris` dependency to `1.2.6`.

## v1.1.0

- Upgraded WAL persistence to `glacier.wal` v2 keyed by `Guid TableId` with strict 32-byte IEEE 802.3 CRC32 header validation and fail-closed startup recovery.
- Added transactional DDL tracking (`CREATE`/`DROP`/`ALTER TABLE`, views, triggers) with LIFO rollback undo callbacks.
- Added `AFTER` and `INSTEAD OF` cascading triggers with implicit transaction wrapping.
- Added `maxResults` / `offset` pagination to `SqlMcpServer` (`execute_sql`) and opt-in `GLACIER_SQL_MCP_LOG` diagnostics.
