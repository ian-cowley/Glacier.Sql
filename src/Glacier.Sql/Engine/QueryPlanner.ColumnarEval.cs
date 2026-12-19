using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Glacier.Polaris;
using Glacier.Polaris.Compute;
using Glacier.Polaris.Data;
using Glacier.Sql.Catalog;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    public partial class QueryPlanner
    {
        private static bool MightEvaluateToString(SqlExpression? expr, List<ActiveTableInfo>? activeTables, HashSet<string>? stringAliases = null)
        {
            if (expr == null) return false;
            return expr switch
            {
                SqlLiteral { Value: string } => true,
                SqlColumnRef col when (col.Prefix == null && stringAliases != null && stringAliases.Contains(col.ColumnName)) ||
                                      (activeTables != null && IsStringColumnRef(col, activeTables)) => true,
                SqlFunctionCall fn => fn.FunctionName.ToUpperInvariant() is
                    "LOWER" or "UPPER" or "TRIM" or "LTRIM" or "RTRIM" or
                    "SUBSTRING" or "REPLACE" or "LEFT" or "RIGHT" or "CONCAT" or "REVERSE",
                SqlBinaryExpression { Operator: "+" } inner =>
                    MightEvaluateToString(inner.Left, activeTables, stringAliases) || MightEvaluateToString(inner.Right, activeTables, stringAliases),
                _ => false
            };
        }

        private static bool IsStringColumnRef(SqlColumnRef col, List<ActiveTableInfo> activeTables)
        {
            foreach (var t in activeTables)
            {
                if (col.Prefix != null &&
                    !(t.Alias ?? t.Name).Equals(col.Prefix, StringComparison.OrdinalIgnoreCase) &&
                    !t.Name.Equals(col.Prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (var c in t.Metadata.Columns)
                {
                    bool matches = c.Name.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase) ||
                                   (t.PhysicalColumns.TryGetValue(c.Name, out var phys) &&
                                    phys.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase));
                    if (!matches) continue;

                    string dt = c.DataType.ToUpperInvariant();
                    if (dt.StartsWith("VARCHAR", StringComparison.Ordinal) ||
                        dt.StartsWith("NVARCHAR", StringComparison.Ordinal) ||
                        dt.StartsWith("CHAR", StringComparison.Ordinal) ||
                        dt.StartsWith("NCHAR", StringComparison.Ordinal) ||
                        dt.StartsWith("TEXT", StringComparison.Ordinal) ||
                        dt.StartsWith("NTEXT", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static bool RequiresColumnarEval(SqlExpression? expr, List<ActiveTableInfo>? activeTables = null, HashSet<string>? stringAliases = null)
        {
            if (expr == null) return false;
            return expr switch
            {
                SqlCaseExpression => true,
                SqlCastExpression => true,
                SqlLikeExpression => true,
                SqlParameterExpression => true,
                SqlBinaryExpression b => b.Operator == "%" ||
                                         (b.Operator == "+" && (MightEvaluateToString(b.Left, activeTables, stringAliases) || MightEvaluateToString(b.Right, activeTables, stringAliases))) ||
                                         RequiresColumnarEval(b.Left, activeTables, stringAliases) ||
                                         RequiresColumnarEval(b.Right, activeTables, stringAliases),
                SqlUnaryExpression u => RequiresColumnarEval(u.Operand, activeTables, stringAliases),
                SqlBetweenExpression btw => RequiresColumnarEval(btw.Expression, activeTables, stringAliases) ||
                                            RequiresColumnarEval(btw.Low, activeTables, stringAliases) ||
                                            RequiresColumnarEval(btw.High, activeTables, stringAliases),
                SqlInListExpression inList => RequiresColumnarEval(inList.Left, activeTables, stringAliases) ||
                                              inList.List.Any(e => RequiresColumnarEval(e, activeTables, stringAliases)),
                SqlInSubqueryExpression inSub => RequiresColumnarEval(inSub.Left, activeTables, stringAliases),
                SqlFunctionCall fn => fn.FunctionName.Equals("COALESCE", StringComparison.OrdinalIgnoreCase) ||
                                      fn.FunctionName.Equals("NULLIF", StringComparison.OrdinalIgnoreCase) ||
                                      fn.FunctionName.Equals("IIF", StringComparison.OrdinalIgnoreCase) ||
                                      fn.Arguments.Any(a => RequiresColumnarEval(a, activeTables, stringAliases)),
                _ => false
            };
        }

        private async Task<(SqlExpression RewrittenExpr, LazyFrame UpdatedLazy)> MaterializeColumnarExpressionsAsync(
            SqlExpression expr,
            List<ActiveTableInfo>? activeTables,
            LazyFrame currentLazy,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            SubqueryCounter exprCounter,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            if (!RequiresColumnarEval(expr, activeTables))
            {
                return (expr, currentLazy);
            }

            // If it's an AND/OR boolean tree where only some branches require columnar eval,
            // keep pure branches in Polaris Expr so predicate pushdown can still run on them.
            if (expr is SqlBinaryExpression bin &&
                (bin.Operator.Equals("AND", StringComparison.OrdinalIgnoreCase) ||
                 bin.Operator.Equals("OR", StringComparison.OrdinalIgnoreCase)))
            {
                var (leftRewritten, afterLeft) = await MaterializeColumnarExpressionsAsync(
                    bin.Left, activeTables, currentLazy, inserted, deleted, materializedSubqueries, exprCounter, cteScope, options).ConfigureAwait(false);
                var (rightRewritten, afterRight) = await MaterializeColumnarExpressionsAsync(
                    bin.Right, activeTables, afterLeft, inserted, deleted, materializedSubqueries, exprCounter, cteScope, options).ConfigureAwait(false);
                if (ReferenceEquals(leftRewritten, bin.Left) && ReferenceEquals(rightRewritten, bin.Right))
                {
                    return (bin, afterRight);
                }
                return (new SqlBinaryExpression(leftRewritten, bin.Operator, rightRewritten), afterRight);
            }

            if (expr is SqlUnaryExpression un && un.Operator.Equals("NOT", StringComparison.OrdinalIgnoreCase))
            {
                var (opRewritten, afterOp) = await MaterializeColumnarExpressionsAsync(
                    un.Operand, activeTables, currentLazy, inserted, deleted, materializedSubqueries, exprCounter, cteScope, options).ConfigureAwait(false);
                return (ReferenceEquals(opRewritten, un.Operand) ? un : new SqlUnaryExpression(un.Operator, opRewritten), afterOp);
            }

            // Evaluate the expression directly on the current DataFrame and attach as a synthetic column
            string colName = $"__expr_{exprCounter.Next()}";
            var df = await currentLazy.Collect().ConfigureAwait(false);
            var series = EvaluateSqlExpressionOnDataFrame(df, expr, colName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
            var cols = new List<ISeries>(df.Columns.Count + 1);
            cols.AddRange(df.Columns);
            cols.Add(series);
            return (new SqlColumnRef(colName), new DataFrame(cols).Lazy());
        }

        internal async Task<BooleanSeries> EvaluateConditionMaskAsync(DataFrame df, SqlExpression condition, string tableName)
        {
            var meta = _catalog.GetTable(tableName) ?? throw new Exception($"Table '{tableName}' does not exist.");
            var activeTables = new List<ActiveTableInfo> { CreateIdentityActiveTable(tableName, null, meta) };

            if (!RequiresColumnarEval(condition, activeTables))
            {
                var compiled = CompileExpression(condition, activeTables);
                var matchDf = await CloneDataFrameShallow(df).Lazy().Select(compiled.Alias("__match")).Collect().ConfigureAwait(false);
                return (BooleanSeries)matchDf.GetColumn("__match");
            }

            var series = EvaluateSqlExpressionOnDataFrame(df, condition, "__match", activeTables, null, null, null, null, null);
            return CoerceSeriesToBoolean(series, "__match");
        }

        internal async Task<DataFrame> EvaluateProjectionsOnDataFrameAsync(
            DataFrame df,
            IReadOnlyList<(string OutputName, SqlExpression? SqlExpr, Expr? PolarisExpr)> projections,
            string tableName)
        {
            var meta = _catalog.GetTable(tableName) ?? throw new Exception($"Table '{tableName}' does not exist.");
            var activeTables = new List<ActiveTableInfo> { CreateIdentityActiveTable(tableName, null, meta) };
            bool anyColumnar = projections.Any(p => p.SqlExpr != null && RequiresColumnarEval(p.SqlExpr, activeTables));
            if (!anyColumnar)
            {
                var exprs = projections.Select(p => (p.PolarisExpr ?? CompileExpression(p.SqlExpr!, tableName)).Alias(p.OutputName)).ToArray();
                return await CloneDataFrameShallow(df).Lazy().Select(exprs).Collect().ConfigureAwait(false);
            }

            var outCols = new List<ISeries>(projections.Count);
            foreach (var p in projections)
            {
                if (p.SqlExpr != null)
                {
                    outCols.Add(EvaluateSqlExpressionOnDataFrame(df, p.SqlExpr, p.OutputName, activeTables, null, null, null, null, null));
                }
                else
                {
                    var single = await CloneDataFrameShallow(df).Lazy().Select(p.PolarisExpr!.Alias(p.OutputName)).Collect().ConfigureAwait(false);
                    outCols.Add(single.Columns[0]);
                }
            }
            return new DataFrame(outCols);
        }

        private ISeries EvaluateSqlExpressionOnDataFrame(
            DataFrame df,
            SqlExpression expr,
            string targetName,
            List<ActiveTableInfo>? activeTables,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?>? materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            int rowCount = df.RowCount;

            switch (expr)
            {
                case SqlLiteral lit:
                    return CreateConstantSeries(targetName, lit.Value, rowCount);

                case SqlColumnRef col:
                {
                    string resolved = activeTables == null ? col.ColumnName : ResolveColumnName(col, activeTables);
                    var src = FindColumnIgnoreCase(df, resolved) ?? throw new Exception($"Column '{resolved}' not found.");
                    return CloneSeriesWithName(src, targetName);
                }

                case SqlCaseExpression caseExpr:
                    return EvaluateCaseSeries(df, caseExpr, targetName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);

                case SqlCastExpression castExpr:
                {
                    var inner = EvaluateSqlExpressionOnDataFrame(df, castExpr.Expression, "__cast_src", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    return CastSeriesToSqlType(inner, targetName, castExpr.TargetType, castExpr.TryCast);
                }

                case SqlBetweenExpression btw:
                {
                    var valS = EvaluateSqlExpressionOnDataFrame(df, btw.Expression, "__btw_v", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    var loS = EvaluateSqlExpressionOnDataFrame(df, btw.Low, "__btw_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    var hiS = EvaluateSqlExpressionOnDataFrame(df, btw.High, "__btw_h", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    var ge = CompareSeriesValues(valS, loS, ">=", "__ge");
                    var le = CompareSeriesValues(valS, hiS, "<=", "__le");
                    var anded = CombineBooleanAnd(ge, le, targetName);
                    return btw.Negated ? NegateBooleanSeries(anded, targetName) : anded;
                }

                case SqlLikeExpression lk:
                {
                    var leftS = EvaluateSqlExpressionOnDataFrame(df, lk.Expression, "__lk_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    if (leftS is Utf8ViewSeries lvLike && lk.Pattern is SqlLiteral litPat)
                    {
                        if (litPat.Value == null)
                        {
                            var allNull = new BooleanSeries(targetName, lvLike.Length);
                            allNull.ValidityMask.SetAllNull();
                            return allNull;
                        }
                        if (litPat.Value is string constPat)
                        {
                            return EvaluateLikeOnUtf8View(lvLike, constPat, lk.EscapeChar, lk.Negated, targetName);
                        }
                    }
                    var patS = EvaluateSqlExpressionOnDataFrame(df, lk.Pattern, "__lk_p", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    return EvaluateLikeSeries(leftS, patS, lk.EscapeChar, lk.Negated, targetName);
                }

                case SqlFunctionCall fn:
                {
                    string name = fn.FunctionName.ToUpperInvariant();
                    if (name == "COALESCE")
                    {
                        if (fn.Arguments.Count == 0) throw new Exception("COALESCE requires at least 1 argument.");
                        return EvaluateCoalesceSeries(df, fn.Arguments, targetName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    }
                    if (name == "NULLIF")
                    {
                        if (fn.Arguments.Count != 2) throw new Exception("NULLIF expects exactly 2 arguments.");
                        return EvaluateNullIfSeries(df, fn.Arguments[0], fn.Arguments[1], targetName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    }
                    if (name == "IIF")
                    {
                        if (fn.Arguments.Count != 3) throw new Exception("IIF expects exactly 3 arguments.");
                        var syntheticCase = new SqlCaseExpression(
                            null,
                            new List<SqlCaseWhen> { new SqlCaseWhen(fn.Arguments[0], fn.Arguments[1]) },
                            fn.Arguments[2]);
                        return EvaluateCaseSeries(df, syntheticCase, targetName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    }
                    break;
                }

                case SqlBinaryExpression bin:
                {
                    string op = bin.Operator.ToUpperInvariant();
                    if (op == "%")
                    {
                        var l = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__mod_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        var r = EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__mod_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        return EvaluateModuloSeries(l, r, targetName);
                    }
                    if (op is "=" or "<>" or "!=" or ">" or "<" or ">=" or "<=")
                    {
                        string normOp = op == "!=" ? "<>" : op;
                        if (bin.Right is SqlLiteral rightLit && rightLit.Value is string or null)
                        {
                            var lFast = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__cmp_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                            if (lFast is Utf8ViewSeries lvFast)
                            {
                                if (rightLit.Value == null)
                                {
                                    var nullRes = new BooleanSeries(targetName, lvFast.Length);
                                    nullRes.ValidityMask.SetAllNull();
                                    return nullRes;
                                }
                                var res = StringViewKernels.CompareScalar(lvFast, Encoding.UTF8.GetBytes((string)rightLit.Value), ToFilterOperation(normOp));
                                res.Rename(targetName);
                                return res;
                            }
                            var rFallback = EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__cmp_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                            return CompareSeriesValues(lFast, rFallback, normOp, targetName);
                        }
                        if (bin.Left is SqlLiteral leftLit && leftLit.Value is string or null)
                        {
                            var rFast = EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__cmp_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                            if (rFast is Utf8ViewSeries rvFast)
                            {
                                if (leftLit.Value == null)
                                {
                                    var nullRes = new BooleanSeries(targetName, rvFast.Length);
                                    nullRes.ValidityMask.SetAllNull();
                                    return nullRes;
                                }
                                var res = StringViewKernels.CompareScalar(rvFast, Encoding.UTF8.GetBytes((string)leftLit.Value), FlipFilterOperation(ToFilterOperation(normOp)));
                                res.Rename(targetName);
                                return res;
                            }
                            var lFallback = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__cmp_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                            return CompareSeriesValues(lFallback, rFast, normOp, targetName);
                        }

                        var l = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__cmp_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        var r = EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__cmp_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        return CompareSeriesValues(l, r, normOp, targetName);
                    }
                    if (op == "AND" || op == "OR")
                    {
                        var l = CoerceSeriesToBoolean(EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__bool_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options), "__bool_l");
                        var r = CoerceSeriesToBoolean(EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__bool_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options), "__bool_r");
                        return op == "AND" ? CombineBooleanAnd(l, r, targetName) : CombineBooleanOr(l, r, targetName);
                    }
                    if (op is "+" or "-" or "*" or "/")
                    {
                        var l = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__ar_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        var r = EvaluateSqlExpressionOnDataFrame(df, bin.Right, "__ar_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        return EvaluateArithmeticSeries(l, r, op, targetName);
                    }
                    if (op is "IS" or "IS NOT")
                    {
                        var l = EvaluateSqlExpressionOnDataFrame(df, bin.Left, "__is_l", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        if (bin.Right is SqlLiteral { Value: null })
                        {
                            var res = new BooleanSeries(targetName, rowCount);
                            bool invert = op == "IS NOT";
                            for (int i = 0; i < rowCount; i++)
                            {
                                bool isNull = !l.ValidityMask.IsValid(i) || l is NullSeries;
                                res.Memory.Span[i] = invert ? !isNull : isNull;
                                res.ValidityMask.SetValid(i);
                            }
                            return res;
                        }
                    }
                    break;
                }

                case SqlUnaryExpression un:
                {
                    if (un.Operator.Equals("NOT", StringComparison.OrdinalIgnoreCase))
                    {
                        var opSeries = CoerceSeriesToBoolean(EvaluateSqlExpressionOnDataFrame(df, un.Operand, "__not_op", activeTables, inserted, deleted, materializedSubqueries, cteScope, options), "__not_op");
                        return NegateBooleanSeries(opSeries, targetName);
                    }
                    break;
                }
            }

            // Fallback: compile sub-expression via Polaris Expr on a shallow clone
            var compiled = CompileExpression(expr, activeTables, false, inserted, deleted, materializedSubqueries);
            var evalDf = CloneDataFrameShallow(df).Lazy().Select(compiled.Alias(targetName)).Collect().GetAwaiter().GetResult();
            return evalDf.Columns[0];
        }

        private ISeries EvaluateCaseSeries(
            DataFrame df,
            SqlCaseExpression caseExpr,
            string targetName,
            List<ActiveTableInfo>? activeTables,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?>? materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            int rowCount = df.RowCount;
            ISeries? inputSeries = caseExpr.InputExpression != null
                ? EvaluateSqlExpressionOnDataFrame(df, caseExpr.InputExpression, "__case_in", activeTables, inserted, deleted, materializedSubqueries, cteScope, options)
                : null;

            var whenConds = new List<BooleanSeries>(caseExpr.WhenClauses.Count);
            var whenResults = new List<ISeries>(caseExpr.WhenClauses.Count);

            for (int w = 0; w < caseExpr.WhenClauses.Count; w++)
            {
                var clause = caseExpr.WhenClauses[w];
                if (inputSeries != null)
                {
                    var rhs = EvaluateSqlExpressionOnDataFrame(df, clause.Condition, $"__case_w_{w}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    whenConds.Add(CompareSeriesValues(inputSeries, rhs, "=", $"__case_c_{w}"));
                }
                else
                {
                    var condRaw = EvaluateSqlExpressionOnDataFrame(df, clause.Condition, $"__case_c_{w}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    whenConds.Add(CoerceSeriesToBoolean(condRaw, $"__case_c_{w}"));
                }

                whenResults.Add(EvaluateSqlExpressionOnDataFrame(df, clause.Result, $"__case_r_{w}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options));
            }

            ISeries? elseSeries = caseExpr.ElseExpression != null
                ? EvaluateSqlExpressionOnDataFrame(df, caseExpr.ElseExpression, "__case_else", activeTables, inserted, deleted, materializedSubqueries, cteScope, options)
                : null;

            var allResultSeries = new List<ISeries>(whenResults.Count + (elseSeries != null ? 1 : 0));
            allResultSeries.AddRange(whenResults);
            if (elseSeries != null) allResultSeries.Add(elseSeries);

            string unifiedType = InferUnifiedSqlType(allResultSeries);
            var typedResults = new List<ISeries>(allResultSeries.Count);
            foreach (var s in allResultSeries)
            {
                typedResults.Add(WidenSeriesToSqlType(s, unifiedType, s.Name));
            }

            var selectedRowSource = new ISeries?[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                int matchedIdx = -1;
                for (int w = 0; w < whenConds.Count; w++)
                {
                    var c = whenConds[w];
                    if (c.ValidityMask.IsValid(r) && c.Memory.Span[r])
                    {
                        matchedIdx = w;
                        break;
                    }
                }

                if (matchedIdx >= 0)
                {
                    selectedRowSource[r] = typedResults[matchedIdx];
                }
                else if (elseSeries != null)
                {
                    selectedRowSource[r] = typedResults[^1];
                }
            }

            return BuildSelectedRowsSeries(targetName, unifiedType, rowCount, selectedRowSource);
        }

        private ISeries EvaluateCoalesceSeries(
            DataFrame df,
            List<SqlExpression> args,
            string targetName,
            List<ActiveTableInfo>? activeTables,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?>? materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            int rowCount = df.RowCount;
            var evaluated = new List<ISeries>(args.Count);
            for (int i = 0; i < args.Count; i++)
            {
                evaluated.Add(EvaluateSqlExpressionOnDataFrame(df, args[i], $"__coal_{i}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options));
            }

            string unifiedType = InferUnifiedSqlType(evaluated);
            var widened = evaluated.Select(s => WidenSeriesToSqlType(s, unifiedType, s.Name)).ToList();

            var chosen = new ISeries?[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                for (int i = 0; i < widened.Count; i++)
                {
                    var s = widened[i];
                    if (s is not NullSeries && s.ValidityMask.IsValid(r))
                    {
                        chosen[r] = s;
                        break;
                    }
                }
            }

            return BuildSelectedRowsSeries(targetName, unifiedType, rowCount, chosen);
        }

        private ISeries EvaluateNullIfSeries(
            DataFrame df,
            SqlExpression leftExpr,
            SqlExpression rightExpr,
            string targetName,
            List<ActiveTableInfo>? activeTables,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?>? materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            var left = EvaluateSqlExpressionOnDataFrame(df, leftExpr, targetName, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
            var right = EvaluateSqlExpressionOnDataFrame(df, rightExpr, "__nullif_r", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
            var eq = CompareSeriesValues(left, right, "=", "__nullif_eq");

            int rowCount = df.RowCount;
            var chosen = new ISeries?[rowCount];
            for (int r = 0; r < rowCount; r++)
            {
                if (left.ValidityMask.IsValid(r) && !(eq.ValidityMask.IsValid(r) && eq.Memory.Span[r]))
                {
                    chosen[r] = left;
                }
            }
            string sqlType = GetSqlTypeFromSeries(left);
            return BuildSelectedRowsSeries(targetName, sqlType, rowCount, chosen);
        }

        private static ISeries BuildSelectedRowsSeries(string targetName, string sqlType, int rowCount, ISeries?[] rowSources)
        {
            switch (sqlType)
            {
                case "FLOAT":
                {
                    var dst = new Float64Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Float64Series;
                        if (src == null || !src.ValidityMask.IsValid(r)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[r]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "BIGINT":
                {
                    var dst = new Int64Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Int64Series;
                        if (src == null || !src.ValidityMask.IsValid(r)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[r]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "INT":
                {
                    var dst = new Int32Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Int32Series;
                        if (src == null || !src.ValidityMask.IsValid(r)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[r]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "BIT":
                {
                    var dst = new BooleanSeries(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as BooleanSeries;
                        if (src == null || !src.ValidityMask.IsValid(r)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[r]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "DATETIME":
                {
                    var dst = new TimeSeries(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as TimeSeries;
                        if (src == null || !src.ValidityMask.IsValid(r)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[r]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                default:
                {
                    bool allView = true;
                    bool anyValid = false;
                    for (int r = 0; r < rowCount; r++)
                    {
                        var rs = rowSources[r];
                        if (rs != null && rs.ValidityMask.IsValid(r))
                        {
                            anyValid = true;
                            if (rs is not Utf8ViewSeries) { allView = false; break; }
                        }
                    }

                    if (anyValid && allView)
                    {
                        var dst = new Utf8ViewSeries(targetName, rowCount);
                        try
                        {
                            for (int r = 0; r < rowCount; r++)
                            {
                                if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(r))
                                    uv.Take(dst, r, r);
                                else
                                    dst.ValidityMask.SetNull(r);
                            }
                            return dst;
                        }
                        catch
                        {
                            dst.Dispose();
                            throw;
                        }
                    }

                    long totalBytes = 0;
                    for (int r = 0; r < rowCount; r++)
                    {
                        if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(r))
                            totalBytes += uv.GetSpan(r).Length;
                        else if (rowSources[r] is Utf8StringSeries su && su.ValidityMask.IsValid(r))
                            totalBytes += su.GetStringSpan(r).Length;
                    }
                    var dstU8 = new Utf8StringSeries(targetName, rowCount, checked((int)totalBytes));
                    var dstData = dstU8.DataBytes.Span;
                    var dstOffsets = dstU8.Offsets.Span;
                    int offset = 0;
                    for (int r = 0; r < rowCount; r++)
                    {
                        dstOffsets[r] = offset;
                        if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(r))
                        {
                            var sp = uv.GetSpan(r);
                            sp.CopyTo(dstData.Slice(offset));
                            offset += sp.Length;
                            dstU8.ValidityMask.SetValid(r);
                        }
                        else if (rowSources[r] is Utf8StringSeries su && su.ValidityMask.IsValid(r))
                        {
                            var sp = su.GetStringSpan(r);
                            sp.CopyTo(dstData.Slice(offset));
                            offset += sp.Length;
                            dstU8.ValidityMask.SetValid(r);
                        }
                        else
                        {
                            dstU8.ValidityMask.SetNull(r);
                        }
                    }
                    dstOffsets[rowCount] = offset;
                    return dstU8;
                }
            }
        }

        private static string GetSqlTypeFromSeries(ISeries s) => s switch
        {
            NullSeries => "NULL",
            Int32Series => "INT",
            Int64Series => "BIGINT",
            Float64Series or Float32Series or DecimalSeries => "FLOAT",
            BooleanSeries => "BIT",
            TimeSeries or DateSeries or DatetimeSeries => "DATETIME",
            _ => "VARCHAR"
        };

        private static string InferUnifiedSqlType(IReadOnlyList<ISeries> seriesList)
        {
            string current = "NULL";
            foreach (var s in seriesList)
            {
                string t = GetSqlTypeFromSeries(s);
                if (t == "NULL") continue;
                if (current == "NULL") { current = t; continue; }
                if (current == t) continue;
                if ((current == "INT" && t == "BIGINT") || (current == "BIGINT" && t == "INT")) { current = "BIGINT"; continue; }
                if ((current is "INT" or "BIGINT") && t == "FLOAT") { current = "FLOAT"; continue; }
                if (current == "FLOAT" && (t is "INT" or "BIGINT")) continue;
                current = "VARCHAR";
            }
            return current == "NULL" ? "INT" : current;
        }

        private static ISeries WidenSeriesToSqlType(ISeries src, string targetSqlType, string targetName)
        {
            if (src is NullSeries)
            {
                return CreateAllNullSqlSeries(targetName, targetSqlType, src.Length);
            }
            string current = GetSqlTypeFromSeries(src);
            if (current == targetSqlType && src is Int32Series or Int64Series or Float64Series or BooleanSeries or TimeSeries or Utf8StringSeries or Utf8ViewSeries)
            {
                return CloneSeriesWithName(src, targetName);
            }
            return CastSeriesToSqlType(src, targetName, targetSqlType, tryCast: false);
        }

        private static ISeries CreateAllNullSqlSeries(string name, string sqlType, int length)
        {
            switch (sqlType)
            {
                case "BIGINT":
                {
                    var s = new Int64Series(name, length);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
                case "FLOAT":
                {
                    var s = new Float64Series(name, length);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
                case "BIT":
                {
                    var s = new BooleanSeries(name, length);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
                case "DATETIME":
                {
                    var s = new TimeSeries(name, length);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
                case "VARCHAR":
                {
                    var s = new Utf8StringSeries(name, length, 0);
                    for (int i = 0; i <= length; i++) s.Offsets.Span[i] = 0;
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
                default:
                {
                    var s = new Int32Series(name, length);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }
            }
        }

        private static ISeries CreateConstantSeries(string name, object? val, int rowCount)
        {
            if (val == null)
            {
                return CreateAllNullSqlSeries(name, "INT", rowCount);
            }
            switch (val)
            {
                case int iVal:
                {
                    var s = new Int32Series(name, rowCount);
                    s.Memory.Span.Fill(iVal);
                    return s;
                }
                case long lVal:
                {
                    var s = new Int64Series(name, rowCount);
                    s.Memory.Span.Fill(lVal);
                    return s;
                }
                case double dVal:
                {
                    var s = new Float64Series(name, rowCount);
                    s.Memory.Span.Fill(dVal);
                    return s;
                }
                case float fVal:
                {
                    var s = new Float64Series(name, rowCount);
                    s.Memory.Span.Fill(fVal);
                    return s;
                }
                case bool bVal:
                {
                    var s = new BooleanSeries(name, rowCount);
                    s.Memory.Span.Fill(bVal);
                    return s;
                }
                default:
                {
                    string text = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
                    var arr = new string[rowCount];
                    Array.Fill(arr, text);
                    return new Utf8StringSeries(name, arr);
                }
            }
        }

        private static ISeries CastSeriesToSqlType(ISeries src, string targetName, string targetType, bool tryCast)
        {
            int len = src.Length;
            string dt = targetType.ToUpperInvariant();
            if (dt == "INTEGER") dt = "INT";
            if (dt == "INT64") dt = "BIGINT";
            if (dt is "DOUBLE" or "REAL") dt = "FLOAT";
            if (dt is "NVARCHAR" or "TEXT" or "CHAR") dt = "VARCHAR";
            if (dt == "BOOLEAN") dt = "BIT";
            if (dt == "DATE") dt = "DATETIME";

            if (dt == "INT")
            {
                var dst = new Int32Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries) { dst.ValidityMask.SetNull(i); continue; }
                    object? v = src.Get(i);
                    if (v == null) { dst.ValidityMask.SetNull(i); continue; }
                    if (TryConvertToInt32(v, out int res)) dst.Memory.Span[i] = res;
                    else if (tryCast) dst.ValidityMask.SetNull(i);
                    else throw new InvalidOperationException($"Cannot CAST value '{v}' to INT.");
                }
                return dst;
            }
            if (dt == "BIGINT")
            {
                var dst = new Int64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries) { dst.ValidityMask.SetNull(i); continue; }
                    object? v = src.Get(i);
                    if (v == null) { dst.ValidityMask.SetNull(i); continue; }
                    if (TryConvertToInt64(v, out long res)) dst.Memory.Span[i] = res;
                    else if (tryCast) dst.ValidityMask.SetNull(i);
                    else throw new InvalidOperationException($"Cannot CAST value '{v}' to BIGINT.");
                }
                return dst;
            }
            if (dt == "FLOAT")
            {
                var dst = new Float64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries) { dst.ValidityMask.SetNull(i); continue; }
                    object? v = src.Get(i);
                    if (v == null) { dst.ValidityMask.SetNull(i); continue; }
                    if (TryConvertToDouble(v, out double res)) dst.Memory.Span[i] = res;
                    else if (tryCast) dst.ValidityMask.SetNull(i);
                    else throw new InvalidOperationException($"Cannot CAST value '{v}' to FLOAT.");
                }
                return dst;
            }
            if (dt == "BIT")
            {
                var dst = new BooleanSeries(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries) { dst.ValidityMask.SetNull(i); continue; }
                    object? v = src.Get(i);
                    if (v == null) { dst.ValidityMask.SetNull(i); continue; }
                    if (TryConvertToBool(v, out bool res)) dst.Memory.Span[i] = res;
                    else if (tryCast) dst.ValidityMask.SetNull(i);
                    else throw new InvalidOperationException($"Cannot CAST value '{v}' to BIT.");
                }
                return dst;
            }
            if (dt == "DATETIME")
            {
                var dst = new TimeSeries(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries) { dst.ValidityMask.SetNull(i); continue; }
                    object? v = src.Get(i);
                    if (v == null) { dst.ValidityMask.SetNull(i); continue; }
                    if (TryConvertToTimestampMs(v, out long res)) dst.Memory.Span[i] = res;
                    else if (tryCast) dst.ValidityMask.SetNull(i);
                    else throw new InvalidOperationException($"Cannot CAST value '{v}' to DATETIME.");
                }
                return dst;
            }
            if (dt == "VARCHAR")
            {
                var strings = new string[len];
                var valid = new bool[len];
                for (int i = 0; i < len; i++)
                {
                    if (!src.ValidityMask.IsValid(i) || src is NullSeries)
                    {
                        strings[i] = string.Empty;
                        continue;
                    }
                    object? v = src.Get(i);
                    if (v == null)
                    {
                        strings[i] = string.Empty;
                        continue;
                    }
                    valid[i] = true;
                    if (src is TimeSeries && v is long ms)
                    {
                        strings[i] = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    }
                    else if (v is bool b)
                    {
                        strings[i] = b ? "true" : "false";
                    }
                    else
                    {
                        strings[i] = Convert.ToString(v, CultureInfo.InvariantCulture) ?? string.Empty;
                    }
                }
                var dst = new Utf8StringSeries(targetName, strings);
                for (int i = 0; i < len; i++)
                {
                    if (!valid[i]) dst.ValidityMask.SetNull(i);
                }
                return dst;
            }

            throw new NotSupportedException($"Unsupported CAST target type '{targetType}'.");
        }

        private static bool TryConvertToInt32(object v, out int result)
        {
            switch (v)
            {
                case int i: result = i; return true;
                case long l when l >= int.MinValue && l <= int.MaxValue: result = (int)l; return true;
                case double d when !double.IsNaN(d) && !double.IsInfinity(d) && d >= int.MinValue && d <= int.MaxValue: result = (int)d; return true;
                case float f when !float.IsNaN(f) && !float.IsInfinity(f) && f >= int.MinValue && f <= int.MaxValue: result = (int)f; return true;
                case bool b: result = b ? 1 : 0; return true;
                case string s: return int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryConvertToInt64(object v, out long result)
        {
            switch (v)
            {
                case long l: result = l; return true;
                case int i: result = i; return true;
                case double d when !double.IsNaN(d) && !double.IsInfinity(d) && d >= long.MinValue && d <= long.MaxValue: result = (long)d; return true;
                case float f when !float.IsNaN(f) && !float.IsInfinity(f) && f >= long.MinValue && f <= long.MaxValue: result = (long)f; return true;
                case bool b: result = b ? 1L : 0L; return true;
                case string s: return long.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryConvertToDouble(object v, out double result)
        {
            switch (v)
            {
                case double d: result = d; return true;
                case float f: result = f; return true;
                case int i: result = i; return true;
                case long l: result = l; return true;
                case bool b: result = b ? 1.0 : 0.0; return true;
                case string s: return double.TryParse(s.Trim(), NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out result);
                default:
                    result = 0;
                    return false;
            }
        }

        private static bool TryConvertToBool(object v, out bool result)
        {
            switch (v)
            {
                case bool b: result = b; return true;
                case int i: result = i != 0; return true;
                case long l: result = l != 0L; return true;
                case double d: result = d != 0.0; return true;
                case string s:
                {
                    var trimmed = s.Trim();
                    if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed == "1") { result = true; return true; }
                    if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed == "0") { result = false; return true; }
                    result = false;
                    return false;
                }
                default:
                    result = false;
                    return false;
            }
        }

        private static bool TryConvertToTimestampMs(object v, out long result)
        {
            switch (v)
            {
                case long l: result = l; return true;
                case int i: result = i; return true;
                case string s:
                    if (DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
                    {
                        result = dto.ToUnixTimeMilliseconds();
                        return true;
                    }
                    result = 0;
                    return false;
                default:
                    result = 0;
                    return false;
            }
        }

        private static BooleanSeries CoerceSeriesToBoolean(ISeries s, string targetName)
        {
            if (s is BooleanSeries bs)
            {
                return (BooleanSeries)CloneSeriesWithName(bs, targetName);
            }
            var dst = new BooleanSeries(targetName, s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (!s.ValidityMask.IsValid(i) || s is NullSeries)
                {
                    dst.ValidityMask.SetNull(i);
                    continue;
                }
                object? v = s.Get(i);
                if (v == null || !TryConvertToBool(v, out bool b))
                {
                    dst.ValidityMask.SetNull(i);
                }
                else
                {
                    dst.Memory.Span[i] = b;
                    dst.ValidityMask.SetValid(i);
                }
            }
            return dst;
        }

        private static BooleanSeries CombineBooleanAnd(BooleanSeries l, BooleanSeries r, string targetName)
        {
            int len = l.Length;
            var dst = new BooleanSeries(targetName, len);
            for (int i = 0; i < len; i++)
            {
                bool lv = l.ValidityMask.IsValid(i);
                bool rv = r.ValidityMask.IsValid(i);
                bool lb = lv && l.Memory.Span[i];
                bool rb = rv && r.Memory.Span[i];

                if ((lv && !lb) || (rv && !rb))
                {
                    dst.Memory.Span[i] = false;
                    dst.ValidityMask.SetValid(i);
                }
                else if (lv && rv && lb && rb)
                {
                    dst.Memory.Span[i] = true;
                    dst.ValidityMask.SetValid(i);
                }
                else
                {
                    dst.ValidityMask.SetNull(i);
                }
            }
            return dst;
        }

        private static BooleanSeries CombineBooleanOr(BooleanSeries l, BooleanSeries r, string targetName)
        {
            int len = l.Length;
            var dst = new BooleanSeries(targetName, len);
            for (int i = 0; i < len; i++)
            {
                bool lv = l.ValidityMask.IsValid(i);
                bool rv = r.ValidityMask.IsValid(i);
                bool lb = lv && l.Memory.Span[i];
                bool rb = rv && r.Memory.Span[i];

                if (lb || rb)
                {
                    dst.Memory.Span[i] = true;
                    dst.ValidityMask.SetValid(i);
                }
                else if (lv && rv && !lb && !rb)
                {
                    dst.Memory.Span[i] = false;
                    dst.ValidityMask.SetValid(i);
                }
                else
                {
                    dst.ValidityMask.SetNull(i);
                }
            }
            return dst;
        }

        private static BooleanSeries NegateBooleanSeries(BooleanSeries src, string targetName)
        {
            int len = src.Length;
            var dst = new BooleanSeries(targetName, len);
            for (int i = 0; i < len; i++)
            {
                if (!src.ValidityMask.IsValid(i))
                {
                    dst.ValidityMask.SetNull(i);
                }
                else
                {
                    dst.Memory.Span[i] = !src.Memory.Span[i];
                    dst.ValidityMask.SetValid(i);
                }
            }
            return dst;
        }

        private static FilterOperation ToFilterOperation(string op) => op switch
        {
            "=" => FilterOperation.Equal,
            "<>" or "!=" => FilterOperation.NotEqual,
            "<" => FilterOperation.LessThan,
            "<=" => FilterOperation.LessThanOrEqual,
            ">" => FilterOperation.GreaterThan,
            ">=" => FilterOperation.GreaterThanOrEqual,
            _ => throw new NotSupportedException($"Unsupported comparison operator '{op}'.")
        };

        private static FilterOperation FlipFilterOperation(FilterOperation op) => op switch
        {
            FilterOperation.LessThan => FilterOperation.GreaterThan,
            FilterOperation.LessThanOrEqual => FilterOperation.GreaterThanOrEqual,
            FilterOperation.GreaterThan => FilterOperation.LessThan,
            FilterOperation.GreaterThanOrEqual => FilterOperation.LessThanOrEqual,
            _ => op
        };

        private static BooleanSeries CompareSeriesValues(ISeries left, ISeries right, string op, string targetName)
        {
            if (left is Utf8ViewSeries luv && right is Utf8ViewSeries ruv)
            {
                var res = StringViewKernels.Compare(luv, ruv, ToFilterOperation(op));
                res.Rename(targetName);
                return res;
            }
            if (left is Utf8ViewSeries luvMix && right is Utf8StringSeries ru8Mix)
            {
                var res = StringViewKernels.CompareMixed(luvMix, ru8Mix, ToFilterOperation(op));
                res.Rename(targetName);
                return res;
            }
            if (left is Utf8StringSeries lu8Mix && right is Utf8ViewSeries ruvMix)
            {
                var res = StringViewKernels.CompareMixed(lu8Mix, ruvMix, ToFilterOperation(op));
                res.Rename(targetName);
                return res;
            }

            int len = left.Length;
            var dst = new BooleanSeries(targetName, len);
            for (int i = 0; i < len; i++)
            {
                if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                {
                    dst.ValidityMask.SetNull(i);
                    continue;
                }
                object? lv = left.Get(i);
                object? rv = right.Get(i);
                if (lv == null || rv == null)
                {
                    dst.ValidityMask.SetNull(i);
                    continue;
                }

                int cmp = CompareScalarValues(lv, rv);
                bool res = op switch
                {
                    "=" => cmp == 0,
                    "<>" or "!=" => cmp != 0,
                    "<" => cmp < 0,
                    "<=" => cmp <= 0,
                    ">" => cmp > 0,
                    ">=" => cmp >= 0,
                    _ => throw new NotSupportedException($"Unsupported comparison operator '{op}'.")
                };
                dst.Memory.Span[i] = res;
                dst.ValidityMask.SetValid(i);
            }
            return dst;
        }

        internal static int CompareScalarValues(object lv, object rv)
        {
            if (IsNumericScalar(lv) && IsNumericScalar(rv))
            {
                if (lv is int li && rv is int ri) return li.CompareTo(ri);
                if (lv is (int or long) && rv is (int or long))
                {
                    return Convert.ToInt64(lv, CultureInfo.InvariantCulture).CompareTo(Convert.ToInt64(rv, CultureInfo.InvariantCulture));
                }
                return Convert.ToDouble(lv, CultureInfo.InvariantCulture).CompareTo(Convert.ToDouble(rv, CultureInfo.InvariantCulture));
            }
            if (lv is bool lb && rv is bool rb)
            {
                return lb.CompareTo(rb);
            }
            if (lv is string ls && rv is string rs)
            {
                return string.CompareOrdinal(ls, rs);
            }
            if (lv is IComparable cmp && lv.GetType() == rv.GetType())
            {
                return cmp.CompareTo(rv);
            }
            return string.CompareOrdinal(
                Convert.ToString(lv, CultureInfo.InvariantCulture),
                Convert.ToString(rv, CultureInfo.InvariantCulture));
        }

        private static bool IsNumericScalar(object v) => v is int or long or float or double or decimal or short or byte;

        private static ISeries EvaluateModuloSeries(ISeries left, ISeries right, string targetName)
        {
            int len = left.Length;
            bool useFloat = left is Float64Series or Float32Series || right is Float64Series or Float32Series;
            bool useInt64 = !useFloat && (left is Int64Series || right is Int64Series);

            if (useFloat)
            {
                var dst = new Float64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    double dv = Convert.ToDouble(right.Get(i), CultureInfo.InvariantCulture);
                    if (dv == 0.0) throw new DivideByZeroException("Modulo by zero.");
                    dst.Memory.Span[i] = Convert.ToDouble(left.Get(i), CultureInfo.InvariantCulture) % dv;
                }
                return dst;
            }
            if (useInt64)
            {
                var dst = new Int64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    long dv = Convert.ToInt64(right.Get(i), CultureInfo.InvariantCulture);
                    if (dv == 0) throw new DivideByZeroException("Modulo by zero.");
                    dst.Memory.Span[i] = Convert.ToInt64(left.Get(i), CultureInfo.InvariantCulture) % dv;
                }
                return dst;
            }
            {
                var dst = new Int32Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    int dv = Convert.ToInt32(right.Get(i), CultureInfo.InvariantCulture);
                    if (dv == 0) throw new DivideByZeroException("Modulo by zero.");
                    dst.Memory.Span[i] = Convert.ToInt32(left.Get(i), CultureInfo.InvariantCulture) % dv;
                }
                return dst;
            }
        }

        private static ISeries EvaluateArithmeticSeries(ISeries left, ISeries right, string op, string targetName)
        {
            int len = left.Length;
            if (op == "+" && (left is Utf8StringSeries or Utf8ViewSeries || right is Utf8StringSeries or Utf8ViewSeries))
            {
                var arr = new string[len];
                var valid = new bool[len];
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        arr[i] = string.Empty;
                        continue;
                    }
                    valid[i] = true;
                    arr[i] = (Convert.ToString(left.Get(i), CultureInfo.InvariantCulture) ?? "") +
                             (Convert.ToString(right.Get(i), CultureInfo.InvariantCulture) ?? "");
                }
                var dstStr = new Utf8StringSeries(targetName, arr);
                for (int i = 0; i < len; i++) if (!valid[i]) dstStr.ValidityMask.SetNull(i);
                return dstStr;
            }

            bool useFloat = left is Float64Series or Float32Series || right is Float64Series or Float32Series;
            bool useInt64 = !useFloat && (left is Int64Series || right is Int64Series);

            if (useFloat)
            {
                var dst = new Float64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    double l = Convert.ToDouble(left.Get(i), CultureInfo.InvariantCulture);
                    double r = Convert.ToDouble(right.Get(i), CultureInfo.InvariantCulture);
                    dst.Memory.Span[i] = op switch { "+" => l + r, "-" => l - r, "*" => l * r, "/" => l / r, _ => throw new NotSupportedException(op) };
                }
                return dst;
            }
            if (useInt64)
            {
                var dst = new Int64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    long l = Convert.ToInt64(left.Get(i), CultureInfo.InvariantCulture);
                    long r = Convert.ToInt64(right.Get(i), CultureInfo.InvariantCulture);
                    dst.Memory.Span[i] = op switch { "+" => l + r, "-" => l - r, "*" => l * r, "/" => l / r, _ => throw new NotSupportedException(op) };
                }
                return dst;
            }
            {
                var dst = new Int32Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    if (!left.ValidityMask.IsValid(i) || !right.ValidityMask.IsValid(i) || left is NullSeries || right is NullSeries)
                    {
                        dst.ValidityMask.SetNull(i);
                        continue;
                    }
                    int l = Convert.ToInt32(left.Get(i), CultureInfo.InvariantCulture);
                    int r = Convert.ToInt32(right.Get(i), CultureInfo.InvariantCulture);
                    dst.Memory.Span[i] = op switch { "+" => l + r, "-" => l - r, "*" => l * r, "/" => l / r, _ => throw new NotSupportedException(op) };
                }
                return dst;
            }
        }

        private static int MinUtf8BytesForPatternChar(char ch) =>
            ch <= 0x7F ? 1 : (ch <= 0x7FF || char.IsSurrogate(ch) ? 2 : 3);

        private static bool HasUnpairedSurrogate(StringBuilder sb)
        {
            for (int i = 0; i < sb.Length; i++)
            {
                char ch = sb[i];
                if (char.IsHighSurrogate(ch))
                {
                    if (i + 1 >= sb.Length || !char.IsLowSurrogate(sb[i + 1])) return true;
                    i++;
                }
                else if (char.IsLowSurrogate(ch))
                {
                    return true;
                }
            }
            return false;
        }

        private static BooleanSeries EvaluateLikeOnUtf8View(
            Utf8ViewSeries left,
            string pattern,
            char? escapeChar,
            bool negated,
            string targetName)
        {
            // Classify pattern once into literal / pure prefix / pure suffix / pure substring / all-wildcard / general
            bool hasWildcard = false;
            bool hasUnderscore = false;
            bool hasLeadingPct = false;
            bool hasTrailingPct = false;
            bool hasInteriorPct = false;
            int minUtf8Bytes = 0;

            var leadPrefixChars = new StringBuilder();
            bool inLeadPrefix = true;
            var coreLiteral = new StringBuilder();
            int phase = 0; // 0=start/leading %, 1=literal core, 2=trailing %

            for (int i = 0; i < pattern.Length; i++)
            {
                char ch = pattern[i];
                if (escapeChar.HasValue && ch == escapeChar.Value && i + 1 < pattern.Length)
                {
                    char esc = pattern[++i];
                    minUtf8Bytes += MinUtf8BytesForPatternChar(esc);
                    if (inLeadPrefix) leadPrefixChars.Append(esc);
                    if (phase == 0) phase = 1;
                    else if (phase == 2) hasInteriorPct = true;
                    coreLiteral.Append(esc);
                }
                else if (ch == '%')
                {
                    hasWildcard = true;
                    inLeadPrefix = false;
                    if (phase == 0) hasLeadingPct = true;
                    else if (phase == 1) { phase = 2; hasTrailingPct = true; }
                }
                else if (ch == '_')
                {
                    hasWildcard = true;
                    hasUnderscore = true;
                    inLeadPrefix = false;
                    minUtf8Bytes += 1;
                    if (phase == 0) phase = 1;
                    else if (phase == 2) hasInteriorPct = true;
                }
                else
                {
                    minUtf8Bytes += MinUtf8BytesForPatternChar(ch);
                    if (inLeadPrefix) leadPrefixChars.Append(ch);
                    if (phase == 0) phase = 1;
                    else if (phase == 2) hasInteriorPct = true;
                    coreLiteral.Append(ch);
                }
            }

            if (!hasUnderscore && !hasInteriorPct && !HasUnpairedSurrogate(coreLiteral))
            {
                if (!hasWildcard)
                {
                    var exactRes = StringViewKernels.CompareScalar(
                        left,
                        Encoding.UTF8.GetBytes(coreLiteral.ToString()),
                        negated ? FilterOperation.NotEqual : FilterOperation.Equal);
                    exactRes.Rename(targetName);
                    return exactRes;
                }

                if (coreLiteral.Length == 0)
                {
                    var allRes = new BooleanSeries(targetName, left.Length);
                    bool fillVal = !negated;
                    for (int i = 0; i < left.Length; i++)
                    {
                        if (left.ValidityMask.IsNull(i)) allRes.ValidityMask.SetNull(i);
                        else { allRes.Memory.Span[i] = fillVal; allRes.ValidityMask.SetValid(i); }
                    }
                    return allRes;
                }

                if (!hasLeadingPct && hasTrailingPct)
                {
                    var sw = StringViewKernels.StartsWithSeries(left, Encoding.UTF8.GetBytes(coreLiteral.ToString()));
                    if (negated) NegateInPlacePreservingNulls(sw);
                    sw.Rename(targetName);
                    return sw;
                }

                if (hasLeadingPct && !hasTrailingPct)
                {
                    var ew = StringViewKernels.EndsWithSeries(left, Encoding.UTF8.GetBytes(coreLiteral.ToString()));
                    if (negated) NegateInPlacePreservingNulls(ew);
                    ew.Rename(targetName);
                    return ew;
                }

                if (hasLeadingPct && hasTrailingPct)
                {
                    var ct = StringViewKernels.ContainsSeries(left, Encoding.UTF8.GetBytes(coreLiteral.ToString()));
                    if (negated) NegateInPlacePreservingNulls(ct);
                    ct.Rename(targetName);
                    return ct;
                }
            }

            // General wildcard / escape pattern: 4-byte inline prefix + minUtf8Bytes short-circuit before UTF-8 decode
            if (leadPrefixChars.Length > 0 && char.IsHighSurrogate(leadPrefixChars[leadPrefixChars.Length - 1]))
            {
                leadPrefixChars.Length--;
            }
            byte[] leadUtf8 = leadPrefixChars.Length > 0 && !HasUnpairedSurrogate(leadPrefixChars)
                ? Encoding.UTF8.GetBytes(leadPrefixChars.ToString())
                : Array.Empty<byte>();
            uint leadPrefixWord = StringView16.ReadPrefix(leadUtf8);
            uint leadMask = leadUtf8.Length >= 4 ? uint.MaxValue : (leadUtf8.Length == 0 ? 0u : ((1u << (leadUtf8.Length * 8)) - 1u));

            int len = left.Length;
            var dst = new BooleanSeries(targetName, len);
            var views = left.Views;
            var mask = left.ValidityMask;
            var dstSpan = dst.Memory.Span;
            var dstMask = dst.ValidityMask;
            var patSpan = pattern.AsSpan();
            Span<char> stackChars = stackalloc char[256];

            try
            {
                for (int i = 0; i < len; i++)
                {
                    if (mask.IsNull(i))
                    {
                        dstMask.SetNull(i);
                        continue;
                    }

                    ref readonly var v = ref views[i];
                    if (v.Length < minUtf8Bytes || (leadMask != 0u && (v.Prefix & leadMask) != leadPrefixWord))
                    {
                        dstSpan[i] = negated;
                        dstMask.SetValid(i);
                        continue;
                    }

                    ReadOnlySpan<byte> utf8Bytes = left.GetSpan(i);
                    int maxChars = Encoding.UTF8.GetMaxCharCount(utf8Bytes.Length);
                    char[]? rented = maxChars > stackChars.Length ? ArrayPool<char>.Shared.Rent(maxChars) : null;
                    Span<char> charBuf = rented != null ? rented : stackChars;
                    try
                    {
                        int charCount = Encoding.UTF8.GetChars(utf8Bytes, charBuf);
                        bool matched = MatchLikePattern(charBuf.Slice(0, charCount), patSpan, escapeChar);
                        dstSpan[i] = negated ? !matched : matched;
                        dstMask.SetValid(i);
                    }
                    finally
                    {
                        if (rented != null) ArrayPool<char>.Shared.Return(rented);
                    }
                }
                return dst;
            }
            catch
            {
                dst.Dispose();
                throw;
            }
        }

        private static void NegateInPlacePreservingNulls(BooleanSeries series)
        {
            var span = series.Memory.Span;
            var mask = series.ValidityMask;
            for (int i = 0; i < series.Length; i++)
            {
                if (mask.IsValid(i)) span[i] = !span[i];
            }
        }

        private static BooleanSeries EvaluateLikeSeries(ISeries left, ISeries pattern, char? escapeChar, bool negated, string targetName)
        {
            int len = left.Length;
            var dst = new BooleanSeries(targetName, len);
            for (int i = 0; i < len; i++)
            {
                if (!left.ValidityMask.IsValid(i) || !pattern.ValidityMask.IsValid(i) || left is NullSeries || pattern is NullSeries)
                {
                    dst.ValidityMask.SetNull(i);
                    continue;
                }
                string text = Convert.ToString(left.Get(i), CultureInfo.InvariantCulture) ?? string.Empty;
                string pat = Convert.ToString(pattern.Get(i), CultureInfo.InvariantCulture) ?? string.Empty;
                bool matched = MatchLikePattern(text.AsSpan(), pat.AsSpan(), escapeChar);
                dst.Memory.Span[i] = negated ? !matched : matched;
                dst.ValidityMask.SetValid(i);
            }
            return dst;
        }

        internal static bool MatchLikePattern(ReadOnlySpan<char> text, ReadOnlySpan<char> pattern, char? escapeChar)
        {
            int ti = 0;
            int pi = 0;
            int starPatternIdx = -1;
            int starTextIdx = 0;

            while (ti < text.Length)
            {
                if (pi < pattern.Length)
                {
                    char p = pattern[pi];
                    if (escapeChar.HasValue && p == escapeChar.Value && pi + 1 < pattern.Length)
                    {
                        if (text[ti] == pattern[pi + 1])
                        {
                            ti++;
                            pi += 2;
                            continue;
                        }
                    }
                    else if (p == '%')
                    {
                        starPatternIdx = pi;
                        starTextIdx = ti;
                        pi++;
                        continue;
                    }
                    else if (p == '_' || p == text[ti])
                    {
                        ti++;
                        pi++;
                        continue;
                    }
                }

                if (starPatternIdx != -1)
                {
                    pi = starPatternIdx + 1;
                    starTextIdx++;
                    ti = starTextIdx;
                }
                else
                {
                    return false;
                }
            }

            while (pi < pattern.Length && pattern[pi] == '%')
            {
                pi++;
            }

            return pi == pattern.Length;
        }
    }
}
