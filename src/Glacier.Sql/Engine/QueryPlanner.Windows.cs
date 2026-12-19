using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Glacier.Polaris;
using Glacier.Polaris.Data;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    public partial class QueryPlanner
    {
        private static bool ContainsWindowExpression(SqlExpression? expr)
        {
            if (expr == null) return false;
            return expr switch
            {
                SqlWindowExpression => true,
                SqlBinaryExpression b => ContainsWindowExpression(b.Left) || ContainsWindowExpression(b.Right),
                SqlUnaryExpression u => ContainsWindowExpression(u.Operand),
                SqlFunctionCall fn => fn.Arguments.Any(ContainsWindowExpression),
                SqlCaseExpression c => (c.InputExpression != null && ContainsWindowExpression(c.InputExpression)) ||
                                       c.WhenClauses.Any(w => ContainsWindowExpression(w.Condition) || ContainsWindowExpression(w.Result)) ||
                                       (c.ElseExpression != null && ContainsWindowExpression(c.ElseExpression)),
                SqlCastExpression cast => ContainsWindowExpression(cast.Expression),
                SqlBetweenExpression btw => ContainsWindowExpression(btw.Expression) || ContainsWindowExpression(btw.Low) || ContainsWindowExpression(btw.High),
                SqlLikeExpression lk => ContainsWindowExpression(lk.Expression) || ContainsWindowExpression(lk.Pattern),
                SqlInListExpression il => ContainsWindowExpression(il.Left) || il.List.Any(ContainsWindowExpression),
                _ => false
            };
        }

        private static void ValidateNoWindowInClauses(SelectStatement select)
        {
            if (ContainsWindowExpression(select.Where))
                throw new Exception("Window functions are not allowed in the WHERE clause.");
            if (select.GroupBy.Any(ContainsWindowExpression))
                throw new Exception("Window functions are not allowed in the GROUP BY clause.");
            if (ContainsWindowExpression(select.Having))
                throw new Exception("Window functions are not allowed in the HAVING clause.");
            foreach (var j in select.Joins)
            {
                if (ContainsWindowExpression(j.On))
                    throw new Exception("Window functions are not allowed in the JOIN ON clause.");
            }
        }

        private async Task<(LazyFrame UpdatedLazy, List<SelectItem> RewrittenProjections, List<SqlOrderBy> RewrittenOrderBy)> MaterializeWindowExpressionsAsync(
            LazyFrame currentLazy,
            List<SelectItem> projections,
            List<SqlOrderBy> orderBy,
            List<ActiveTableInfo>? activeTables,
            Dictionary<string, string>? postAggKeyToAlias,
            Dictionary<string, Expr>? postAggAliasMap,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            bool anyWin = projections.Any(p => ContainsWindowExpression(p.Expression)) ||
                          orderBy.Any(o => ContainsWindowExpression(o.Expression));
            if (!anyWin)
            {
                return (currentLazy, projections, orderBy);
            }

            var winList = new List<(SqlWindowExpression WinExpr, string ColName)>();

            SqlExpression RewriteWin(SqlExpression expr)
            {
                switch (expr)
                {
                    case SqlWindowExpression win:
                    {
                        string colName = $"__win_{winList.Count}";
                        winList.Add((win, colName));
                        return new SqlColumnRef(colName);
                    }
                    case SqlBinaryExpression b:
                        return new SqlBinaryExpression(RewriteWin(b.Left), b.Operator, RewriteWin(b.Right));
                    case SqlUnaryExpression u:
                        return new SqlUnaryExpression(u.Operator, RewriteWin(u.Operand));
                    case SqlFunctionCall fn:
                        return new SqlFunctionCall(fn.FunctionName, fn.Arguments.Select(RewriteWin).ToList());
                    case SqlCaseExpression c:
                        return new SqlCaseExpression(
                            c.InputExpression != null ? RewriteWin(c.InputExpression) : null,
                            c.WhenClauses.Select(w => new SqlCaseWhen(RewriteWin(w.Condition), RewriteWin(w.Result))).ToList(),
                            c.ElseExpression != null ? RewriteWin(c.ElseExpression) : null);
                    case SqlCastExpression cast:
                        return new SqlCastExpression(RewriteWin(cast.Expression), cast.TargetType, cast.TryCast);
                    case SqlBetweenExpression btw:
                        return new SqlBetweenExpression(RewriteWin(btw.Expression), RewriteWin(btw.Low), RewriteWin(btw.High), btw.Negated);
                    case SqlLikeExpression lk:
                        return new SqlLikeExpression(RewriteWin(lk.Expression), RewriteWin(lk.Pattern), lk.EscapeChar, lk.Negated);
                    case SqlInListExpression il:
                        return new SqlInListExpression(RewriteWin(il.Left), il.List.Select(RewriteWin).ToList());
                    default:
                        return expr;
                }
            }

            var rewrittenProjs = projections.Select(p => new SelectItem(RewriteWin(p.Expression), p.Alias)).ToList();
            var rewrittenOrder = orderBy.Select(o => new SqlOrderBy(RewriteWin(o.Expression), o.Descending)).ToList();

            var df = await currentLazy.Collect().ConfigureAwait(false);
            var workingCols = new List<ISeries>(df.Columns.Count + winList.Count);
            workingCols.AddRange(df.Columns);

            foreach (var (winExpr, colName) in winList)
            {
                var winSeries = EvaluateWindowExpression(
                    df,
                    winExpr,
                    colName,
                    activeTables,
                    postAggKeyToAlias,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    cteScope,
                    options);
                workingCols.Add(winSeries);
            }

            return (new DataFrame(workingCols).Lazy(), rewrittenProjs, rewrittenOrder);
        }

        private ISeries EvaluateWindowExpression(
            DataFrame df,
            SqlWindowExpression winExpr,
            string outputColName,
            List<ActiveTableInfo>? activeTables,
            Dictionary<string, string>? postAggKeyToAlias,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            int rowCount = df.RowCount;
            string fnName = winExpr.Function.FunctionName.ToUpperInvariant();

            SqlExpression RewritePostAgg(SqlExpression expr)
            {
                if (postAggKeyToAlias == null || activeTables == null) return expr;
                return expr switch
                {
                    SqlFunctionCall call when IsAggregateFunction(call) =>
                        new SqlColumnRef(postAggKeyToAlias[GetAggregateCanonicalKey(call, activeTables)]),
                    SqlFunctionCall call => new SqlFunctionCall(call.FunctionName, call.Arguments.Select(RewritePostAgg).ToList()),
                    SqlBinaryExpression b => new SqlBinaryExpression(RewritePostAgg(b.Left), b.Operator, RewritePostAgg(b.Right)),
                    SqlUnaryExpression u => new SqlUnaryExpression(u.Operator, RewritePostAgg(u.Operand)),
                    SqlCaseExpression c => new SqlCaseExpression(
                        c.InputExpression != null ? RewritePostAgg(c.InputExpression) : null,
                        c.WhenClauses.Select(w => new SqlCaseWhen(RewritePostAgg(w.Condition), RewritePostAgg(w.Result))).ToList(),
                        c.ElseExpression != null ? RewritePostAgg(c.ElseExpression) : null),
                    SqlCastExpression cast => new SqlCastExpression(RewritePostAgg(cast.Expression), cast.TargetType, cast.TryCast),
                    _ => expr
                };
            }

            // Evaluate input argument(s)
            ISeries? arg0 = null;
            ISeries? defaultArg = null;
            int lagLeadOffset = 1;

            if (fnName is "ROW_NUMBER" or "RANK" or "DENSE_RANK")
            {
                if (winExpr.Function.Arguments.Count != 0)
                    throw new Exception($"{fnName}() takes 0 arguments.");
            }
            else if (fnName is "LAG" or "LEAD")
            {
                if (winExpr.Function.Arguments.Count < 1 || winExpr.Function.Arguments.Count > 3)
                    throw new Exception($"{fnName} expects 1 to 3 arguments.");
                arg0 = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(winExpr.Function.Arguments[0]), "__win_arg0", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                if (winExpr.Function.Arguments.Count >= 2)
                {
                    var offSeries = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(winExpr.Function.Arguments[1]), "__win_off", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                    if (offSeries.Length > 0 && offSeries.ValidityMask.IsValid(0))
                    {
                        lagLeadOffset = Convert.ToInt32(offSeries.Get(0), CultureInfo.InvariantCulture);
                        if (lagLeadOffset < 0) throw new Exception($"{fnName} offset must be non-negative.");
                    }
                }
                if (winExpr.Function.Arguments.Count == 3)
                {
                    defaultArg = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(winExpr.Function.Arguments[2]), "__win_def", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                }
            }
            else if (fnName is "FIRST_VALUE" or "LAST_VALUE")
            {
                if (winExpr.Function.Arguments.Count != 1)
                    throw new Exception($"{fnName} expects exactly 1 argument.");
                arg0 = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(winExpr.Function.Arguments[0]), "__win_arg0", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
            }
            else if (fnName is "SUM" or "AVG" or "MIN" or "MAX" or "COUNT")
            {
                if (winExpr.Function.Arguments.Count != 1)
                    throw new Exception($"{fnName} expects exactly 1 argument.");
                if (fnName == "COUNT" && winExpr.Function.Arguments[0] is SqlStarRef)
                {
                    arg0 = null; // COUNT(*)
                }
                else
                {
                    arg0 = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(winExpr.Function.Arguments[0]), "__win_arg0", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                }
            }
            else
            {
                throw new NotSupportedException($"Window function '{winExpr.Function.FunctionName}' is not supported.");
            }

            // Handle 0-row DataFrame cleanly
            if (rowCount == 0)
            {
                return CreateEmptyWindowResultSeries(fnName, arg0, defaultArg, outputColName);
            }

            // 1. Partition rows (NULL == NULL per SQL standard)
            var spec = winExpr.Over;
            List<List<int>> partitions;
            if (spec.PartitionBy.Count == 0)
            {
                var all = new List<int>(rowCount);
                for (int r = 0; r < rowCount; r++) all.Add(r);
                partitions = new List<List<int>> { all };
            }
            else
            {
                var partCols = new ISeries[spec.PartitionBy.Count];
                for (int p = 0; p < spec.PartitionBy.Count; p++)
                {
                    partCols[p] = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(spec.PartitionBy[p]), $"__wp_{p}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                }

                var groups = new Dictionary<CorrelationKey, List<int>>();
                partitions = new List<List<int>>();
                for (int r = 0; r < rowCount; r++)
                {
                    var keyVals = new object?[partCols.Length];
                    for (int p = 0; p < partCols.Length; p++)
                    {
                        keyVals[p] = partCols[p].ValidityMask.IsValid(r) ? partCols[p].Get(r) : null;
                    }
                    var key = new CorrelationKey(keyVals);
                    if (!groups.TryGetValue(key, out var list))
                    {
                        list = new List<int>();
                        groups[key] = list;
                        partitions.Add(list);
                    }
                    list.Add(r);
                }
            }

            // 2. Sort each partition by ORDER BY
            var orderCols = new ISeries[spec.OrderBy.Count];
            var orderDescs = new bool[spec.OrderBy.Count];
            for (int o = 0; o < spec.OrderBy.Count; o++)
            {
                orderCols[o] = EvaluateSqlExpressionOnDataFrame(df, RewritePostAgg(spec.OrderBy[o].Expression), $"__wo_{o}", activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                orderDescs[o] = spec.OrderBy[o].Descending;
            }

            if (orderCols.Length > 0)
            {
                var comparer = new WindowRowComparer(orderCols, orderDescs);
                foreach (var part in partitions)
                {
                    part.Sort(comparer);
                }
            }

            // 3. Determine effective window frame
            SqlWindowFrame effectiveFrame = spec.Frame ?? (spec.OrderBy.Count > 0
                ? new SqlWindowFrame(
                    WindowFrameUnit.Range,
                    new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding),
                    new WindowFrameBound(WindowFrameBoundKind.CurrentRow))
                : new SqlWindowFrame(
                    WindowFrameUnit.Rows,
                    new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding),
                    new WindowFrameBound(WindowFrameBoundKind.UnboundedFollowing)));

            // 4. Evaluate into row-indexed output array or typed series
            if (fnName is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "COUNT")
            {
                var dst = new Int32Series(outputColName, rowCount);
                var span = dst.Memory.Span;

                foreach (var part in partitions)
                {
                    if (fnName == "ROW_NUMBER")
                    {
                        for (int i = 0; i < part.Count; i++)
                        {
                            span[part[i]] = i + 1;
                            dst.ValidityMask.SetValid(part[i]);
                        }
                    }
                    else if (fnName == "RANK")
                    {
                        int currentRank = 1;
                        for (int i = 0; i < part.Count; i++)
                        {
                            if (i > 0 && !AreOrderPeers(part[i - 1], part[i], orderCols))
                            {
                                currentRank = i + 1;
                            }
                            span[part[i]] = currentRank;
                            dst.ValidityMask.SetValid(part[i]);
                        }
                    }
                    else if (fnName == "DENSE_RANK")
                    {
                        int currentRank = 1;
                        for (int i = 0; i < part.Count; i++)
                        {
                            if (i > 0 && !AreOrderPeers(part[i - 1], part[i], orderCols))
                            {
                                currentRank++;
                            }
                            span[part[i]] = currentRank;
                            dst.ValidityMask.SetValid(part[i]);
                        }
                    }
                    else // COUNT
                    {
                        for (int i = 0; i < part.Count; i++)
                        {
                            var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                            int count = 0;
                            if (startIdx <= endIdx)
                            {
                                if (arg0 == null)
                                {
                                    count = endIdx - startIdx + 1;
                                }
                                else
                                {
                                    for (int j = startIdx; j <= endIdx; j++)
                                    {
                                        if (arg0.ValidityMask.IsValid(part[j])) count++;
                                    }
                                }
                            }
                            span[part[i]] = count; // Empty frame COUNT returns 0
                            dst.ValidityMask.SetValid(part[i]);
                        }
                    }
                }
                return dst;
            }

            if (fnName is "LAG" or "LEAD")
            {
                var rowSources = new ISeries?[rowCount];
                var rowSourceIdx = new int[rowCount];
                string resultType = defaultArg != null
                    ? InferUnifiedSqlType(new[] { arg0!, defaultArg })
                    : GetSqlTypeFromSeries(arg0!);
                if (resultType == "NULL") resultType = "INT";

                var wArg0 = WidenSeriesToSqlType(arg0!, resultType, "__win_w0");
                var wDef = defaultArg != null ? WidenSeriesToSqlType(defaultArg, resultType, "__win_wd") : null;
                int dir = fnName == "LAG" ? -lagLeadOffset : lagLeadOffset;

                foreach (var part in partitions)
                {
                    for (int i = 0; i < part.Count; i++)
                    {
                        int outRow = part[i];
                        int targetPartIdx = i + dir;
                        if (targetPartIdx >= 0 && targetPartIdx < part.Count)
                        {
                            int srcRow = part[targetPartIdx];
                            if (wArg0.ValidityMask.IsValid(srcRow))
                            {
                                rowSources[outRow] = wArg0;
                                rowSourceIdx[outRow] = srcRow;
                            }
                        }
                        else if (wDef != null && wDef.ValidityMask.IsValid(outRow))
                        {
                            rowSources[outRow] = wDef;
                            rowSourceIdx[outRow] = outRow;
                        }
                    }
                }

                return BuildRemappedSeries(outputColName, resultType, rowCount, rowSources, rowSourceIdx);
            }

            if (fnName is "FIRST_VALUE" or "LAST_VALUE")
            {
                string resultType = GetSqlTypeFromSeries(arg0!);
                if (resultType == "NULL") resultType = "INT";
                var wArg0 = WidenSeriesToSqlType(arg0!, resultType, "__win_w0");
                var rowSources = new ISeries?[rowCount];
                var rowSourceIdx = new int[rowCount];

                foreach (var part in partitions)
                {
                    for (int i = 0; i < part.Count; i++)
                    {
                        int outRow = part[i];
                        var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                        if (startIdx <= endIdx)
                        {
                            int chosenPos = fnName == "FIRST_VALUE" ? startIdx : endIdx;
                            int srcRow = part[chosenPos];
                            if (wArg0.ValidityMask.IsValid(srcRow))
                            {
                                rowSources[outRow] = wArg0;
                                rowSourceIdx[outRow] = srcRow;
                            }
                        }
                    }
                }

                return BuildRemappedSeries(outputColName, resultType, rowCount, rowSources, rowSourceIdx);
            }

            if (fnName == "AVG")
            {
                var dst = new Float64Series(outputColName, rowCount);
                foreach (var part in partitions)
                {
                    for (int i = 0; i < part.Count; i++)
                    {
                        int outRow = part[i];
                        var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                        double sum = 0;
                        int cnt = 0;
                        if (startIdx <= endIdx)
                        {
                            for (int j = startIdx; j <= endIdx; j++)
                            {
                                int r = part[j];
                                if (arg0!.ValidityMask.IsValid(r))
                                {
                                    sum += Convert.ToDouble(arg0.Get(r), CultureInfo.InvariantCulture);
                                    cnt++;
                                }
                            }
                        }
                        if (cnt == 0) dst.ValidityMask.SetNull(outRow);
                        else { dst.Memory.Span[outRow] = sum / cnt; dst.ValidityMask.SetValid(outRow); }
                    }
                }
                return dst;
            }

            if (fnName == "SUM")
            {
                string srcType = GetSqlTypeFromSeries(arg0!);
                string outType = srcType is "FLOAT" ? "FLOAT" : srcType == "BIGINT" ? "BIGINT" : "INT";
                if (outType == "FLOAT")
                {
                    var dst = new Float64Series(outputColName, rowCount);
                    foreach (var part in partitions)
                    {
                        for (int i = 0; i < part.Count; i++)
                        {
                            int outRow = part[i];
                            var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                            double sum = 0;
                            int cnt = 0;
                            for (int j = startIdx; j <= endIdx; j++)
                            {
                                int r = part[j];
                                if (arg0!.ValidityMask.IsValid(r))
                                {
                                    sum += Convert.ToDouble(arg0.Get(r), CultureInfo.InvariantCulture);
                                    cnt++;
                                }
                            }
                            if (cnt == 0) dst.ValidityMask.SetNull(outRow);
                            else { dst.Memory.Span[outRow] = sum; dst.ValidityMask.SetValid(outRow); }
                        }
                    }
                    return dst;
                }
                if (outType == "BIGINT")
                {
                    var dst = new Int64Series(outputColName, rowCount);
                    foreach (var part in partitions)
                    {
                        for (int i = 0; i < part.Count; i++)
                        {
                            int outRow = part[i];
                            var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                            long sum = 0;
                            int cnt = 0;
                            for (int j = startIdx; j <= endIdx; j++)
                            {
                                int r = part[j];
                                if (arg0!.ValidityMask.IsValid(r))
                                {
                                    sum += Convert.ToInt64(arg0.Get(r), CultureInfo.InvariantCulture);
                                    cnt++;
                                }
                            }
                            if (cnt == 0) dst.ValidityMask.SetNull(outRow);
                            else { dst.Memory.Span[outRow] = sum; dst.ValidityMask.SetValid(outRow); }
                        }
                    }
                    return dst;
                }
                {
                    var dst = new Int32Series(outputColName, rowCount);
                    foreach (var part in partitions)
                    {
                        for (int i = 0; i < part.Count; i++)
                        {
                            int outRow = part[i];
                            var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                            long sum = 0;
                            int cnt = 0;
                            for (int j = startIdx; j <= endIdx; j++)
                            {
                                int r = part[j];
                                if (arg0!.ValidityMask.IsValid(r))
                                {
                                    sum += Convert.ToInt32(arg0.Get(r), CultureInfo.InvariantCulture);
                                    cnt++;
                                }
                            }
                            if (cnt == 0) dst.ValidityMask.SetNull(outRow);
                            else { dst.Memory.Span[outRow] = checked((int)sum); dst.ValidityMask.SetValid(outRow); }
                        }
                    }
                    return dst;
                }
            }

            // MIN / MAX
            {
                bool isMin = fnName == "MIN";
                string resultType = GetSqlTypeFromSeries(arg0!);
                if (resultType == "NULL") resultType = "INT";
                var wArg0 = WidenSeriesToSqlType(arg0!, resultType, "__win_w0");
                var rowSources = new ISeries?[rowCount];
                var rowSourceIdx = new int[rowCount];

                foreach (var part in partitions)
                {
                    for (int i = 0; i < part.Count; i++)
                    {
                        int outRow = part[i];
                        var (startIdx, endIdx) = ResolveFrameBounds(part, i, effectiveFrame, orderCols, orderDescs);
                        int bestRow = -1;
                        object? bestVal = null;
                        for (int j = startIdx; j <= endIdx; j++)
                        {
                            int r = part[j];
                            if (!wArg0.ValidityMask.IsValid(r)) continue;
                            object? curVal = wArg0.Get(r);
                            if (curVal == null) continue;
                            if (bestRow < 0)
                            {
                                bestRow = r;
                                bestVal = curVal;
                            }
                            else
                            {
                                int cmp = CompareScalarValues(curVal, bestVal!);
                                if ((isMin && cmp < 0) || (!isMin && cmp > 0))
                                {
                                    bestRow = r;
                                    bestVal = curVal;
                                }
                            }
                        }

                        if (bestRow >= 0)
                        {
                            rowSources[outRow] = wArg0;
                            rowSourceIdx[outRow] = bestRow;
                        }
                    }
                }

                return BuildRemappedSeries(outputColName, resultType, rowCount, rowSources, rowSourceIdx);
            }
        }

        private static ISeries CreateEmptyWindowResultSeries(string fnName, ISeries? arg0, ISeries? defaultArg, string outputColName)
        {
            if (fnName is "ROW_NUMBER" or "RANK" or "DENSE_RANK" or "COUNT")
            {
                return new Int32Series(outputColName, 0);
            }
            if (fnName == "AVG")
            {
                return new Float64Series(outputColName, 0);
            }
            string type = arg0 != null ? GetSqlTypeFromSeries(arg0) : "INT";
            if (defaultArg != null && type == "NULL") type = GetSqlTypeFromSeries(defaultArg);
            if (type == "NULL") type = "INT";
            return CreateAllNullSqlSeries(outputColName, type, 0);
        }

        private static ISeries BuildRemappedSeries(string targetName, string sqlType, int rowCount, ISeries?[] rowSources, int[] sourceIndices)
        {
            switch (sqlType)
            {
                case "FLOAT":
                {
                    var dst = new Float64Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Float64Series;
                        int sr = sourceIndices[r];
                        if (src == null || !src.ValidityMask.IsValid(sr)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[sr]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "BIGINT":
                {
                    var dst = new Int64Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Int64Series;
                        int sr = sourceIndices[r];
                        if (src == null || !src.ValidityMask.IsValid(sr)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[sr]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "INT":
                {
                    var dst = new Int32Series(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as Int32Series;
                        int sr = sourceIndices[r];
                        if (src == null || !src.ValidityMask.IsValid(sr)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[sr]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "BIT":
                {
                    var dst = new BooleanSeries(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as BooleanSeries;
                        int sr = sourceIndices[r];
                        if (src == null || !src.ValidityMask.IsValid(sr)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[sr]; dst.ValidityMask.SetValid(r); }
                    }
                    return dst;
                }
                case "DATETIME":
                {
                    var dst = new TimeSeries(targetName, rowCount);
                    for (int r = 0; r < rowCount; r++)
                    {
                        var src = rowSources[r] as TimeSeries;
                        int sr = sourceIndices[r];
                        if (src == null || !src.ValidityMask.IsValid(sr)) dst.ValidityMask.SetNull(r);
                        else { dst.Memory.Span[r] = src.Memory.Span[sr]; dst.ValidityMask.SetValid(r); }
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
                        int sr = sourceIndices[r];
                        if (rs != null && rs.ValidityMask.IsValid(sr))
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
                                var sr = sourceIndices[r];
                                if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(sr))
                                    uv.Take(dst, sr, r);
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
                        int sr = sourceIndices[r];
                        if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(sr))
                            totalBytes += uv.GetSpan(sr).Length;
                        else if (rowSources[r] is Utf8StringSeries su && su.ValidityMask.IsValid(sr))
                            totalBytes += su.GetStringSpan(sr).Length;
                    }
                    var dstU8 = new Utf8StringSeries(targetName, rowCount, checked((int)totalBytes));
                    var dstData = dstU8.DataBytes.Span;
                    var dstOffsets = dstU8.Offsets.Span;
                    int offset = 0;
                    for (int r = 0; r < rowCount; r++)
                    {
                        dstOffsets[r] = offset;
                        int sr = sourceIndices[r];
                        if (rowSources[r] is Utf8ViewSeries uv && uv.ValidityMask.IsValid(sr))
                        {
                            var sp = uv.GetSpan(sr);
                            sp.CopyTo(dstData.Slice(offset));
                            offset += sp.Length;
                            dstU8.ValidityMask.SetValid(r);
                        }
                        else if (rowSources[r] is Utf8StringSeries su && su.ValidityMask.IsValid(sr))
                        {
                            var sp = su.GetStringSpan(sr);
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

        private static (int StartIdx, int EndIdx) ResolveFrameBounds(
            List<int> partition,
            int pos,
            SqlWindowFrame frame,
            ISeries[] orderCols,
            bool[] orderDescs)
        {
            int n = partition.Count;
            if (n == 0) return (0, -1);

            if (frame.Unit == WindowFrameUnit.Rows)
            {
                int start = frame.Start.Kind switch
                {
                    WindowFrameBoundKind.UnboundedPreceding => 0,
                    WindowFrameBoundKind.UnboundedFollowing => n - 1,
                    WindowFrameBoundKind.CurrentRow => pos,
                    WindowFrameBoundKind.Preceding => pos - EvalIntOffset(frame.Start.Offset),
                    WindowFrameBoundKind.Following => pos + EvalIntOffset(frame.Start.Offset),
                    _ => 0
                };
                int end = frame.End.Kind switch
                {
                    WindowFrameBoundKind.UnboundedPreceding => 0,
                    WindowFrameBoundKind.UnboundedFollowing => n - 1,
                    WindowFrameBoundKind.CurrentRow => pos,
                    WindowFrameBoundKind.Preceding => pos - EvalIntOffset(frame.End.Offset),
                    WindowFrameBoundKind.Following => pos + EvalIntOffset(frame.End.Offset),
                    _ => n - 1
                };

                if (start < 0) start = 0;
                if (end >= n) end = n - 1;
                if (start > end || end < 0 || start >= n) return (0, -1); // Empty frame
                return (start, end);
            }
            else
            {
                // RANGE frame
                int start = ResolveRangeBound(partition, pos, frame.Start, isStart: true, orderCols, orderDescs);
                int end = ResolveRangeBound(partition, pos, frame.End, isStart: false, orderCols, orderDescs);
                if (start < 0) start = 0;
                if (end >= n) end = n - 1;
                if (start > end || end < 0 || start >= n) return (0, -1);
                return (start, end);
            }
        }

        private static int ResolveRangeBound(
            List<int> partition,
            int pos,
            WindowFrameBound bound,
            bool isStart,
            ISeries[] orderCols,
            bool[] orderDescs)
        {
            int n = partition.Count;
            if (bound.Kind == WindowFrameBoundKind.UnboundedPreceding) return 0;
            if (bound.Kind == WindowFrameBoundKind.UnboundedFollowing) return n - 1;

            if (bound.Kind == WindowFrameBoundKind.CurrentRow)
            {
                if (orderCols.Length == 0) return isStart ? 0 : n - 1;
                int row = partition[pos];
                if (isStart)
                {
                    int s = pos;
                    while (s > 0 && AreOrderPeers(partition[s - 1], row, orderCols)) s--;
                    return s;
                }
                else
                {
                    int e = pos;
                    while (e + 1 < n && AreOrderPeers(partition[e + 1], row, orderCols)) e++;
                    return e;
                }
            }

            if (orderCols.Length != 1)
            {
                throw new Exception("RANGE frame with numeric offset requires exactly 1 ORDER BY column.");
            }

            var ordCol = orderCols[0];
            bool desc = orderDescs[0];
            int curRow = partition[pos];
            if (!ordCol.ValidityMask.IsValid(curRow))
            {
                // NULL peer group only
                if (isStart)
                {
                    int s = pos;
                    while (s > 0 && !ordCol.ValidityMask.IsValid(partition[s - 1])) s--;
                    return s;
                }
                else
                {
                    int e = pos;
                    while (e + 1 < n && !ordCol.ValidityMask.IsValid(partition[e + 1])) e++;
                    return e;
                }
            }

            double curVal = Convert.ToDouble(ordCol.Get(curRow), CultureInfo.InvariantCulture);
            double offset = EvalDoubleOffset(bound.Offset);
            bool isPreceding = bound.Kind == WindowFrameBoundKind.Preceding;

            if (isStart)
            {
                // Find first index in partition satisfying lower bound
                double target = (!desc && isPreceding) || (desc && !isPreceding)
                    ? curVal - offset
                    : curVal + offset;
                for (int i = 0; i < n; i++)
                {
                    int r = partition[i];
                    if (!ordCol.ValidityMask.IsValid(r)) continue;
                    double v = Convert.ToDouble(ordCol.Get(r), CultureInfo.InvariantCulture);
                    bool ok = desc ? v <= target : v >= target;
                    if (ok) return i;
                }
                return n; // Empty
            }
            else
            {
                // Find last index in partition satisfying upper bound
                double target = (!desc && isPreceding) || (desc && !isPreceding)
                    ? curVal - offset
                    : curVal + offset;
                int lastValid = -1;
                for (int i = 0; i < n; i++)
                {
                    int r = partition[i];
                    if (!ordCol.ValidityMask.IsValid(r)) continue;
                    double v = Convert.ToDouble(ordCol.Get(r), CultureInfo.InvariantCulture);
                    bool ok = desc ? v >= target : v <= target;
                    if (ok) lastValid = i;
                }
                return lastValid;
            }
        }

        private static int EvalIntOffset(SqlExpression? expr)
        {
            if (expr is SqlLiteral lit && lit.Value != null)
            {
                int val = Convert.ToInt32(lit.Value, CultureInfo.InvariantCulture);
                if (val < 0) throw new Exception("Window frame offset must be non-negative.");
                return val;
            }
            throw new Exception("Window frame offset must be a non-negative numeric literal.");
        }

        private static double EvalDoubleOffset(SqlExpression? expr)
        {
            if (expr is SqlLiteral lit && lit.Value != null)
            {
                double val = Convert.ToDouble(lit.Value, CultureInfo.InvariantCulture);
                if (val < 0) throw new Exception("Window frame offset must be non-negative.");
                return val;
            }
            throw new Exception("Window frame offset must be a non-negative numeric literal.");
        }

        private static bool AreOrderPeers(int rowA, int rowB, ISeries[] orderCols)
        {
            for (int o = 0; o < orderCols.Length; o++)
            {
                var col = orderCols[o];
                bool va = col.ValidityMask.IsValid(rowA);
                bool vb = col.ValidityMask.IsValid(rowB);
                if (!va && !vb) continue;
                if (va != vb) return false;
                object? a = col.Get(rowA);
                object? b = col.Get(rowB);
                if (a == null && b == null) continue;
                if (a == null || b == null) return false;
                if (CompareScalarValues(a, b) != 0) return false;
            }
            return true;
        }

        private sealed class WindowRowComparer : IComparer<int>
        {
            private readonly ISeries[] _cols;
            private readonly bool[] _descs;

            public WindowRowComparer(ISeries[] cols, bool[] descs)
            {
                _cols = cols;
                _descs = descs;
            }

            public int Compare(int rowA, int rowB)
            {
                for (int i = 0; i < _cols.Length; i++)
                {
                    var col = _cols[i];
                    bool va = col.ValidityMask.IsValid(rowA);
                    bool vb = col.ValidityMask.IsValid(rowB);
                    if (!va && !vb) continue;
                    // NULLS FIRST for ASC, NULLS LAST for DESC (T-SQL standard)
                    if (!va) return _descs[i] ? 1 : -1;
                    if (!vb) return _descs[i] ? -1 : 1;

                    object? a = col.Get(rowA);
                    object? b = col.Get(rowB);
                    if (a == null && b == null) continue;
                    if (a == null) return _descs[i] ? 1 : -1;
                    if (b == null) return _descs[i] ? -1 : 1;

                    int cmp = CompareScalarValues(a, b);
                    if (cmp != 0) return _descs[i] ? -cmp : cmp;
                }
                return rowA.CompareTo(rowB);
            }
        }
    }
}
