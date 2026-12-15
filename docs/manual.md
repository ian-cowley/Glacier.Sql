# Glacier.Sql User Manual

This manual covers both the embedded C# engine API (`Glacier.Sql`) and the supported T-SQL dialect compiled onto `Glacier.Polaris`.

---

## 1. Embedded C# API (`CatalogManager`, `SqlEngine`, `PreparedSqlStatement`, `Diagnostics`)

```csharp
using Glacier.Sql.Catalog;
using Glacier.Sql.Diagnostics;
using Glacier.Sql.Engine;

GlacierSqlDiagnostics.SetLogger(new ConsoleGlacierLogger(LogLevel.Warning));

using var catalog = new CatalogManager("./database_dir");
var engine = new SqlEngine(catalog);
var ctx = new ExecutionContext(catalog)
{
    MaxRecursionDepth = 100,
    AllowExternalFileQueries = true
};

ExecuteResult res = await engine.ExecuteAsync("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES;", ctx);
if (!res.Success)
{
    Console.Error.WriteLine(res.Message);
}

// Prepared & parameterized execution
PreparedSqlStatement stmt = engine.Prepare("SELECT * FROM customers WHERE age >= @minAge");
ExecuteResult filtered = await stmt.ExecuteAsync(ctx, new Dictionary<string, object?> { ["minAge"] = 25 });

await engine.CheckpointAsync(); // or catalog.Checkpoint()
```

Key types:

- `CatalogManager(string dataDirectory)` — Loads `catalog.json`, validates/replays `glacier.wal`, manages `TableBufferPool`, views, triggers, and per-table `AsyncReaderWriterLock` instances.
- `SqlEngine` — Parses scripts with `SqlLexer` and `TSqlParser`, executes statements (`ExecuteAsync`), binds named/positional parameters (`ExecuteAsync(sql, ctx, parameters)`), prepares reusable plans (`Prepare(sql)`), manages `SqlTransaction` state, and fires triggers.
- `ExecutionContext` — Holds `Catalog`, `ActiveTransaction`, `Triggers`, `MaxRecursionDepth` (default `100`), `AllowExternalFileQueries` (default `true`), and optional `ExternalFileBaseDirectory`.
- `ExecuteResult` — Exposes `Success`, `Message`, `DataFrame?`, and `AffectedRows`.
- `GlacierSqlDiagnostics` — Optional pluggable logger (`NullGlacierLogger`, `ConsoleGlacierLogger`, `DelegateGlacierLogger`). Logging is off by default (`NullGlacierLogger`).

---

## 2. Supported Data Types

| SQL Type | Polaris Underlay | Description | Example Literal |
| :--- | :--- | :--- | :--- |
| `INT` | `Int32Series` | 32-bit signed integer | `123` |
| `BIGINT` | `Int64Series` | 64-bit signed integer | `9000000000` |
| `FLOAT` | `Float64Series` | 64-bit floating-point number | `123.45` |
| `BIT` | `BooleanSeries` | Boolean value | `1`, `0`, `TRUE`, `FALSE` |
| `VARCHAR` | `Utf8StringSeries` | UTF-8 text string | `'Hello World'` |
| `DATETIME` | `TimeSeries` | Unix epoch timestamp (`Int64` ms) | `'2026-05-26'` |

---

## 3. Data Definition Language (DDL)

### `CREATE TABLE` & Constraints

```sql
CREATE TABLE customers (
    customer_id INT PRIMARY KEY,
    name VARCHAR NOT NULL,
    email VARCHAR UNIQUE,
    age INT CHECK (age >= 18)
);
```

- `PRIMARY KEY`: Enforces `NOT NULL` and uniqueness.
- `UNIQUE`: Rejects duplicate non-null values (multiple `NULL` entries are permitted).
- `NOT NULL`: Rejects `NULL` values on `INSERT` and `UPDATE`.
- `CHECK (expr)`: Rejects writes when the expression evaluates to `FALSE`; `NULL/UNKNOWN` passes.

### `DROP TABLE` & `ALTER TABLE`

```sql
ALTER TABLE customers ADD loyalty_points INT CHECK (loyalty_points >= 0);
ALTER TABLE customers DROP COLUMN loyalty_points;
DROP TABLE customers;
```

---

## 4. Data Manipulation Language (DML)

```sql
-- Positional multi-row INSERT
INSERT INTO customers VALUES
    (1, 'Alice', 'alice@test.com', 30),
    (2, 'Carla', 'carla@test.com', 28);

-- Explicit column INSERT (remaining columns initialized to NULL)
INSERT INTO customers (customer_id, name) VALUES (3, 'Bob');

-- INSERT ... SELECT (including WITH CTEs)
INSERT INTO customer_archive SELECT * FROM customers WHERE age > 65;

-- UPDATE & DELETE (supports CASE, LIKE, BETWEEN, CAST)
UPDATE customers
SET age = age + 1,
    email = COALESCE(email, 'missing@example.com')
WHERE customer_id = 1;

DELETE FROM customers WHERE email LIKE '%@spam.example';
```

---

## 5. Queries (`SELECT`, Joins, CTEs, Set Operations, Pagination)

```sql
[WITH [RECURSIVE] cte_name [(col_list)] AS (cte_query) [, ...]]
SELECT [DISTINCT] [TOP n] projection_list
FROM table_or_subquery_or_file
[INNER | LEFT [OUTER] | RIGHT [OUTER] | FULL [OUTER] | CROSS JOIN target [ON join_condition]]
[WHERE filter_condition]
[GROUP BY group_columns]
[HAVING having_condition]
[UNION [ALL] | INTERSECT | EXCEPT ...]
[ORDER BY sort_expression [ASC | DESC]]
[OFFSET n ROWS [FETCH NEXT m ROWS ONLY]]
[LIMIT n [OFFSET m]]
[OPTION (MAXRECURSION n)]
```

### Common Table Expressions (CTEs & Recursive CTEs)

```sql
WITH RECURSIVE org_tree (id, name, depth) AS (
    SELECT id, name, 0 FROM org WHERE manager_id IS NULL
    UNION ALL
    SELECT o.id, o.name, t.depth + 1
    FROM org o
    INNER JOIN org_tree t ON o.manager_id = t.id
)
SELECT id, name, depth FROM org_tree ORDER BY depth ASC OPTION (MAXRECURSION 50);
```

### Window Functions

Supported functions: `ROW_NUMBER()`, `RANK()`, `DENSE_RANK()`, `LAG(expr [, offset [, default]])`, `LEAD(expr [, offset [, default]])`, `FIRST_VALUE(expr)`, `LAST_VALUE(expr)`, and `SUM`, `AVG`, `MIN`, `MAX`, `COUNT` over:

```sql
SELECT
    emp_id,
    dept,
    salary,
    ROW_NUMBER() OVER (PARTITION BY dept ORDER BY salary DESC) AS dept_rank,
    SUM(salary) OVER (PARTITION BY dept ORDER BY emp_id ASC ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running_total
FROM employees;
```

- `PARTITION BY` treats `NULL == NULL` as a shared partition.
- Empty window frames return `0` for `COUNT` and `NULL` for `SUM`, `AVG`, `MIN`, `MAX`, `FIRST_VALUE`, and `LAST_VALUE`.

### Set Operations & Derived Tables

- `UNION ALL`, `UNION`, `INTERSECT`, and `EXCEPT` (`INTERSECT` binds tighter than `UNION`/`EXCEPT`) with automatic column type promotion (`INT` -> `BIGINT` -> `FLOAT`) and SQL `NULL == NULL` distinct equality.
- Derived subqueries in `FROM (SELECT ...) AS sub` and `JOIN (SELECT ...) AS sub ON ...`.

### Inequality & Range Joins

`QueryPlanner` supports multi-predicate, inequality (`<`, `<=`, `>`, `>=`, `<>`), and `BETWEEN` range joins across `INNER`, `LEFT`, `RIGHT`, and `FULL OUTER`:

```sql
SELECT s.emp, b.band
FROM salaries s
LEFT JOIN bands b ON s.sal BETWEEN b.min_sal AND b.max_sal;
```

---

## 6. Conditional, Cast & Pattern Expressions

- `CASE WHEN cond THEN val ... ELSE fallback END` (searched) and `CASE expr WHEN val THEN res ... END` (simple)
- `IIF(cond, true_val, false_val)`
- `COALESCE(e1, e2, ...)` and `NULLIF(e1, e2)`
- `CAST(expr AS type)` (throws on invalid conversion) and `TRY_CAST(expr AS type)` (returns `NULL` on invalid conversion)
- `BETWEEN` / `NOT BETWEEN`, `LIKE` / `NOT LIKE` (with `%`, `_`, and optional `ESCAPE`), and `%` modulo

---

## 7. Direct External File Queries

Query `.parquet`, `.csv`, and `.ipc` files directly in `FROM` or `JOIN` (or via `READ_PARQUET('...')`, `READ_CSV('...')`, `READ_IPC('...')`):

```sql
SELECT region, SUM(amount) AS total
FROM './data/sales.parquet'
WHERE amount > 10.0
GROUP BY region
ORDER BY total DESC;
```

Hosts can disable external file access via `context.AllowExternalFileQueries = false` or confine paths to a root folder via `context.ExternalFileBaseDirectory`.

---

## 8. Parameterized & Prepared Statements

```csharp
// Named parameters (@name or $name)
ExecuteResult r1 = await engine.ExecuteAsync(
    "SELECT name FROM customers WHERE age >= @minAge AND name LIKE @pattern",
    ctx,
    new Dictionary<string, object?> { ["minAge"] = 21, ["pattern"] = "A%" });

// Positional parameters (?)
ExecuteResult r2 = await engine.ExecuteAsync(
    "SELECT name FROM customers WHERE customer_id = ?",
    ctx,
    1);

// Thread-safe reusable prepared statement
PreparedSqlStatement prep = engine.Prepare("SELECT * FROM customers WHERE customer_id = @id");
ExecuteResult r3 = await prep.ExecuteAsync(ctx, new Dictionary<string, object?> { ["id"] = 1 });
```

---

## 9. SQL Views, Subqueries, Transactions, Triggers & Information Schema

- **Views:** `CREATE VIEW name AS ...` (supports v2 CTEs, windows, set ops, and derived tables) and `DROP VIEW name`.
- **Subqueries:** Scalar subqueries, `IN` / `NOT IN` (3-valued `NULL`), and correlated `EXISTS` / `NOT EXISTS`.
- **Transactions:** `BEGIN TRANSACTION`, `COMMIT`, `ROLLBACK` with per-table `AsyncReaderWriterLock` isolation and `glacier.wal` crash recovery.
- **Triggers:** `AFTER` and `INSTEAD OF` triggers with virtual `inserted` / `deleted` DataFrames and implicit transaction wrapping.
- **Information Schema:** `INFORMATION_SCHEMA.TABLES` and `INFORMATION_SCHEMA.COLUMNS`.
