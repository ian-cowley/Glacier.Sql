namespace Glacier.Sql.Tests;

using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;
using Glacier.Sql.Host.Mcp;
using Glacier.Sql.Parser;
using Xunit;

public sealed class Wave1bHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Wave1bHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_sql_wave1b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task SqlMcpServer_DeniesExternalFileQueriesByDefault()
    {
        string outsideCsv = Path.Combine(_tempDir, "secret.csv");
        File.WriteAllText(outsideCsv, "id,val\n1,sensitive\n");

        using var catalog = new CatalogManager(Path.Combine(_tempDir, "db"));
        var engine = new SqlEngine(catalog);
        string sql = $"SELECT * FROM '{outsideCsv.Replace("'", "''")}'";
        string req = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\"execute_sql\",\"arguments\":{\"sql\":" + JsonSerializer.Serialize(sql) + "}}}\n";

        using var input = new MemoryStream(Encoding.UTF8.GetBytes(req));
        using var output = new MemoryStream();
        using var server = new SqlMcpServer(catalog, engine, input, output);
        await server.RunAsync();

        string response = Encoding.UTF8.GetString(output.ToArray());
        using var doc = JsonDocument.Parse(response.Trim());
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Contains("disabled", doc.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CatalogManager_RejectsPathTraversalAndReservedTableNames()
    {
        using var catalog = new CatalogManager(Path.Combine(_tempDir, "cat"));
        var cols = new System.Collections.Generic.List<ColumnMetadata> { new() { Name = "id", DataType = "INT" } };

        Assert.Throws<ArgumentException>(() => catalog.AddTable("..\\..\\evil", cols));
        Assert.Throws<ArgumentException>(() => catalog.AddTable("a/b", cols));
        Assert.Throws<ArgumentException>(() => catalog.AddTable("NUL", cols));
        Assert.Throws<ArgumentException>(() => catalog.AddTable("CON.tbl", cols));
    }

    [Fact]
    public void SqlLexer_RejectsUnterminatedStringAndBracketIdentifier()
    {
        var strTokens = new SqlLexer("SELECT 'unterminated").Tokenize();
        Assert.Contains(strTokens, t => t.Type == TokenType.Invalid);

        var idTokens = new SqlLexer("SELECT [unterminated").Tokenize();
        Assert.Contains(idTokens, t => t.Type == TokenType.Invalid);
    }

    [Fact]
    public void TSqlParser_DeeplyNestedParens_ThrowsSqlSyntaxExceptionInsteadOfStackOverflow()
    {
        string sql = "SELECT " + new string('(', 200) + "1" + new string(')', 200);
        var tokens = new SqlLexer(sql).Tokenize();
        var parser = new TSqlParser(tokens);
        Assert.Throws<SqlSyntaxException>(() => parser.Parse());
    }

    [Fact]
    public async Task RecursiveCte_MaxRecursionZero_RespectsHostLimit()
    {
        using var catalog = new CatalogManager(Path.Combine(_tempDir, "cte"));
        var engine = new SqlEngine(catalog);
        var ctx = new Engine.ExecutionContext(catalog) { MaxRecursionDepth = 5 };
        string sql = "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 50) SELECT n FROM c OPTION (MAXRECURSION 0)";
        var res = await engine.ExecuteAsync(sql, ctx);
        Assert.False(res.Success);
        Assert.Contains("maximum recursion depth", res.Message, StringComparison.OrdinalIgnoreCase);
    }
}
