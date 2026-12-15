using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Polaris;
using Glacier.Polaris.Data;
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;
using Glacier.Sql.Parser;
using Xunit;

namespace Glacier.Sql.Tests
{
    public class V2UpgradeTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly CatalogManager _catalog;
        private readonly SqlEngine _engine;
        private readonly Engine.ExecutionContext _context;

        public V2UpgradeTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "GlacierSqlV2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
            _catalog = new CatalogManager(_tempDir);
            _engine = new SqlEngine(_catalog);
            _context = new Engine.ExecutionContext(_catalog);
        }

        public void Dispose()
        {
            _catalog.Dispose();
            if (Directory.Exists(_tempDir))
            {
                try { Directory.Delete(_tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task Ctes_SingleMultipleColumnListAndShadowing_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE emp (id INT PRIMARY KEY, dept VARCHAR, salary FLOAT)", _context);
            await _engine.ExecuteAsync("""
                INSERT INTO emp VALUES
                    (1, 'Eng', 120000),
                    (2, 'Eng', 100000),
                    (3, 'Sales', 80000),
                    (4, 'Sales', 90000)
                """, _context);

            var res = await _engine.ExecuteAsync("""
                WITH
                    dept_totals (department_name, total_sal) AS (
                        SELECT dept, SUM(salary) FROM emp GROUP BY dept
                    ),
                    emp (emp_id, dept, salary) AS (
                        SELECT id, dept, salary FROM emp WHERE salary >= 90000
                    )
                SELECT e.emp_id, dt.department_name, dt.total_sal
                FROM emp e
                INNER JOIN dept_totals dt ON e.dept = dt.department_name
                ORDER BY e.emp_id ASC
                """, _context);

            Assert.True(res.Success, res.Message);
            var df = res.DataFrame!;
            Assert.Equal(3, df.RowCount);
            Assert.Equal(new[] { 1, 2, 4 }, new[] { (int)df.GetColumn("emp_id").Get(0)!, (int)df.GetColumn("emp_id").Get(1)!, (int)df.GetColumn("emp_id").Get(2)! });
            Assert.Equal(220000.0, df.GetColumn("total_sal").Get(0));
            Assert.Equal(170000.0, df.GetColumn("total_sal").Get(2));
        }

        [Fact]
        public async Task RecursiveCte_HierarchyAndMaxRecursionGuard_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE org (id INT PRIMARY KEY, manager_id INT, name VARCHAR)", _context);
            await _engine.ExecuteAsync("""
                INSERT INTO org VALUES
                    (1, NULL, 'CEO'),
                    (2, 1, 'VP Eng'),
                    (3, 1, 'VP Sales'),
                    (4, 2, 'Staff Eng'),
                    (5, 4, 'Senior Eng')
                """, _context);

            var hierRes = await _engine.ExecuteAsync("""
                WITH RECURSIVE tree (id, name, depth) AS (
                    SELECT id, name, 0 FROM org WHERE manager_id IS NULL
                    UNION ALL
                    SELECT o.id, o.name, t.depth + 1
                    FROM org o
                    INNER JOIN tree t ON o.manager_id = t.id
                )
                SELECT id, name, depth FROM tree ORDER BY depth ASC, id ASC
                """, _context);

            Assert.True(hierRes.Success, hierRes.Message);
            var df = hierRes.DataFrame!;
            Assert.Equal(5, df.RowCount);
            Assert.Equal(0, df.GetColumn("depth").Get(0));
            Assert.Equal("CEO", df.GetColumn("name").Get(0));
            Assert.Equal(3, df.GetColumn("depth").Get(4));
            Assert.Equal("Senior Eng", df.GetColumn("name").Get(4));

            // Recursive UNION (distinct fixed-point) terminates on cycles
            var unionCycleRes = await _engine.ExecuteAsync("""
                WITH RECURSIVE seq (n) AS (
                    SELECT 1
                    UNION
                    SELECT CASE WHEN n < 4 THEN n + 1 ELSE 1 END FROM seq
                )
                SELECT n FROM seq ORDER BY n ASC
                """, _context);
            Assert.True(unionCycleRes.Success, unionCycleRes.Message);
            Assert.Equal(4, unionCycleRes.DataFrame!.RowCount);

            // Infinite UNION ALL hits MAXRECURSION cleanly
            var maxRecErr = await _engine.ExecuteAsync("""
                WITH RECURSIVE inf (n) AS (
                    SELECT 1
                    UNION ALL
                    SELECT n + 1 FROM inf
                )
                SELECT n FROM inf OPTION (MAXRECURSION 5)
                """, _context);
            Assert.False(maxRecErr.Success);
            Assert.Contains("maximum recursion depth", maxRecErr.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task WindowFunctions_RankingNavigationFramesAndNulls_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE metrics (id INT PRIMARY KEY, grp VARCHAR, ord INT, val FLOAT)", _context);
            await _engine.ExecuteAsync("""
                INSERT INTO metrics VALUES
                    (1, 'A', 10, 100.0),
                    (2, 'A', 20, 200.0),
                    (3, 'A', 20, 300.0),
                    (4, 'A', 30, NULL),
                    (5, NULL, 1, 50.0),
                    (6, NULL, 2, 75.0)
                """, _context);

            var res = await _engine.ExecuteAsync("""
                SELECT
                    id,
                    ROW_NUMBER() OVER (PARTITION BY grp ORDER BY ord ASC, id ASC) AS rn,
                    RANK() OVER (PARTITION BY grp ORDER BY ord ASC) AS rnk,
                    DENSE_RANK() OVER (PARTITION BY grp ORDER BY ord ASC) AS drnk,
                    LAG(val, 1, -1.0) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC) AS prev_val,
                    LEAD(val, 1, -9.0) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC) AS next_val,
                    FIRST_VALUE(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS fv,
                    LAST_VALUE(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) AS lv,
                    SUM(val) OVER (PARTITION BY grp ORDER BY ord ASC) AS range_running_sum,
                    COUNT(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS empty_cnt,
                    SUM(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS empty_sum,
                    AVG(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS empty_avg,
                    MIN(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS empty_min,
                    MAX(val) OVER (PARTITION BY grp ORDER BY ord ASC, id ASC ROWS BETWEEN 2 FOLLOWING AND 3 FOLLOWING) AS empty_max
                FROM metrics
                ORDER BY id ASC
                """, _context);

            Assert.True(res.Success, res.Message);
            var df = res.DataFrame!;
            Assert.Equal(6, df.RowCount);

            // Partition 'A': ids 1, 2, 3, 4
            Assert.Equal(1, df.GetColumn("rn").Get(0));
            Assert.Equal(2, df.GetColumn("rn").Get(1));
            Assert.Equal(3, df.GetColumn("rn").Get(2));
            Assert.Equal(4, df.GetColumn("rn").Get(3));

            // RANK & DENSE_RANK ties at ord=20 (ids 2 and 3)
            Assert.Equal(1, df.GetColumn("rnk").Get(0));
            Assert.Equal(2, df.GetColumn("rnk").Get(1));
            Assert.Equal(2, df.GetColumn("rnk").Get(2));
            Assert.Equal(4, df.GetColumn("rnk").Get(3));
            Assert.Equal(3, df.GetColumn("drnk").Get(3));

            // LAG / LEAD with defaults
            Assert.Equal(-1.0, df.GetColumn("prev_val").Get(0));
            Assert.Equal(100.0, df.GetColumn("prev_val").Get(1));
            Assert.Equal(-9.0, df.GetColumn("next_val").Get(3));

            // FIRST_VALUE / LAST_VALUE (row 4 val is NULL)
            Assert.Equal(100.0, df.GetColumn("fv").Get(0));
            Assert.False(df.GetColumn("lv").ValidityMask.IsValid(0));

            // Default RANGE frame includes peers at ord=20 -> both id=2 and id=3 get 100+200+300 = 600
            Assert.Equal(600.0, df.GetColumn("range_running_sum").Get(1));
            Assert.Equal(600.0, df.GetColumn("range_running_sum").Get(2));

            // Empty frame on id=4 (2 FOLLOWING..3 FOLLOWING is empty): COUNT=0, SUM/AVG/MIN/MAX=NULL
            Assert.Equal(0, df.GetColumn("empty_cnt").Get(3));
            Assert.False(df.GetColumn("empty_sum").ValidityMask.IsValid(3));
            Assert.False(df.GetColumn("empty_avg").ValidityMask.IsValid(3));
            Assert.False(df.GetColumn("empty_min").ValidityMask.IsValid(3));
            Assert.False(df.GetColumn("empty_max").ValidityMask.IsValid(3));

            // NULL == NULL grouping in PARTITION BY (ids 5 and 6 share the NULL partition)
            Assert.Equal(1, df.GetColumn("rn").Get(4));
            Assert.Equal(2, df.GetColumn("rn").Get(5));
            Assert.Equal(125.0, df.GetColumn("range_running_sum").Get(5));
        }

        [Fact]
        public async Task SetOperations_AndDerivedTables_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE a (id INT, tag VARCHAR)", _context);
            await _engine.ExecuteAsync("CREATE TABLE b (id INT, tag VARCHAR)", _context);
            await _engine.ExecuteAsync("INSERT INTO a VALUES (1, 'x'), (2, 'y'), (2, 'y'), (3, NULL)", _context);
            await _engine.ExecuteAsync("INSERT INTO b VALUES (2, 'y'), (3, NULL), (4, 'z')", _context);

            var unionAll = await _engine.ExecuteAsync("SELECT id, tag FROM a UNION ALL SELECT id, tag FROM b", _context);
            Assert.True(unionAll.Success, unionAll.Message);
            Assert.Equal(7, unionAll.DataFrame!.RowCount);

            var union = await _engine.ExecuteAsync("SELECT id, tag FROM a UNION SELECT id, tag FROM b ORDER BY id ASC", _context);
            Assert.True(union.Success, union.Message);
            Assert.Equal(4, union.DataFrame!.RowCount); // (1,'x'), (2,'y'), (3,NULL), (4,'z')

            var intersect = await _engine.ExecuteAsync("SELECT id, tag FROM a INTERSECT SELECT id, tag FROM b ORDER BY id ASC", _context);
            Assert.True(intersect.Success, intersect.Message);
            Assert.Equal(2, intersect.DataFrame!.RowCount); // (2,'y') and (3,NULL)

            var except = await _engine.ExecuteAsync("SELECT id, tag FROM a EXCEPT SELECT id, tag FROM b", _context);
            Assert.True(except.Success, except.Message);
            Assert.Equal(1, except.DataFrame!.RowCount);
            Assert.Equal(1, except.DataFrame.GetColumn("id").Get(0));

            // Derived subqueries in FROM and JOIN + OFFSET/FETCH
            var derivedRes = await _engine.ExecuteAsync("""
                SELECT sub1.id, sub2.label
                FROM (SELECT DISTINCT id FROM a WHERE id IS NOT NULL) AS sub1
                INNER JOIN (SELECT id, UPPER(tag) AS label FROM b WHERE tag IS NOT NULL) AS sub2
                    ON sub1.id = sub2.id
                ORDER BY sub1.id ASC
                OFFSET 0 ROWS FETCH NEXT 1 ROWS ONLY
                """, _context);
            Assert.True(derivedRes.Success, derivedRes.Message);
            Assert.Equal(1, derivedRes.DataFrame!.RowCount);
            Assert.Equal("Y", derivedRes.DataFrame.GetColumn("label").Get(0));
        }

        [Fact]
        public async Task InequalityAndRangeJoins_InnerLeftRightFull_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE salaries (emp VARCHAR, sal FLOAT)", _context);
            await _engine.ExecuteAsync("CREATE TABLE bands (band VARCHAR, min_sal FLOAT, max_sal FLOAT)", _context);

            await _engine.ExecuteAsync("INSERT INTO salaries VALUES ('Alice', 55000), ('Bob', 110000), ('Cara', 15000)", _context);
            await _engine.ExecuteAsync("INSERT INTO bands VALUES ('Mid', 40000, 80000), ('Senior', 80001, 150000), ('Exec', 200000, 300000)", _context);

            // Range join with BETWEEN + LEFT OUTER
            var leftRes = await _engine.ExecuteAsync("""
                SELECT s.emp, b.band
                FROM salaries s
                LEFT JOIN bands b ON s.sal BETWEEN b.min_sal AND b.max_sal
                ORDER BY s.emp ASC
                """, _context);
            Assert.True(leftRes.Success, leftRes.Message);
            Assert.Equal(3, leftRes.DataFrame!.RowCount);
            Assert.Equal("Mid", leftRes.DataFrame.GetColumn("band").Get(0));    // Alice
            Assert.Equal("Senior", leftRes.DataFrame.GetColumn("band").Get(1)); // Bob
            Assert.False(leftRes.DataFrame.GetColumn("band").ValidityMask.IsValid(2)); // Cara unmatched -> NULL

            // FULL OUTER inequality join
            var fullRes = await _engine.ExecuteAsync("""
                SELECT s.emp, b.band
                FROM salaries s
                FULL OUTER JOIN bands b ON s.sal >= b.min_sal AND s.sal <= b.max_sal
                """, _context);
            Assert.True(fullRes.Success, fullRes.Message);
            Assert.Equal(4, fullRes.DataFrame!.RowCount); // Alice-Mid, Bob-Senior, Cara-NULL, NULL-Exec
        }

        [Fact]
        public async Task Expressions_CaseCoalesceNullIfCastTryCastIifLikeModulo_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE items (id BIGINT PRIMARY KEY, code VARCHAR, qty INT, bonus FLOAT)", _context);
            await _engine.ExecuteAsync("""
                INSERT INTO items VALUES
                    (1, 'A-100', 5, NULL),
                    (2, 'B_200', 10, 2.5),
                    (3, 'invalid', 0, NULL)
                """, _context);

            var res = await _engine.ExecuteAsync("""
                SELECT
                    id,
                    CASE WHEN qty >= 10 THEN 'Bulk' WHEN qty > 0 THEN 'Single' ELSE NULL END AS tier,
                    CASE id WHEN 1 THEN 'One' ELSE 'Other' END AS simple_case,
                    COALESCE(bonus, 0.0) AS safe_bonus,
                    NULLIF(qty, 0) AS non_zero_qty,
                    IIF(qty % 2 = 0, 'Even', 'Odd') AS parity,
                    TRY_CAST(code AS INT) AS try_num,
                    CAST(qty AS VARCHAR) AS qty_str
                FROM items
                WHERE code LIKE 'A-%' OR code LIKE 'B\_%' ESCAPE '\' OR code LIKE 'invalid'
                ORDER BY id ASC
                """, _context);

            Assert.True(res.Success, res.Message);
            var df = res.DataFrame!;
            Assert.Equal(3, df.RowCount);
            Assert.Equal("Single", df.GetColumn("tier").Get(0));
            Assert.Equal("Bulk", df.GetColumn("tier").Get(1));
            Assert.False(df.GetColumn("tier").ValidityMask.IsValid(2));
            Assert.Equal("One", df.GetColumn("simple_case").Get(0));
            Assert.Equal(0.0, df.GetColumn("safe_bonus").Get(0));
            Assert.Equal(2.5, df.GetColumn("safe_bonus").Get(1));
            Assert.False(df.GetColumn("non_zero_qty").ValidityMask.IsValid(2));
            Assert.Equal("Odd", df.GetColumn("parity").Get(0));
            Assert.Equal("Even", df.GetColumn("parity").Get(1));
            Assert.False(df.GetColumn("try_num").ValidityMask.IsValid(2));
            Assert.Equal("5", df.GetColumn("qty_str").Get(0));

            // Strict CAST failure raises error
            var badCast = await _engine.ExecuteAsync("SELECT CAST(code AS INT) FROM items WHERE id = 3", _context);
            Assert.False(badCast.Success);
            Assert.Contains("Cannot CAST", badCast.Message);
        }

        [Fact]
        public async Task DirectFileQueries_ParquetCsvIpcAndSecurityGuards_WorkCorrectly()
        {
            string csvPath = Path.Combine(_tempDir, "sales.csv");
            string parquetPath = Path.Combine(_tempDir, "sales.parquet");
            string ipcPath = Path.Combine(_tempDir, "sales.ipc");

            var sampleDf = new DataFrame(new ISeries[]
            {
                new Int32Series("id", new[] { 1, 2, 3 }),
                Utf8StringSeries.FromStrings("region", new[] { "EU", "US", "EU" }),
                new Float64Series("amount", new[] { 10.5, 25.0, 14.5 })
            });

            sampleDf.WriteCsv(csvPath);
            sampleDf.WriteParquet(parquetPath);
            TableStorage.WriteTable(sampleDf, ipcPath);

            var csvRes = await _engine.ExecuteAsync($"SELECT region, SUM(amount) AS total FROM '{csvPath}' GROUP BY region ORDER BY region ASC", _context);
            Assert.True(csvRes.Success, csvRes.Message);
            Assert.Equal(2, csvRes.DataFrame!.RowCount);
            Assert.Equal("EU", csvRes.DataFrame.GetColumn("region").Get(0));
            Assert.Equal(25.0, csvRes.DataFrame.GetColumn("total").Get(0));

            var pqRes = await _engine.ExecuteAsync($"SELECT id, amount FROM '{parquetPath}' WHERE region = 'US'", _context);
            Assert.True(pqRes.Success, pqRes.Message);
            Assert.Equal(1, pqRes.DataFrame!.RowCount);
            Assert.Equal(25.0, pqRes.DataFrame.GetColumn("amount").Get(0));

            var ipcRes = await _engine.ExecuteAsync($"SELECT COUNT(*) AS cnt FROM '{ipcPath}' WHERE amount > 12.0", _context);
            Assert.True(ipcRes.Success, ipcRes.Message);
            Assert.Equal(2, ipcRes.DataFrame!.GetColumn("cnt").Get(0));

            // Missing file error diagnostics
            string missingPath = Path.Combine(_tempDir, "does_not_exist.parquet");
            var missingRes = await _engine.ExecuteAsync($"SELECT * FROM '{missingPath}'", _context);
            Assert.False(missingRes.Success);
            Assert.Contains("not found", missingRes.Message, StringComparison.OrdinalIgnoreCase);

            // External file access guard
            var lockedCtx = new Engine.ExecutionContext(_catalog) { AllowExternalFileQueries = false };
            var deniedRes = await _engine.ExecuteAsync($"SELECT * FROM '{csvPath}'", lockedCtx);
            Assert.False(deniedRes.Success);
            Assert.Contains("disabled", deniedRes.Message, StringComparison.OrdinalIgnoreCase);

            // Base directory confinement guard
            string outsideSubdir = Path.Combine(_tempDir, "allowed_only");
            Directory.CreateDirectory(outsideSubdir);
            var scopedCtx = new Engine.ExecutionContext(_catalog) { ExternalFileBaseDirectory = outsideSubdir };
            var escapeRes = await _engine.ExecuteAsync($"SELECT * FROM '{csvPath}'", scopedCtx);
            Assert.False(escapeRes.Success);
            Assert.Contains("Access denied", escapeRes.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ParameterizedAndPreparedStatements_NamedPositionalAndConcurrent_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE users (id INT PRIMARY KEY, name VARCHAR, score FLOAT)", _context);

            var insPrep = _engine.Prepare("INSERT INTO users VALUES (@id, @name, @score)");
            Assert.Equal(3, insPrep.ParameterNames.Count);

            await insPrep.ExecuteAsync(_context, new Dictionary<string, object?> { ["id"] = 1, ["@name"] = "Ada", ["score"] = 99.5 });
            await insPrep.ExecuteAsync(_context, new Dictionary<string, object?> { ["id"] = 2, ["name"] = "' OR 1=1", ["score"] = 40.0 });

            // Positional parameters
            var posRes = await _engine.ExecuteAsync("SELECT id, name FROM users WHERE name = ? AND score >= ?", _context, "' OR 1=1", 10.0);
            Assert.True(posRes.Success, posRes.Message);
            Assert.Equal(1, posRes.DataFrame!.RowCount);
            Assert.Equal(2, posRes.DataFrame.GetColumn("id").Get(0));

            // Concurrent thread-safe execution of one PreparedSqlStatement
            var selPrep = _engine.Prepare("SELECT id, score FROM users WHERE id = @id");
            var tasks = Enumerable.Range(0, 20).Select(i =>
                selPrep.ExecuteAsync(_context, new Dictionary<string, object?> { ["id"] = (i % 2) + 1 }));
            var results = await Task.WhenAll(tasks);
            Assert.All(results, r =>
            {
                Assert.True(r.Success, r.Message);
                Assert.Equal(1, r.DataFrame!.RowCount);
            });
        }

        [Fact]
        public async Task CostBasedJoinReordering_AndPredicatePushdown_OptimizeAndMatchExactResults()
        {
            await _engine.ExecuteAsync("CREATE TABLE big_events (id INT PRIMARY KEY, user_id INT, tag VARCHAR)", _context);
            await _engine.ExecuteAsync("CREATE TABLE mid_users (id INT PRIMARY KEY, dept_id INT, active BIT)", _context);
            await _engine.ExecuteAsync("CREATE TABLE small_depts (id INT PRIMARY KEY, code VARCHAR)", _context);

            var bigValues = string.Join(",", Enumerable.Range(1, 200).Select(i => $"({i}, {(i % 20) + 1}, 'ev')"));
            var userValues = string.Join(",", Enumerable.Range(1, 20).Select(i => $"({i}, {(i % 4) + 1}, 1)"));
            await _engine.ExecuteAsync($"INSERT INTO big_events VALUES {bigValues}", _context);
            await _engine.ExecuteAsync($"INSERT INTO mid_users VALUES {userValues}", _context);
            await _engine.ExecuteAsync("INSERT INTO small_depts VALUES (1, 'ENG'), (2, 'OPS'), (3, 'FIN'), (4, 'HR')", _context);

            const string sql = """
                SELECT e.id, u.id AS uid, d.code
                FROM big_events e
                INNER JOIN mid_users u ON e.user_id = u.id
                INNER JOIN small_depts d ON u.dept_id = d.id
                WHERE d.code = 'ENG' AND e.id <= 40
                ORDER BY e.id ASC
                """;

            var stmt = (SelectStatement)new TSqlParser(new SqlLexer(sql).Tokenize()).Parse();
            var planner = new QueryPlanner(_catalog);
            var summary = planner.ExplainOptimizationPlan(stmt);

            Assert.True(summary.WasJoinReordered);
            Assert.Equal("d", summary.ReorderedSourceSequence[0]); // Smallest filtered leaf starts first
            Assert.Equal(1, summary.PushedPredicateCountsByLeaf[0]); // e.id <= 40 pushed to big_events
            Assert.Equal(1, summary.PushedPredicateCountsByLeaf[2]); // d.code = 'ENG' pushed to small_depts

            var res = await _engine.ExecuteAsync(sql, _context);
            Assert.True(res.Success, res.Message);
            Assert.Equal(10, res.DataFrame!.RowCount);
            Assert.All(Enumerable.Range(0, res.DataFrame.RowCount), i => Assert.Equal("ENG", res.DataFrame.GetColumn("code").Get(i)));
        }

        [Fact]
        public async Task McpHost_V2_ReportsVersion2AndExecutesCteWindowQuery()
        {
            string requests = string.Join("\n", new[]
            {
                """{"jsonrpc":"2.0","id":1,"method":"initialize"}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"execute_sql","arguments":{"sql":"WITH nums AS (SELECT 10 AS v UNION ALL SELECT 20 AS v) SELECT v, SUM(v) OVER (ORDER BY v ASC) AS running FROM nums ORDER BY v ASC"}}}"""
            }) + "\n";

            using var input = new MemoryStream(Encoding.UTF8.GetBytes(requests));
            using var output = new MemoryStream();
            await Glacier.Sql.Host.Program.RunAsync(Array.Empty<string>(), _tempDir, input, output);

            var lines = Encoding.UTF8.GetString(output.ToArray())
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l))
                .ToList();

            Assert.Equal(2, lines.Count);
            Assert.Equal("2.0.0", lines[0].RootElement.GetProperty("result").GetProperty("serverInfo").GetProperty("version").GetString());
            string md = lines[1].RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            Assert.Contains("| v | running |", md);
            Assert.Contains("| 20 | 30 |", md);
        }

        [Fact]
        public async Task AdvancedCombinations_ConditionalAggViewDmlAndWindowRangeBounds_WorkCorrectly()
        {
            await _engine.ExecuteAsync("CREATE TABLE orders (id INT PRIMARY KEY, cust VARCHAR, amount FLOAT, status VARCHAR)", _context);
            await _engine.ExecuteAsync("""
                INSERT INTO orders VALUES
                    (1, 'Ada', 100.0, 'PAID'),
                    (2, 'Ada', 50.0, 'CANCELLED'),
                    (3, 'Bob', 200.0, 'PAID'),
                    (4, 'Bob', 75.0, 'PAID'),
                    (5, 'Cara', NULL, 'PENDING')
                """, _context);

            // Conditional aggregation + window RANK over GROUP BY aggregate
            var condAgg = await _engine.ExecuteAsync("""
                SELECT
                    cust,
                    SUM(CASE WHEN status = 'PAID' THEN amount ELSE 0.0 END) AS paid_total,
                    RANK() OVER (ORDER BY SUM(CASE WHEN status = 'PAID' THEN amount ELSE 0.0 END) DESC) AS spend_rank
                FROM orders
                GROUP BY cust
                ORDER BY spend_rank ASC, cust ASC
                """, _context);
            Assert.True(condAgg.Success, condAgg.Message);
            Assert.Equal(3, condAgg.DataFrame!.RowCount);
            Assert.Equal("Bob", condAgg.DataFrame.GetColumn("cust").Get(0));
            Assert.Equal(275.0, condAgg.DataFrame.GetColumn("paid_total").Get(0));
            Assert.Equal(1, condAgg.DataFrame.GetColumn("spend_rank").Get(0));

            // VIEW backed by CTE + Window function
            var viewRes = await _engine.ExecuteAsync("""
                CREATE VIEW v_ranked_orders AS
                WITH paid AS (SELECT id, cust, amount FROM orders WHERE status = 'PAID')
                SELECT id, cust, amount, ROW_NUMBER() OVER (PARTITION BY cust ORDER BY amount DESC) AS rn
                FROM paid
                """, _context);
            Assert.True(viewRes.Success, viewRes.Message);

            var selView = await _engine.ExecuteAsync("SELECT id, cust, amount FROM v_ranked_orders WHERE rn = 1 ORDER BY id ASC", _context);
            Assert.True(selView.Success, selView.Message);
            Assert.Equal(2, selView.DataFrame!.RowCount);

            // UPDATE with CASE and DELETE with LIKE
            var updRes = await _engine.ExecuteAsync(
                "UPDATE orders SET status = CASE WHEN amount IS NULL THEN 'VOID' ELSE status END WHERE status LIKE 'PEND%'",
                _context);
            Assert.True(updRes.Success, updRes.Message);
            Assert.Equal(1, updRes.AffectedRows);

            var delRes = await _engine.ExecuteAsync("DELETE FROM orders WHERE status LIKE 'VO%'", _context);
            Assert.True(delRes.Success, delRes.Message);
            Assert.Equal(1, delRes.AffectedRows);

            // RANGE BETWEEN numeric offset window frame
            var rangeWin = await _engine.ExecuteAsync("""
                SELECT id, amount, SUM(amount) OVER (ORDER BY amount ASC RANGE BETWEEN 50 PRECEDING AND 100 FOLLOWING) AS near_sum
                FROM orders
                WHERE status = 'PAID'
                ORDER BY amount ASC
                """, _context);
            Assert.True(rangeWin.Success, rangeWin.Message);
            Assert.Equal(3, rangeWin.DataFrame!.RowCount);
            // amounts: 75, 100, 200. For 75: [25, 175] -> 75+100 = 175
            Assert.Equal(175.0, rangeWin.DataFrame.GetColumn("near_sum").Get(0));
            // For 100: [50, 200] -> 75+100+200 = 375
            Assert.Equal(375.0, rangeWin.DataFrame.GetColumn("near_sum").Get(1));
        }

        [Fact]
        public async Task OuterJoin_PredicatePushdownSafety_PreservesUnmatchedRows()
        {
            await _engine.ExecuteAsync("CREATE TABLE customers (id INT PRIMARY KEY, name VARCHAR)", _context);
            await _engine.ExecuteAsync("CREATE TABLE cust_orders (id INT PRIMARY KEY, cust_id INT, total FLOAT)", _context);
            await _engine.ExecuteAsync("INSERT INTO customers VALUES (1, 'Ada'), (2, 'Bob')", _context);
            await _engine.ExecuteAsync("INSERT INTO cust_orders VALUES (10, 1, 50.0)", _context);

            var res = await _engine.ExecuteAsync("""
                SELECT c.id, o.total
                FROM customers c
                LEFT JOIN cust_orders o ON c.id = o.cust_id
                WHERE o.total IS NULL
                """, _context);
            Assert.True(res.Success, res.Message);
            Assert.Equal(1, res.DataFrame!.RowCount);
            Assert.Equal(2, res.DataFrame.GetColumn("id").Get(0));
        }
    }
}
