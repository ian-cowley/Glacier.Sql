using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Glacier.Polaris;
using Glacier.Polaris.Data;
using Glacier.Sql.Catalog;
using Glacier.Sql.Engine;
using Xunit;
using SqlExecContext = Glacier.Sql.Engine.ExecutionContext;

namespace Glacier.Sql.Tests;

public sealed class Utf8ViewSqlTests : IDisposable
{
    private readonly string _tempDir;
    private readonly CatalogManager _catalog;
    private readonly SqlEngine _engine;
    private readonly SqlExecContext _ctx;

    public Utf8ViewSqlTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "GlacierSqlUtf8ViewTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _catalog = new CatalogManager(_tempDir);
        _engine = new SqlEngine(_catalog);
        _ctx = new SqlExecContext(_catalog);
    }

    public void Dispose()
    {
        _catalog.Dispose();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private void RegisterSampleCities()
    {
        using var df = new DataFrame(new ISeries[]
        {
            new Int32Series("id", new[] { 1, 2, 3, 4, 5, 6, 7, 8 }),
            Utf8ViewSeries.FromStrings("city", new string?[]
            {
                "London",
                "Paris",
                "aaaa_alpha_long_1",
                "aaaa_alpha_long_2",
                "100%_match_val",
                "東京タワー_展望台_チケット",
                null,
                "😀_rocket_city"
            }),
            Utf8ViewSeries.FromStrings("grp", new string?[]
            {
                "eu", "eu", "long", "long", "sym", "jp", "eu", "emoji"
            }),
            new Int32Series("score", new[] { 10, 20, 30, 40, 50, 60, 70, 80 })
        });
        _engine.RegisterDataFrame("cities", df);
    }

    [Fact]
    public async Task Where_Comparisons_Like_NotLike_Escape_And_Null3vl_WorkOnUtf8View()
    {
        RegisterSampleCities();

        // Exact equality & scalar reversed order
        var eq = await _engine.ExecuteAsync("SELECT id, city FROM cities WHERE city = 'aaaa_alpha_long_1'", _ctx);
        Assert.True(eq.Success, eq.Message);
        Assert.Equal(1, eq.DataFrame!.RowCount);
        Assert.Equal(3, eq.DataFrame.GetColumn("id").Get(0));

        var revEq = await _engine.ExecuteAsync("SELECT id FROM cities WHERE 'London' = city", _ctx);
        Assert.True(revEq.Success, revEq.Message);
        Assert.Equal(1, revEq.DataFrame!.RowCount);
        Assert.Equal(1, revEq.DataFrame.GetColumn("id").Get(0));

        // Ordered comparisons & NULL exclusion
        var lt = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city < 'Paris' ORDER BY id", _ctx);
        Assert.True(lt.Success, lt.Message);
        Assert.Equal(new[] { 1, 5 }, Enumerable.Range(0, lt.DataFrame!.RowCount).Select(i => (int)lt.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var nullLitCmp = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city = NULL", _ctx);
        Assert.True(nullLitCmp.Success, nullLitCmp.Message);
        Assert.Equal(0, nullLitCmp.DataFrame!.RowCount);

        // LIKE fast paths: exact, all-wildcard, short prefix, >4B prefix, suffix, substring, general, ESCAPE, NOT LIKE
        var likeExact = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE 'Paris'", _ctx);
        Assert.True(likeExact.Success, likeExact.Message);
        Assert.Equal(new[] { 2 }, Enumerable.Range(0, likeExact.DataFrame!.RowCount).Select(i => (int)likeExact.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeAll = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '%'", _ctx);
        Assert.True(likeAll.Success, likeAll.Message);
        Assert.Equal(7, likeAll.DataFrame!.RowCount); // excludes NULL row 7

        var likeEmojiGeneral = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '😀__%'", _ctx);
        Assert.True(likeEmojiGeneral.Success, likeEmojiGeneral.Message);
        Assert.Equal(new[] { 8 }, Enumerable.Range(0, likeEmojiGeneral.DataFrame!.RowCount).Select(i => (int)likeEmojiGeneral.DataFrame.GetColumn("id").Get(i)!).ToArray());

        // MatchLikePattern operates on UTF-16 chars, so the surrogate-pair emoji '😀' occupies 2 chars before '_rocket%'.
        var likeEmojiPrefix = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '😀_rocket%'", _ctx);
        Assert.True(likeEmojiPrefix.Success, likeEmojiPrefix.Message);
        Assert.Equal(new[] { 8 }, Enumerable.Range(0, likeEmojiPrefix.DataFrame!.RowCount).Select(i => (int)likeEmojiPrefix.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeColumnPat = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '%' + grp + '%'", _ctx);
        Assert.True(likeColumnPat.Success, likeColumnPat.Message);
        Assert.Equal(new[] { 3, 4 }, Enumerable.Range(0, likeColumnPat.DataFrame!.RowCount).Select(i => (int)likeColumnPat.DataFrame.GetColumn("id").Get(i)!).ToArray());

        // Reversed ordered comparisons, inequality, IS NULL / IS NOT NULL
        var revGt = await _engine.ExecuteAsync("SELECT id FROM cities WHERE 'Paris' > city ORDER BY id", _ctx);
        Assert.True(revGt.Success, revGt.Message);
        Assert.Equal(new[] { 1, 5 }, Enumerable.Range(0, revGt.DataFrame!.RowCount).Select(i => (int)revGt.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var revGe = await _engine.ExecuteAsync("SELECT id FROM cities WHERE 'Paris' >= city ORDER BY id", _ctx);
        Assert.True(revGe.Success, revGe.Message);
        Assert.Equal(new[] { 1, 2, 5 }, Enumerable.Range(0, revGe.DataFrame!.RowCount).Select(i => (int)revGe.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var revLe = await _engine.ExecuteAsync("SELECT id FROM cities WHERE 'Paris' <= city ORDER BY id", _ctx);
        Assert.True(revLe.Success, revLe.Message);
        Assert.Equal(new[] { 2, 3, 4, 6, 8 }, Enumerable.Range(0, revLe.DataFrame!.RowCount).Select(i => (int)revLe.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var neq = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city <> 'Paris' ORDER BY id", _ctx);
        Assert.True(neq.Success, neq.Message);
        Assert.Equal(new[] { 1, 3, 4, 5, 6, 8 }, Enumerable.Range(0, neq.DataFrame!.RowCount).Select(i => (int)neq.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var isNull = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city IS NULL", _ctx);
        Assert.True(isNull.Success, isNull.Message);
        Assert.Equal(new[] { 7 }, Enumerable.Range(0, isNull.DataFrame!.RowCount).Select(i => (int)isNull.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var isNotNull = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city IS NOT NULL", _ctx);
        Assert.True(isNotNull.Success, isNotNull.Message);
        Assert.Equal(7, isNotNull.DataFrame!.RowCount);

        // LIKE edge cases: "", "%%", "_", "a%b%c", trailing dangling escape, LIKE NULL / NOT LIKE NULL, ESCAPE '%'
        var likeEmpty = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE ''", _ctx);
        Assert.True(likeEmpty.Success, likeEmpty.Message);
        Assert.Equal(0, likeEmpty.DataFrame!.RowCount);

        var likeDoublePct = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '%%'", _ctx);
        Assert.True(likeDoublePct.Success, likeDoublePct.Message);
        Assert.Equal(7, likeDoublePct.DataFrame!.RowCount);

        var likeSingleUnderscore = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '_'", _ctx);
        Assert.True(likeSingleUnderscore.Success, likeSingleUnderscore.Message);
        Assert.Equal(0, likeSingleUnderscore.DataFrame!.RowCount);

        var likeMultiPct = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE 'a%alpha%1'", _ctx);
        Assert.True(likeMultiPct.Success, likeMultiPct.Message);
        Assert.Equal(new[] { 3 }, Enumerable.Range(0, likeMultiPct.DataFrame!.RowCount).Select(i => (int)likeMultiPct.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeDanglingEsc = await _engine.ExecuteAsync(@"SELECT id FROM cities WHERE city LIKE 'London\' ESCAPE '\'", _ctx);
        Assert.True(likeDanglingEsc.Success, likeDanglingEsc.Message);
        Assert.Equal(0, likeDanglingEsc.DataFrame!.RowCount);

        var likeNullPat = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE NULL", _ctx);
        Assert.True(likeNullPat.Success, likeNullPat.Message);
        Assert.Equal(0, likeNullPat.DataFrame!.RowCount);

        var notLikeNullPat = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city NOT LIKE NULL", _ctx);
        Assert.True(notLikeNullPat.Success, notLikeNullPat.Message);
        Assert.Equal(0, notLikeNullPat.DataFrame!.RowCount);

        var likeEscPct = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '100%%' ESCAPE '%'", _ctx);
        Assert.True(likeEscPct.Success, likeEscPct.Message);
        Assert.Equal(0, likeEscPct.DataFrame!.RowCount);

        var likeShortPrefix = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE 'L%'", _ctx);
        Assert.True(likeShortPrefix.Success, likeShortPrefix.Message);
        Assert.Equal(new[] { 1 }, Enumerable.Range(0, likeShortPrefix.DataFrame!.RowCount).Select(i => (int)likeShortPrefix.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeLongPrefix = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE 'aaaa_alpha%' ORDER BY id", _ctx);
        Assert.True(likeLongPrefix.Success, likeLongPrefix.Message);
        Assert.Equal(new[] { 3, 4 }, Enumerable.Range(0, likeLongPrefix.DataFrame!.RowCount).Select(i => (int)likeLongPrefix.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeSuffix = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '%long_2'", _ctx);
        Assert.True(likeSuffix.Success, likeSuffix.Message);
        Assert.Equal(new[] { 4 }, Enumerable.Range(0, likeSuffix.DataFrame!.RowCount).Select(i => (int)likeSuffix.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeContains = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE '%展望台%'", _ctx);
        Assert.True(likeContains.Success, likeContains.Message);
        Assert.Equal(new[] { 6 }, Enumerable.Range(0, likeContains.DataFrame!.RowCount).Select(i => (int)likeContains.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeGeneral = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city LIKE 'L_n%n'", _ctx);
        Assert.True(likeGeneral.Success, likeGeneral.Message);
        Assert.Equal(new[] { 1 }, Enumerable.Range(0, likeGeneral.DataFrame!.RowCount).Select(i => (int)likeGeneral.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var likeEsc = await _engine.ExecuteAsync(@"SELECT id FROM cities WHERE city LIKE '100\%\_match%' ESCAPE '\'", _ctx);
        Assert.True(likeEsc.Success, likeEsc.Message);
        Assert.Equal(new[] { 5 }, Enumerable.Range(0, likeEsc.DataFrame!.RowCount).Select(i => (int)likeEsc.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var notLike = await _engine.ExecuteAsync("SELECT id FROM cities WHERE city NOT LIKE 'aaaa%' ORDER BY id", _ctx);
        Assert.True(notLike.Success, notLike.Message);
        Assert.Equal(new[] { 1, 2, 5, 6, 8 }, Enumerable.Range(0, notLike.DataFrame!.RowCount).Select(i => (int)notLike.DataFrame.GetColumn("id").Get(i)!).ToArray());

        var notWrapLike = await _engine.ExecuteAsync("SELECT id FROM cities WHERE NOT (city LIKE 'Lon%') ORDER BY id", _ctx);
        Assert.True(notWrapLike.Success, notWrapLike.Message);
        Assert.Equal(new[] { 2, 3, 4, 5, 6, 8 }, Enumerable.Range(0, notWrapLike.DataFrame!.RowCount).Select(i => (int)notWrapLike.DataFrame.GetColumn("id").Get(i)!).ToArray());
    }

    [Fact]
    public async Task Case_Coalesce_NullIf_Concat_GroupBy_OrderBy_Distinct_Join_And_Window_WorkOnUtf8View()
    {
        RegisterSampleCities();

        using var otherDf = new DataFrame(new ISeries[]
        {
            Utf8StringSeries.FromStrings("city", new string?[] { "London", "aaaa_alpha_long_2", "Berlin" }),
            new Int32Series("pop", new[] { 9, 4, 3 })
        });
        _engine.RegisterDataFrame("pops", otherDf);

        // CASE, COALESCE, NULLIF, + concat (literal and column-to-column)
        var exprRes = await _engine.ExecuteAsync(
            "SELECT id, COALESCE(city, 'UnknownCityLong') AS c_fill, CASE WHEN city IS NULL THEN 'Missing' ELSE city END AS c_case, NULLIF(city, 'Paris') AS c_nullif, city + '!' AS c_bang, city + grp AS c_pair FROM cities ORDER BY id",
            _ctx);
        Assert.True(exprRes.Success, exprRes.Message);
        Assert.Equal("London", exprRes.DataFrame!.GetColumn("c_fill").Get(0));
        Assert.Equal("UnknownCityLong", exprRes.DataFrame.GetColumn("c_fill").Get(6));
        Assert.Equal("Missing", exprRes.DataFrame.GetColumn("c_case").Get(6));
        Assert.Equal("aaaa_alpha_long_1", exprRes.DataFrame.GetColumn("c_case").Get(2));
        Assert.Null(exprRes.DataFrame.GetColumn("c_nullif").Get(1));
        Assert.Equal("Paris!", exprRes.DataFrame.GetColumn("c_bang").Get(1));
        Assert.Null(exprRes.DataFrame.GetColumn("c_bang").Get(6));
        Assert.Equal("Londoneu", exprRes.DataFrame.GetColumn("c_pair").Get(0));
        Assert.Null(exprRes.DataFrame.GetColumn("c_pair").Get(6));

        // UNION ALL between Utf8ViewSeries table and Utf8StringSeries literal
        var unionRes = await _engine.ExecuteAsync(
            "SELECT city FROM cities WHERE id <= 2 UNION ALL SELECT 'Berlin' AS city",
            _ctx);
        Assert.True(unionRes.Success, unionRes.Message);
        Assert.Equal(3, unionRes.DataFrame!.RowCount);
        Assert.Equal("London", unionRes.DataFrame.GetColumn("city").Get(0));
        Assert.Equal("Berlin", unionRes.DataFrame.GetColumn("city").Get(2));

        // GROUP BY + DISTINCT
        var gbRes = await _engine.ExecuteAsync(
            "SELECT grp, COUNT(id) AS cnt FROM cities GROUP BY grp ORDER BY grp",
            _ctx);
        Assert.True(gbRes.Success, gbRes.Message);
        Assert.Equal(5, gbRes.DataFrame!.RowCount);
        Assert.IsType<Utf8ViewSeries>(gbRes.DataFrame.GetColumn("grp"));

        var distRes = await _engine.ExecuteAsync("SELECT DISTINCT grp FROM cities ORDER BY grp", _ctx);
        Assert.True(distRes.Success, distRes.Message);
        Assert.Equal(5, distRes.DataFrame!.RowCount);

        // Mixed Utf8View <-> Utf8String INNER, LEFT, FULL OUTER JOIN
        var innerJoin = await _engine.ExecuteAsync(
            "SELECT c.id, c.city, p.pop FROM cities c INNER JOIN pops p ON c.city = p.city ORDER BY c.id",
            _ctx);
        Assert.True(innerJoin.Success, innerJoin.Message);
        Assert.Equal(2, innerJoin.DataFrame!.RowCount);

        var leftJoin = await _engine.ExecuteAsync(
            "SELECT c.id, p.pop FROM cities c LEFT JOIN pops p ON c.city = p.city ORDER BY c.id",
            _ctx);
        Assert.True(leftJoin.Success, leftJoin.Message);
        Assert.Equal(8, leftJoin.DataFrame!.RowCount);

        var outerJoin = await _engine.ExecuteAsync(
            "SELECT c.city, p.city AS p_city FROM cities c FULL OUTER JOIN pops p ON c.city = p.city",
            _ctx);
        Assert.True(outerJoin.Success, outerJoin.Message);
        Assert.Equal(9, outerJoin.DataFrame!.RowCount);

        // Window function (LAG) over Utf8ViewSeries
        var winRes = await _engine.ExecuteAsync(
            "SELECT id, city, LAG(city) OVER (PARTITION BY grp ORDER BY id) AS prev_city FROM cities ORDER BY id",
            _ctx);
        Assert.True(winRes.Success, winRes.Message);
        Assert.Null(winRes.DataFrame!.GetColumn("prev_city").Get(0));
        Assert.Equal("London", winRes.DataFrame.GetColumn("prev_city").Get(1));
        Assert.Equal("aaaa_alpha_long_1", winRes.DataFrame.GetColumn("prev_city").Get(3));
        Assert.IsType<Utf8ViewSeries>(winRes.DataFrame.GetColumn("prev_city"));
    }

    [Fact]
    public async Task Update_Delete_And_UniqueConstraint_WorkOnRegisteredUtf8ViewTable()
    {
        using var df = new DataFrame(new ISeries[]
        {
            new Int32Series("id", new[] { 1, 2, 3 }),
            Utf8ViewSeries.FromStrings("code", new string?[] { "aaaa_unique_1", "bbbb_unique_2", "cccc_unique_3" })
        });
        var cols = new System.Collections.Generic.List<ColumnMetadata>
        {
            new() { Name = "id", DataType = "INT", IsPrimaryKey = true },
            new() { Name = "code", DataType = "VARCHAR", IsUnique = true }
        };
        _engine.RegisterDataFrame("codes", df, cols);

        // Duplicate UNIQUE insert must fail cleanly (not InvalidCastException)
        var dup = await _engine.ExecuteAsync("INSERT INTO codes (id, code) VALUES (4, 'aaaa_unique_1')", _ctx);
        Assert.False(dup.Success);
        Assert.Contains("UNIQUE", dup.Message, StringComparison.OrdinalIgnoreCase);

        // Valid UPDATE preserves Utf8ViewSeries
        var upd = await _engine.ExecuteAsync("UPDATE codes SET code = 'dddd_updated_long_val' WHERE id = 2", _ctx);
        Assert.True(upd.Success, upd.Message);

        var check = await _engine.ExecuteAsync("SELECT id, code FROM codes WHERE id = 2", _ctx);
        Assert.True(check.Success, check.Message);
        Assert.IsType<Utf8ViewSeries>(check.DataFrame!.GetColumn("code"));
        Assert.Equal("dddd_updated_long_val", check.DataFrame.GetColumn("code").Get(0));

        // DELETE
        var del = await _engine.ExecuteAsync("DELETE FROM codes WHERE id = 1", _ctx);
        Assert.True(del.Success, del.Message);

        var remain = await _engine.ExecuteAsync("SELECT id FROM codes ORDER BY id", _ctx);
        Assert.True(remain.Success, remain.Message);
        Assert.Equal(2, remain.DataFrame!.RowCount);

        // UPDATE to NULL on Utf8ViewSeries
        var updNull = await _engine.ExecuteAsync("UPDATE codes SET code = NULL WHERE id = 2", _ctx);
        Assert.True(updNull.Success, updNull.Message);
        var checkNull = await _engine.ExecuteAsync("SELECT code FROM codes WHERE id = 2", _ctx);
        Assert.True(checkNull.Success, checkNull.Message);
        Assert.Null(checkNull.DataFrame!.GetColumn("code").Get(0));

        // Valid INSERT creates a Utf8StringSeries delta chunk alongside Utf8ViewSeries base chunk
        var ins = await _engine.ExecuteAsync("INSERT INTO codes (id, code) VALUES (5, 'eeee_inserted_delta')", _ctx);
        Assert.True(ins.Success, ins.Message);
        var dupDelta = await _engine.ExecuteAsync("INSERT INTO codes (id, code) VALUES (6, 'eeee_inserted_delta')", _ctx);
        Assert.False(dupDelta.Success);
        Assert.Contains("UNIQUE", dupDelta.Message, StringComparison.OrdinalIgnoreCase);

        // Checkpoint must not materialize orphan .ipc files for ephemeral RegisterDataFrame tables
        _catalog.Checkpoint();
        Assert.False(File.Exists(Path.Combine(_tempDir, "codes.ipc")));
    }

    [Fact]
    public async Task Empty_AllNull_LagDefault_AliasOrderBy_And_RegisterDataFrameValidation_Work()
    {
        RegisterSampleCities();

        // LAG with fallback literal (mixed Utf8ViewSeries + Utf8StringSeries) and alias concat in ORDER BY
        var lagDefault = await _engine.ExecuteAsync(
            "SELECT id, city AS c, LAG(city, 1, 'fallback') OVER (PARTITION BY grp ORDER BY id) AS prev_city, city + NULL AS c_null FROM cities ORDER BY c + '!'",
            _ctx);
        Assert.True(lagDefault.Success, lagDefault.Message);
        Assert.Equal(8, lagDefault.DataFrame!.RowCount);
        Assert.All(Enumerable.Range(0, 8), i => Assert.Null(lagDefault.DataFrame.GetColumn("c_null").Get(i)));
        Assert.Contains("fallback", Enumerable.Range(0, 8).Select(i => lagDefault.DataFrame.GetColumn("prev_city").Get(i)?.ToString()));

        // Literal alias, computed materialized alias, and disambiguated JOIN column alias in ORDER BY
        var litAlias = await _engine.ExecuteAsync("SELECT id, 'hi' AS s FROM cities ORDER BY s + '!', id", _ctx);
        Assert.True(litAlias.Success, litAlias.Message);
        Assert.Equal(8, litAlias.DataFrame!.RowCount);

        var compAlias = await _engine.ExecuteAsync("SELECT id, city + 'x' AS s FROM cities ORDER BY s + '!'", _ctx);
        Assert.True(compAlias.Success, compAlias.Message);
        Assert.Equal(8, compAlias.DataFrame!.RowCount);

        using var popsDf = new DataFrame(new ISeries[]
        {
            Utf8StringSeries.FromStrings("city", new string?[] { "London", "Paris" }),
            new Int32Series("pop", new[] { 9, 2 })
        });
        _engine.RegisterDataFrame("pops_alias", popsDf);
        var joinAlias = await _engine.ExecuteAsync(
            "SELECT p.city AS pc FROM cities c INNER JOIN pops_alias p ON c.city = p.city ORDER BY pc + '!'",
            _ctx);
        Assert.True(joinAlias.Success, joinAlias.Message);
        Assert.Equal(2, joinAlias.DataFrame!.RowCount);
        Assert.Equal("London", joinAlias.DataFrame.GetColumn("pc").Get(0));
        Assert.Equal("Paris", joinAlias.DataFrame.GetColumn("pc").Get(1));

        // Empty Utf8ViewSeries table
        using var emptyDf = new DataFrame(new ISeries[]
        {
            new Int32Series("id", Array.Empty<int>()),
            Utf8ViewSeries.FromStrings("city", Array.Empty<string?>())
        });
        _engine.RegisterDataFrame("empty_cities", emptyDf);
        var emptyRes = await _engine.ExecuteAsync("SELECT id FROM empty_cities WHERE city = 'London' OR city LIKE 'L%'", _ctx);
        Assert.True(emptyRes.Success, emptyRes.Message);
        Assert.Equal(0, emptyRes.DataFrame!.RowCount);

        // All-NULL Utf8ViewSeries table
        using var allNullDf = new DataFrame(new ISeries[]
        {
            new Int32Series("id", new[] { 1, 2 }),
            Utf8ViewSeries.FromStrings("city", new string?[] { null, null })
        });
        _engine.RegisterDataFrame("null_cities", allNullDf);
        var nullRes = await _engine.ExecuteAsync(
            "SELECT id, COALESCE(city, 'none') AS c_fill, CASE WHEN city IS NULL THEN 'missing' ELSE city END AS c_case FROM null_cities WHERE city NOT LIKE 'a%'",
            _ctx);
        Assert.True(nullRes.Success, nullRes.Message);
        Assert.Equal(0, nullRes.DataFrame!.RowCount);

        // RegisterDataFrame overwrite removes old TableId from _tablesById
        var meta1 = _catalog.RegisterDataFrame("ephem_swap", emptyDf);
        var meta2 = _catalog.RegisterDataFrame("ephem_swap", allNullDf);
        Assert.Null(_catalog.GetTableById(meta1.TableId));
        Assert.NotNull(_catalog.GetTableById(meta2.TableId));

        // Caller-supplied columns validation rejects count mismatch, wrong name, wrong order, and incompatible type
        Assert.Throws<ArgumentException>(() => _catalog.RegisterDataFrame("bad_count", emptyDf, new()
        {
            new() { Name = "id", DataType = "INT" }
        }));
        Assert.Throws<ArgumentException>(() => _catalog.RegisterDataFrame("bad_name", emptyDf, new()
        {
            new() { Name = "wrong", DataType = "INT" },
            new() { Name = "city", DataType = "VARCHAR" }
        }));
        Assert.Throws<ArgumentException>(() => _catalog.RegisterDataFrame("bad_type", emptyDf, new()
        {
            new() { Name = "id", DataType = "VARCHAR" },
            new() { Name = "city", DataType = "VARCHAR" }
        }));

        // Replacing a persisted CREATE TABLE table is rejected
        var createRes = await _engine.ExecuteAsync("CREATE TABLE persisted_t (id INT, city VARCHAR)", _ctx);
        Assert.True(createRes.Success, createRes.Message);
        Assert.Throws<InvalidOperationException>(() => _catalog.RegisterDataFrame("persisted_t", emptyDf));
    }
}
