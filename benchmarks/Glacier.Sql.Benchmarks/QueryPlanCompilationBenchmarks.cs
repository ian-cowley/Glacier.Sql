namespace Glacier.Sql.Benchmarks;

using System;
using System.Collections.Generic;
using System.IO;
using BenchmarkDotNet.Attributes;
using Glacier.Polaris;
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;
using Glacier.Sql.Parser;

[MemoryDiagnoser]
public class QueryPlanCompilationBenchmarks
{
    private string _tempDir = null!;
    private CatalogManager _catalog = null!;
    private QueryPlanner _planner = null!;

    private SelectStatement _simpleSelectAst = null!;
    private SelectStatement _complexJoinAst = null!;
    private SelectStatement _aggregateGroupByAst = null!;
    private SelectStatement _v2CteWindowAst = null!;
    private SelectStatement _v2ReorderedJoinAst = null!;
    private SqlExpression _scalarExpr = null!;
    private SqlExpression _predicateExpr = null!;

    private SqlEngine _engine = null!;
    private Engine.ExecutionContext _context = null!;
    private PreparedSqlStatement _preparedSelect = null!;

    [GlobalSetup]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "GlacierSqlBdn_" + Guid.NewGuid().ToString("N"));
        _catalog = new CatalogManager(_tempDir);
        _planner = new QueryPlanner(_catalog);

        // Setup schemas
        var empCols = new List<ColumnMetadata>
        {
            new() { Name = "id", DataType = "INT", IsPrimaryKey = true, IsNullable = false },
            new() { Name = "name", DataType = "VARCHAR", IsNullable = false },
            new() { Name = "salary", DataType = "FLOAT", IsNullable = false },
            new() { Name = "dept_id", DataType = "INT", IsNullable = false },
            new() { Name = "status", DataType = "VARCHAR", IsNullable = false }
        };
        _catalog.AddTable("Employees", empCols);
        TableStorage.InitializeTable(_catalog.GetTable("Employees")!.BackingFile, empCols);

        var deptCols = new List<ColumnMetadata>
        {
            new() { Name = "id", DataType = "INT", IsPrimaryKey = true, IsNullable = false },
            new() { Name = "dept_name", DataType = "VARCHAR", IsNullable = false }
        };
        _catalog.AddTable("Departments", deptCols);
        TableStorage.InitializeTable(_catalog.GetTable("Departments")!.BackingFile, deptCols);

        var salesCols = new List<ColumnMetadata>
        {
            new() { Name = "id", DataType = "INT", IsPrimaryKey = true, IsNullable = false },
            new() { Name = "emp_id", DataType = "INT", IsNullable = false },
            new() { Name = "amount", DataType = "FLOAT", IsNullable = false }
        };
        _catalog.AddTable("Sales", salesCols);
        TableStorage.InitializeTable(_catalog.GetTable("Sales")!.BackingFile, salesCols);

        // Pre-parse ASTs
        const string simpleSelect = "SELECT id, name, salary FROM Employees WHERE salary > 50000;";
        _simpleSelectAst = (SelectStatement)new TSqlParser(new SqlLexer(simpleSelect).Tokenize()).Parse();

        const string complexJoin = 
            "SELECT e.id, e.name, d.dept_name FROM Employees e " +
            "INNER JOIN Departments d ON e.dept_id = d.id " +
            "WHERE e.salary > 50000;";
        _complexJoinAst = (SelectStatement)new TSqlParser(new SqlLexer(complexJoin).Tokenize()).Parse();

        const string aggregateGroupBy = 
            "SELECT dept_id, SUM(salary) AS total_sal, AVG(salary) AS avg_sal, COUNT(id) AS emp_count " +
            "FROM Employees GROUP BY dept_id;";
        _aggregateGroupByAst = (SelectStatement)new TSqlParser(new SqlLexer(aggregateGroupBy).Tokenize()).Parse();

        // Pre-parse expressions
        _scalarExpr = new TSqlParser(new SqlLexer("(salary * 1.1) + 500.0").Tokenize()).ParseExpression(0);
        _predicateExpr = new TSqlParser(new SqlLexer("salary > 50000 AND status = 'ACTIVE'").Tokenize()).ParseExpression(0);

        const string v2CteWindow =
            "WITH dept_stats AS (SELECT dept_id, SUM(salary) AS total_sal FROM Employees GROUP BY dept_id) " +
            "SELECT e.id, ROW_NUMBER() OVER (PARTITION BY e.dept_id ORDER BY e.salary DESC) AS rn " +
            "FROM Employees e INNER JOIN dept_stats d ON e.dept_id = d.dept_id;";
        _v2CteWindowAst = (SelectStatement)new TSqlParser(new SqlLexer(v2CteWindow).Tokenize()).Parse();

        const string v2ReorderedJoin =
            "SELECT s.id, e.name, d.dept_name FROM Sales s " +
            "INNER JOIN Employees e ON s.emp_id = e.id " +
            "INNER JOIN Departments d ON e.dept_id = d.id " +
            "WHERE d.dept_name = 'Eng';";
        _v2ReorderedJoinAst = (SelectStatement)new TSqlParser(new SqlLexer(v2ReorderedJoin).Tokenize()).Parse();

        _engine = new SqlEngine(_catalog);
        _context = new Engine.ExecutionContext(_catalog);
        var empRows = string.Join(",", System.Linq.Enumerable.Range(1, 200).Select(i => $"({i}, 'Emp{i}', {40000.0 + i * 250}, {(i % 5) + 1}, 'ACTIVE')"));
        _engine.ExecuteAsync($"INSERT INTO Employees VALUES {empRows}", _context).GetAwaiter().GetResult();
        _engine.ExecuteAsync("INSERT INTO Departments VALUES (1,'Eng'),(2,'Sales'),(3,'Ops'),(4,'Fin'),(5,'HR')", _context).GetAwaiter().GetResult();

        _preparedSelect = _engine.Prepare("SELECT id, name, salary FROM Employees WHERE dept_id = @dept AND salary >= @minSal;");
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }
    }

    [Benchmark(Baseline = true)]
    public LazyFrame PlanSimpleSelect()
    {
        return _planner.PlanQuery(_simpleSelectAst);
    }

    [Benchmark]
    public LazyFrame PlanComplexJoin()
    {
        return _planner.PlanQuery(_complexJoinAst);
    }

    [Benchmark]
    public LazyFrame PlanAggregateGroupBy()
    {
        return _planner.PlanQuery(_aggregateGroupByAst);
    }

    [Benchmark]
    public Expr CompileScalarExpression()
    {
        return _planner.CompileExpression(_scalarExpr, "Employees");
    }

    [Benchmark]
    public Expr CompilePredicateExpression()
    {
        return _planner.CompileExpression(_predicateExpr, "Employees");
    }

    [Benchmark]
    public LazyFrame PlanV2CteWindow()
    {
        return _planner.PlanQuery(_v2CteWindowAst);
    }

    [Benchmark]
    public LazyFrame PlanV2CostReorderedJoin()
    {
        return _planner.PlanQuery(_v2ReorderedJoinAst);
    }

    [Benchmark]
    public int ExecuteV2WindowPartition()
    {
        var res = _engine.ExecuteAsync(
            "SELECT id, ROW_NUMBER() OVER (PARTITION BY dept_id ORDER BY salary DESC) AS rn, SUM(salary) OVER (PARTITION BY dept_id ORDER BY id ASC) AS run_sal FROM Employees;",
            _context).GetAwaiter().GetResult();
        return res.DataFrame!.RowCount;
    }

    [Benchmark]
    public int ExecuteV2PreparedStatement()
    {
        var res = _preparedSelect.ExecuteAsync(_context, new Dictionary<string, object?> { ["dept"] = 1, ["minSal"] = 50000.0 }).GetAwaiter().GetResult();
        return res.DataFrame!.RowCount;
    }

    [Benchmark]
    public int ExecuteV2SetOperation()
    {
        var res = _engine.ExecuteAsync(
            "SELECT id, name FROM Employees WHERE dept_id = 1 UNION SELECT id, name FROM Employees WHERE dept_id = 2;",
            _context).GetAwaiter().GetResult();
        return res.DataFrame!.RowCount;
    }
}
