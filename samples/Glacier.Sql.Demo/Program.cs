using System;
using System.Collections.Generic;
using System.IO;
using Glacier.Polaris;
using Glacier.Polaris.Data;
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;

string demoDir = Path.Combine(Path.GetTempPath(), "GlacierSqlDemo_" + Guid.NewGuid().ToString("N"));
try
{
    using var df = new DataFrame(new ISeries[]
    {
        new Int32Series("OrderId", new[] { 101, 102, 103, 104, 105 }),
        Utf8StringSeries.FromStrings("Region", new[] { "North", "South", "North", "West", "South" }),
        new Float64Series("Revenue", new[] { 125.50, 210.00, 89.25, 340.00, 145.75 })
    });

    using var catalog = new CatalogManager(demoDir);
    catalog.AddTable("sales", new List<ColumnMetadata>
    {
        new() { Name = "OrderId", DataType = "INT", IsNullable = false, IsPrimaryKey = true },
        new() { Name = "Region", DataType = "VARCHAR", IsNullable = false },
        new() { Name = "Revenue", DataType = "FLOAT", IsNullable = false }
    });

    TableMetadata meta = catalog.GetTable("sales")!;
    TableStorage.WriteTable(df, meta.BackingFile, catalog.BufferPool);

    var engine = new SqlEngine(catalog);
    var context = new Glacier.Sql.Engine.ExecutionContext(catalog);

    ExecuteResult res = await engine.ExecuteAsync(
        "SELECT Region, COUNT(OrderId) AS OrderCount, SUM(Revenue) AS TotalRevenue " +
        "FROM sales GROUP BY Region ORDER BY TotalRevenue DESC;",
        context);

    if (!res.Success || res.DataFrame is null)
    {
        Console.Error.WriteLine($"Query failed: {res.Message}");
        return 1;
    }

    Console.WriteLine($"Glacier.Sql Demo — {res.DataFrame.RowCount} grouped regions:");
    var dict = res.DataFrame.ToDictionary();
    for (int i = 0; i < res.DataFrame.RowCount; i++)
    {
        Console.WriteLine($"  {dict["Region"][i],-8} | Orders={dict["OrderCount"][i]} | Total={dict["TotalRevenue"][i]}");
    }
    return 0;
}
finally
{
    if (Directory.Exists(demoDir))
    {
        try { Directory.Delete(demoDir, recursive: true); } catch { }
    }
}
