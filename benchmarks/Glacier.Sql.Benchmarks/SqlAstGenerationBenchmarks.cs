namespace Glacier.Sql.Benchmarks;

using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Glacier.Sql.Parser;

[MemoryDiagnoser]
public class SqlAstGenerationBenchmarks
{
    private List<Token> _simpleSelectTokens = null!;
    private List<Token> _complexJoinTokens = null!;
    private List<Token> _insertBatchTokens = null!;
    private List<Token> _ddlCreateTableTokens = null!;
    private List<Token> _v2AnalyticalTokens = null!;

    [GlobalSetup]
    public void Setup()
    {
        const string simpleSelect = 
            "SELECT id, name, salary FROM Employees WHERE salary > 50000;";

        const string complexJoin = 
            "SELECT e.id, e.name, d.dept_name, SUM(s.amount) FROM Employees e " +
            "INNER JOIN Departments d ON e.dept_id = d.id " +
            "LEFT JOIN Sales s ON e.id = s.emp_id " +
            "WHERE e.status = 'ACTIVE' " +
            "GROUP BY e.id, e.name, d.dept_name " +
            "ORDER BY e.name ASC;";

        const string insertBatch = 
            "INSERT INTO Customers (id, name, balance, active) VALUES (101, 'Jane Doe', 1520.50, 1);";

        const string ddlCreateTable = 
            "CREATE TABLE Orders (id INT PRIMARY KEY, customer_id INT NOT NULL, order_date DATETIME, total FLOAT CHECK (total >= 0));";

        const string v2Analytical =
            "WITH dept_stats AS (SELECT dept_id, SUM(salary) AS total_sal FROM Employees GROUP BY dept_id) " +
            "SELECT e.id, e.name, ROW_NUMBER() OVER (PARTITION BY e.dept_id ORDER BY e.salary DESC) AS rn, " +
            "CASE WHEN e.salary >= 100000 THEN 'High' ELSE COALESCE(e.status, 'Unknown') END AS band " +
            "FROM Employees e INNER JOIN dept_stats d ON e.dept_id = d.id WHERE e.salary BETWEEN 40000 AND 200000;";

        _simpleSelectTokens = new SqlLexer(simpleSelect).Tokenize();
        _complexJoinTokens = new SqlLexer(complexJoin).Tokenize();
        _insertBatchTokens = new SqlLexer(insertBatch).Tokenize();
        _ddlCreateTableTokens = new SqlLexer(ddlCreateTable).Tokenize();
        _v2AnalyticalTokens = new SqlLexer(v2Analytical).Tokenize();
    }

    [Benchmark(Baseline = true)]
    public SqlStatement ParseSimpleSelectAst()
    {
        var parser = new TSqlParser(_simpleSelectTokens);
        return parser.Parse();
    }

    [Benchmark]
    public SqlStatement ParseComplexJoinAst()
    {
        var parser = new TSqlParser(_complexJoinTokens);
        return parser.Parse();
    }

    [Benchmark]
    public SqlStatement ParseInsertBatchAst()
    {
        var parser = new TSqlParser(_insertBatchTokens);
        return parser.Parse();
    }

    [Benchmark]
    public SqlStatement ParseDdlCreateTableAst()
    {
        var parser = new TSqlParser(_ddlCreateTableTokens);
        return parser.Parse();
    }

    [Benchmark]
    public SqlStatement ParseV2AnalyticalAst()
    {
        var parser = new TSqlParser(_v2AnalyticalTokens);
        return parser.Parse();
    }
}
