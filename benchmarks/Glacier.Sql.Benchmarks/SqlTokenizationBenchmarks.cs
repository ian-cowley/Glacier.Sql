namespace Glacier.Sql.Benchmarks;

using System.Collections.Generic;
using BenchmarkDotNet.Attributes;
using Glacier.Sql.Parser;

[MemoryDiagnoser]
public class SqlTokenizationBenchmarks
{
    private const string SimpleSelectSql = 
        "SELECT id, name, salary FROM Employees WHERE salary > 50000;";

    private const string ComplexJoinSql = 
        "SELECT e.id, e.name, d.dept_name, SUM(s.amount) FROM Employees e " +
        "INNER JOIN Departments d ON e.dept_id = d.id " +
        "LEFT JOIN Sales s ON e.id = s.emp_id " +
        "WHERE e.status = 'ACTIVE' " +
        "GROUP BY e.id, e.name, d.dept_name " +
        "ORDER BY e.name ASC;";

    private const string InsertBatchSql = 
        "INSERT INTO Customers (id, name, balance, active) VALUES (101, 'Jane Doe', 1520.50, 1);";

    private const string DdlCreateTableSql = 
        "CREATE TABLE Orders (id INT PRIMARY KEY, customer_id INT NOT NULL, order_date DATETIME, total FLOAT CHECK (total >= 0));";

    private const string V2AnalyticalSql =
        "WITH dept_stats AS (SELECT dept_id, SUM(salary) AS total_sal FROM Employees GROUP BY dept_id) " +
        "SELECT e.id, e.name, ROW_NUMBER() OVER (PARTITION BY e.dept_id ORDER BY e.salary DESC) AS rn, " +
        "CASE WHEN e.salary >= 100000 THEN 'High' ELSE COALESCE(e.status, 'Unknown') END AS band " +
        "FROM Employees e INNER JOIN dept_stats d ON e.dept_id = d.dept_id WHERE e.salary BETWEEN 40000 AND 200000;";

    [Benchmark(Baseline = true)]
    public List<Token> TokenizeSimpleSelect()
    {
        var lexer = new SqlLexer(SimpleSelectSql);
        return lexer.Tokenize();
    }

    [Benchmark]
    public List<Token> TokenizeComplexJoin()
    {
        var lexer = new SqlLexer(ComplexJoinSql);
        return lexer.Tokenize();
    }

    [Benchmark]
    public List<Token> TokenizeInsertBatch()
    {
        var lexer = new SqlLexer(InsertBatchSql);
        return lexer.Tokenize();
    }

    [Benchmark]
    public List<Token> TokenizeDdlCreateTable()
    {
        var lexer = new SqlLexer(DdlCreateTableSql);
        return lexer.Tokenize();
    }

    [Benchmark]
    public List<Token> TokenizeV2AnalyticalQuery()
    {
        var lexer = new SqlLexer(V2AnalyticalSql);
        return lexer.Tokenize();
    }
}
