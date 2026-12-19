using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Glacier.Polaris;
using Glacier.Polaris.Data;
using Glacier.Sql.Catalog;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    public partial class QueryPlanner
    {
        private async Task<LazyFrame> ExecuteSingleJoinAsync(
            LazyFrame currentLazy,
            LazyFrame joinLazy,
            SqlJoin join,
            int joinHop,
            List<ActiveTableInfo> leftTables,
            ActiveTableInfo rightActiveInfo,
            TableMetadata joinTableMeta,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered,
            bool anyRightRenamed,
            HashSet<string> usedPhysicalCols,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            string joinKind = join.JoinType.ToUpperInvariant();
            var rightTableList = new List<ActiveTableInfo> { rightActiveInfo };

            if (joinKind == "CROSS")
            {
                var currentDf = await currentLazy.Collect().ConfigureAwait(false);
                var joinDf = await joinLazy.Collect().ConfigureAwait(false);
                if (currentDf.RowCount == 0 || joinDf.RowCount == 0)
                {
                    return BuildZeroRowJoinResult(currentDf, joinDf, leftTables, joinTableMeta, leftOrderedCols, rightPhysMap, rightPhysOrdered, joinKind).Lazy();
                }

                currentLazy = currentDf.Lazy();
                joinLazy = joinDf.Lazy();
                if (anyRightRenamed)
                {
                    joinLazy = joinLazy.Map(df => RenameColumnsNonMutating(df, rightPhysMap));
                }
                return currentLazy.Join(joinLazy, on: "", JoinType.Cross);
            }

            if (join.On == null)
            {
                throw new Exception($"ON clause is required for {join.JoinType} JOIN.");
            }

            // Decompose ON into AND-conjuncts and classify equality keys vs residual predicates
            var conjuncts = new List<SqlExpression>();
            FlattenAndConjuncts(join.On, conjuncts);

            var equiKeys = new List<(string LeftKeyPhys, string RightKeyOrig)>();
            var residualPredicates = new List<SqlExpression>();

            foreach (var c in conjuncts)
            {
                if (c is SqlBinaryExpression bin &&
                    bin.Operator == "=" &&
                    bin.Left is SqlColumnRef lCol &&
                    bin.Right is SqlColumnRef rCol &&
                    TryResolveJoinKeysBidirectional(lCol, rCol, leftTables, rightTableList, out string lPhys, out string rOrig))
                {
                    equiKeys.Add((lPhys, rOrig));
                }
                else
                {
                    residualPredicates.Add(c);
                }
            }

            // Collect both sides for 0-row safety (matches v1.1.1 Polaris guard)
            var leftDf = await currentLazy.Collect().ConfigureAwait(false);
            var rightDf = await joinLazy.Collect().ConfigureAwait(false);

            if (leftDf.RowCount == 0 || rightDf.RowCount == 0)
            {
                return BuildZeroRowJoinResult(leftDf, rightDf, leftTables, joinTableMeta, leftOrderedCols, rightPhysMap, rightPhysOrdered, joinKind).Lazy();
            }

            // Fast path: Pure single-key or multi-key equality join (no residual predicates)
            if (residualPredicates.Count == 0 && equiKeys.Count > 0)
            {
                return ExecutePureEquiJoin(
                    leftDf.Lazy(),
                    rightDf.Lazy(),
                    equiKeys,
                    joinKind,
                    joinHop,
                    leftOrderedCols,
                    rightPhysMap,
                    rightPhysOrdered,
                    usedPhysicalCols);
            }

            // General path: Hybrid equi+residual OR pure inequality/range join with full OUTER support
            var combinedTables = new List<ActiveTableInfo>(leftTables.Count + 1);
            combinedTables.AddRange(leftTables);
            combinedTables.Add(rightActiveInfo);

            var fullPredicate = CombineWithAnd(conjuncts)!;
            var matchedPairs = await FindMatchingJoinPairsAsync(
                leftDf,
                rightDf,
                equiKeys,
                residualPredicates,
                fullPredicate,
                leftTables,
                rightTableList,
                combinedTables,
                leftOrderedCols,
                rightPhysMap,
                rightPhysOrdered,
                inserted,
                deleted,
                materializedSubqueries,
                cteScope,
                options).ConfigureAwait(false);

            return MaterializeJoinFromPairs(
                leftDf,
                rightDf,
                matchedPairs,
                joinKind,
                leftTables,
                joinTableMeta,
                leftOrderedCols,
                rightPhysMap,
                rightPhysOrdered).Lazy();
        }

        private static LazyFrame ExecutePureEquiJoin(
            LazyFrame currentLazy,
            LazyFrame joinLazy,
            List<(string LeftKeyPhys, string RightKeyOrig)> equiKeys,
            string joinKind,
            int joinHop,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered,
            HashSet<string> usedPhysicalCols)
        {
            if (equiKeys.Count == 1)
            {
                string leftKeyPhys = equiKeys[0].LeftKeyPhys;
                string rightKeyOrig = equiKeys[0].RightKeyOrig;

                if (joinKind == "RIGHT")
                {
                    string tempJoinKey = AllocateUniqueTempJoinKey(usedPhysicalCols, joinHop);
                    currentLazy = currentLazy.Map(df => AddCopiedKeyColumn(df, leftKeyPhys, tempJoinKey));
                    joinLazy = joinLazy.Map(df => PrepareJoinedRightFrame(df, rightPhysMap, rightKeyOrig, tempJoinKey));
                    currentLazy = joinLazy.Join(currentLazy, on: tempJoinKey, JoinType.Left);
                    var allCols = new List<string>(leftOrderedCols.Count + rightPhysOrdered.Count);
                    allCols.AddRange(leftOrderedCols);
                    allCols.AddRange(rightPhysOrdered);
                    return currentLazy.Select(allCols.Select(Expr.Col).ToArray());
                }

                if (joinKind == "FULL")
                {
                    string tempJoinKey = AllocateUniqueTempJoinKey(usedPhysicalCols, joinHop);
                    currentLazy = currentLazy.Map(df => AddCopiedKeyColumn(df, leftKeyPhys, tempJoinKey));
                    joinLazy = joinLazy.Map(df => PrepareJoinedRightFrame(df, rightPhysMap, rightKeyOrig, tempJoinKey));
                    currentLazy = joinLazy.Join(currentLazy, on: tempJoinKey, JoinType.Outer);
                    var allCols = new List<string>(leftOrderedCols.Count + rightPhysOrdered.Count);
                    allCols.AddRange(leftOrderedCols);
                    allCols.AddRange(rightPhysOrdered);
                    return currentLazy.Select(allCols.Select(Expr.Col).ToArray());
                }

                joinLazy = joinLazy.Map(df => PrepareJoinedRightFrame(df, rightPhysMap, rightKeyOrig, leftKeyPhys));
                var jt = joinKind == "LEFT" ? JoinType.Left : JoinType.Inner;
                return currentLazy.Join(joinLazy, on: leftKeyPhys, jt);
            }

            // Multi-key equality join using unique temp join key columns
            var tempKeys = new string[equiKeys.Count];
            for (int k = 0; k < equiKeys.Count; k++)
            {
                tempKeys[k] = AllocateUniqueTempJoinKey(usedPhysicalCols, joinHop * 100 + k);
            }

            currentLazy = currentLazy.Map(df =>
            {
                var cols = new List<ISeries>(df.Columns.Count + tempKeys.Length);
                cols.AddRange(df.Columns);
                for (int k = 0; k < equiKeys.Count; k++)
                {
                    var src = FindColumnIgnoreCase(df, equiKeys[k].LeftKeyPhys) ?? throw new Exception($"Join key '{equiKeys[k].LeftKeyPhys}' not found.");
                    cols.Add(CloneSeriesWithName(src, tempKeys[k]));
                }
                return new DataFrame(cols);
            });

            joinLazy = joinLazy.Map(df =>
            {
                var cols = new List<ISeries>(df.Columns.Count + tempKeys.Length);
                foreach (var c in df.Columns)
                {
                    cols.Add(rightPhysMap.TryGetValue(c.Name, out var target) && !c.Name.Equals(target, StringComparison.Ordinal)
                        ? CloneSeriesWithName(c, target)
                        : c);
                }
                for (int k = 0; k < equiKeys.Count; k++)
                {
                    var src = FindColumnIgnoreCase(df, equiKeys[k].RightKeyOrig) ?? throw new Exception($"Join key '{equiKeys[k].RightKeyOrig}' not found.");
                    cols.Add(CloneSeriesWithName(src, tempKeys[k]));
                }
                return new DataFrame(cols);
            });

            var projectedCols = new List<string>(leftOrderedCols.Count + rightPhysOrdered.Count);
            projectedCols.AddRange(leftOrderedCols);
            projectedCols.AddRange(rightPhysOrdered);

            if (joinKind == "RIGHT")
            {
                return joinLazy.Join(currentLazy, tempKeys, tempKeys, JoinType.Left).Select(projectedCols.Select(Expr.Col).ToArray());
            }
            if (joinKind == "FULL")
            {
                return currentLazy.Join(joinLazy, tempKeys, tempKeys, JoinType.Outer).Select(projectedCols.Select(Expr.Col).ToArray());
            }
            var multiJt = joinKind == "LEFT" ? JoinType.Left : JoinType.Inner;
            return currentLazy.Join(joinLazy, tempKeys, tempKeys, multiJt).Select(projectedCols.Select(Expr.Col).ToArray());
        }

        private bool TryResolveJoinKeysBidirectional(
            SqlColumnRef leftCol,
            SqlColumnRef rightCol,
            List<ActiveTableInfo> leftTables,
            List<ActiveTableInfo> rightTables,
            out string leftKeyPhys,
            out string rightKeyOrig)
        {
            if (TryResolveColumnName(leftCol, leftTables, out string leftNormal) &&
                TryResolveColumnName(rightCol, rightTables, out string rightNormal))
            {
                leftKeyPhys = leftNormal;
                rightKeyOrig = rightCol.ColumnName;
                return true;
            }

            if (TryResolveColumnName(rightCol, leftTables, out string leftSwapped) &&
                TryResolveColumnName(leftCol, rightTables, out string rightSwapped))
            {
                leftKeyPhys = leftSwapped;
                rightKeyOrig = leftCol.ColumnName;
                return true;
            }

            leftKeyPhys = string.Empty;
            rightKeyOrig = string.Empty;
            return false;
        }

        private async Task<List<(int LeftIdx, int RightIdx)>> FindMatchingJoinPairsAsync(
            DataFrame leftDf,
            DataFrame rightDf,
            List<(string LeftKeyPhys, string RightKeyOrig)> equiKeys,
            List<SqlExpression> residualPredicates,
            SqlExpression fullPredicate,
            List<ActiveTableInfo> leftTables,
            List<ActiveTableInfo> rightTables,
            List<ActiveTableInfo> combinedTables,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            // Strategy 1: If we have equality keys, use Polaris hash join on row IDs to narrow candidate pairs
            if (equiKeys.Count > 0)
            {
                var lRid = new Int32Series("__l_rid", leftDf.RowCount);
                for (int i = 0; i < leftDf.RowCount; i++) lRid.Memory.Span[i] = i;

                var rRid = new Int32Series("__r_rid", rightDf.RowCount);
                for (int i = 0; i < rightDf.RowCount; i++) rRid.Memory.Span[i] = i;

                var lCols = new List<ISeries>(equiKeys.Count + 1) { lRid };
                var lJoinKeys = new string[equiKeys.Count];
                for (int k = 0; k < equiKeys.Count; k++)
                {
                    string jk = $"__eq_jk_{k}";
                    lJoinKeys[k] = jk;
                    var src = FindColumnIgnoreCase(leftDf, equiKeys[k].LeftKeyPhys) ?? throw new Exception($"Join key '{equiKeys[k].LeftKeyPhys}' not found.");
                    lCols.Add(CloneSeriesWithName(src, jk));
                }

                var rCols = new List<ISeries>(equiKeys.Count + 1) { rRid };
                for (int k = 0; k < equiKeys.Count; k++)
                {
                    var src = FindColumnIgnoreCase(rightDf, equiKeys[k].RightKeyOrig) ?? throw new Exception($"Join key '{equiKeys[k].RightKeyOrig}' not found.");
                    rCols.Add(CloneSeriesWithName(src, lJoinKeys[k]));
                }

                var candDf = await new DataFrame(lCols).Lazy()
                    .Join(new DataFrame(rCols).Lazy(), lJoinKeys, lJoinKeys, JoinType.Inner)
                    .Collect()
                    .ConfigureAwait(false);

                if (candDf.RowCount == 0)
                {
                    return new List<(int, int)>();
                }

                var lIndices = ((Int32Series)candDf.GetColumn("__l_rid")).Memory.Span.ToArray();
                var rIndices = ((Int32Series)candDf.GetColumn("__r_rid")).Memory.Span.ToArray();
                var residualPred = CombineWithAnd(residualPredicates)!;
                return FilterCandidatePairs(
                    leftDf, rightDf, lIndices, rIndices, residualPred,
                    combinedTables, leftOrderedCols, rightPhysMap, rightPhysOrdered,
                    inserted, deleted, materializedSubqueries, cteScope, options);
            }

            // Strategy 2: Range / inequality index acceleration when a conjunct is (leftCol op rightCol) or (leftCol BETWEEN rLo AND rHi)
            if (TryFindRangeCandidatePairs(leftDf, rightDf, residualPredicates, leftTables, rightTables, out var rangePairs))
            {
                if (rangePairs.Count == 0)
                {
                    return rangePairs;
                }

                var lIndices = new int[rangePairs.Count];
                var rIndices = new int[rangePairs.Count];
                for (int i = 0; i < rangePairs.Count; i++)
                {
                    lIndices[i] = rangePairs[i].LeftIdx;
                    rIndices[i] = rangePairs[i].RightIdx;
                }

                return FilterCandidatePairs(
                    leftDf, rightDf, lIndices, rIndices, fullPredicate,
                    combinedTables, leftOrderedCols, rightPhysMap, rightPhysOrdered,
                    inserted, deleted, materializedSubqueries, cteScope, options);
            }

            // Strategy 3: Chunked cross-product evaluation (for <>, OR, compound expressions)
            var result = new List<(int LeftIdx, int RightIdx)>();
            int leftRows = leftDf.RowCount;
            int rightRows = rightDf.RowCount;
            int batchLeft = Math.Max(1, Math.Min(leftRows, Math.Max(1, 32768 / Math.Max(1, rightRows))));

            for (int start = 0; start < leftRows; start += batchLeft)
            {
                int count = Math.Min(batchLeft, leftRows - start);
                int totalCand = count * rightRows;
                var lIndices = new int[totalCand];
                var rIndices = new int[totalCand];
                int idx = 0;
                for (int l = start; l < start + count; l++)
                {
                    for (int r = 0; r < rightRows; r++)
                    {
                        lIndices[idx] = l;
                        rIndices[idx] = r;
                        idx++;
                    }
                }

                var batchMatches = FilterCandidatePairs(
                    leftDf, rightDf, lIndices, rIndices, fullPredicate,
                    combinedTables, leftOrderedCols, rightPhysMap, rightPhysOrdered,
                    inserted, deleted, materializedSubqueries, cteScope, options);
                result.AddRange(batchMatches);
            }

            return result;
        }

        private bool TryFindRangeCandidatePairs(
            DataFrame leftDf,
            DataFrame rightDf,
            List<SqlExpression> conjuncts,
            List<ActiveTableInfo> leftTables,
            List<ActiveTableInfo> rightTables,
            out List<(int LeftIdx, int RightIdx)> pairs)
        {
            pairs = new List<(int, int)>();

            // Look for leftCol op rightCol (where op in <, <=, >, >=)
            foreach (var c in conjuncts)
            {
                if (c is SqlBinaryExpression bin &&
                    bin.Operator is "<" or "<=" or ">" or ">=" &&
                    bin.Left is SqlColumnRef c1 &&
                    bin.Right is SqlColumnRef c2)
                {
                    string op = bin.Operator;
                    string? leftColPhys = null;
                    string? rightColOrig = null;

                    if (TryResolveColumnName(c1, leftTables, out string l1) && TryResolveColumnName(c2, rightTables, out _))
                    {
                        leftColPhys = l1;
                        rightColOrig = c2.ColumnName;
                    }
                    else if (TryResolveColumnName(c2, leftTables, out string l2) && TryResolveColumnName(c1, rightTables, out _))
                    {
                        leftColPhys = l2;
                        rightColOrig = c1.ColumnName;
                        op = FlipComparisonOp(op);
                    }

                    if (leftColPhys != null && rightColOrig != null)
                    {
                        var lSeries = FindColumnIgnoreCase(leftDf, leftColPhys);
                        var rSeries = FindColumnIgnoreCase(rightDf, rightColOrig);
                        if (lSeries != null && rSeries != null && IsNumericOrTimeSeries(lSeries) && IsNumericOrTimeSeries(rSeries))
                        {
                            pairs = ProbeSortedRangeJoin(lSeries, rSeries, op);
                            return true;
                        }
                    }
                }
                else if (c is SqlBetweenExpression btw &&
                         !btw.Negated &&
                         btw.Expression is SqlColumnRef valCol &&
                         btw.Low is SqlColumnRef loCol &&
                         btw.High is SqlColumnRef hiCol &&
                         TryResolveColumnName(valCol, leftTables, out string valPhys) &&
                         TryResolveColumnName(loCol, rightTables, out _) &&
                         TryResolveColumnName(hiCol, rightTables, out _))
                {
                    var lSeries = FindColumnIgnoreCase(leftDf, valPhys);
                    var rLoSeries = FindColumnIgnoreCase(rightDf, loCol.ColumnName);
                    if (lSeries != null && rLoSeries != null && IsNumericOrTimeSeries(lSeries) && IsNumericOrTimeSeries(rLoSeries))
                    {
                        // Probe >= loCol via binary search, then FilterCandidatePairs checks <= hiCol
                        pairs = ProbeSortedRangeJoin(lSeries, rLoSeries, ">=");
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsNumericOrTimeSeries(ISeries s) =>
            s is Int32Series or Int64Series or Float64Series or Float32Series or TimeSeries or DateSeries or DatetimeSeries;

        private static string FlipComparisonOp(string op) => op switch
        {
            "<" => ">",
            "<=" => ">=",
            ">" => "<",
            ">=" => "<=",
            _ => op
        };

        private static List<(int LeftIdx, int RightIdx)> ProbeSortedRangeJoin(ISeries leftSeries, ISeries rightSeries, string op)
        {
            // Sort non-null right rows by numeric/timestamp double value for O((N+M) log M) binary search
            var rightEntries = new List<(double Val, int RowIdx)>(rightSeries.Length);
            for (int r = 0; r < rightSeries.Length; r++)
            {
                if (!rightSeries.ValidityMask.IsValid(r)) continue;
                object? rv = rightSeries.Get(r);
                if (rv == null) continue;
                rightEntries.Add((Convert.ToDouble(rv, System.Globalization.CultureInfo.InvariantCulture), r));
            }
            rightEntries.Sort((a, b) => a.Val.CompareTo(b.Val));

            var pairs = new List<(int, int)>();
            if (rightEntries.Count == 0) return pairs;

            for (int l = 0; l < leftSeries.Length; l++)
            {
                if (!leftSeries.ValidityMask.IsValid(l)) continue;
                object? lv = leftSeries.Get(l);
                if (lv == null) continue;
                double lVal = Convert.ToDouble(lv, System.Globalization.CultureInfo.InvariantCulture);

                if (op is ">" or ">=")
                {
                    // Find upper bound in rightEntries where rVal < lVal (or rVal <= lVal)
                    bool inclusive = op == ">=";
                    int lo = 0, hi = rightEntries.Count;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        bool ok = inclusive ? rightEntries[mid].Val <= lVal : rightEntries[mid].Val < lVal;
                        if (ok) lo = mid + 1;
                        else hi = mid;
                    }
                    for (int k = 0; k < lo; k++)
                    {
                        pairs.Add((l, rightEntries[k].RowIdx));
                    }
                }
                else // "<" or "<="
                {
                    bool inclusive = op == "<=";
                    int lo = 0, hi = rightEntries.Count;
                    while (lo < hi)
                    {
                        int mid = lo + ((hi - lo) >> 1);
                        bool ok = inclusive ? rightEntries[mid].Val >= lVal : rightEntries[mid].Val > lVal;
                        if (ok) hi = mid;
                        else lo = mid + 1;
                    }
                    for (int k = lo; k < rightEntries.Count; k++)
                    {
                        pairs.Add((l, rightEntries[k].RowIdx));
                    }
                }
            }

            return pairs;
        }

        private List<(int LeftIdx, int RightIdx)> FilterCandidatePairs(
            DataFrame leftDf,
            DataFrame rightDf,
            int[] lIndices,
            int[] rIndices,
            SqlExpression predicate,
            List<ActiveTableInfo> combinedTables,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?> materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            if (lIndices.Length == 0) return new List<(int, int)>();

            var candDf = MaterializeCandidateFrame(leftDf, rightDf, lIndices, rIndices, leftOrderedCols, rightPhysMap, rightPhysOrdered);
            var maskSeries = CoerceSeriesToBoolean(
                EvaluateSqlExpressionOnDataFrame(candDf, predicate, "__j_pred", combinedTables, inserted, deleted, materializedSubqueries, cteScope, options),
                "__j_pred");

            var passed = new List<(int, int)>();
            var span = maskSeries.Memory.Span;
            var mask = maskSeries.ValidityMask;
            for (int i = 0; i < lIndices.Length; i++)
            {
                if (mask.IsValid(i) && span[i])
                {
                    passed.Add((lIndices[i], rIndices[i]));
                }
            }
            return passed;
        }

        private static DataFrame MaterializeCandidateFrame(
            DataFrame leftDf,
            DataFrame rightDf,
            int[] lIndices,
            int[] rIndices,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered)
        {
            var cols = new List<ISeries>(leftOrderedCols.Count + rightPhysOrdered.Count);
            foreach (var lColName in leftOrderedCols)
            {
                var src = FindColumnIgnoreCase(leftDf, lColName) ?? throw new Exception($"Left column '{lColName}' not found.");
                cols.Add(TakeSeriesWithNullableIndices(src, null, lColName, lIndices));
            }

            var physToOrig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in rightPhysMap)
            {
                physToOrig[kvp.Value] = kvp.Key;
            }

            foreach (var rPhysName in rightPhysOrdered)
            {
                string origName = physToOrig[rPhysName];
                var src = FindColumnIgnoreCase(rightDf, origName) ?? throw new Exception($"Right column '{origName}' not found.");
                cols.Add(TakeSeriesWithNullableIndices(src, null, rPhysName, rIndices));
            }

            return new DataFrame(cols);
        }

        private static DataFrame MaterializeJoinFromPairs(
            DataFrame leftDf,
            DataFrame rightDf,
            List<(int LeftIdx, int RightIdx)> matchedPairs,
            string joinKind,
            List<ActiveTableInfo> leftTables,
            TableMetadata rightMeta,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered)
        {
            bool includeUnmatchedLeft = joinKind is "LEFT" or "FULL";
            bool includeUnmatchedRight = joinKind is "RIGHT" or "FULL";

            var leftMatched = includeUnmatchedLeft ? new bool[leftDf.RowCount] : null;
            var rightMatched = includeUnmatchedRight ? new bool[rightDf.RowCount] : null;

            int estimatedCount = matchedPairs.Count + (includeUnmatchedLeft ? leftDf.RowCount : 0) + (includeUnmatchedRight ? rightDf.RowCount : 0);
            var outLeftIdx = new List<int>(estimatedCount);
            var outRightIdx = new List<int>(estimatedCount);

            foreach (var (l, r) in matchedPairs)
            {
                outLeftIdx.Add(l);
                outRightIdx.Add(r);
                if (leftMatched != null) leftMatched[l] = true;
                if (rightMatched != null) rightMatched[r] = true;
            }

            if (leftMatched != null)
            {
                for (int l = 0; l < leftMatched.Length; l++)
                {
                    if (!leftMatched[l])
                    {
                        outLeftIdx.Add(l);
                        outRightIdx.Add(-1);
                    }
                }
            }

            if (rightMatched != null)
            {
                for (int r = 0; r < rightMatched.Length; r++)
                {
                    if (!rightMatched[r])
                    {
                        outLeftIdx.Add(-1);
                        outRightIdx.Add(r);
                    }
                }
            }

            if (outLeftIdx.Count == 0)
            {
                return BuildZeroRowJoinResult(leftDf, rightDf, leftTables, rightMeta, leftOrderedCols, rightPhysMap, rightPhysOrdered, "INNER");
            }

            var lSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(outLeftIdx);
            var rSpan = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(outRightIdx);

            var leftMetaMap = new Dictionary<string, ColumnMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in leftTables)
            {
                foreach (var c in t.Metadata.Columns)
                {
                    if (t.PhysicalColumns.TryGetValue(c.Name, out var phys))
                        leftMetaMap[phys] = c;
                }
            }

            var rightPhysToMeta = new Dictionary<string, ColumnMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in rightMeta.Columns)
            {
                if (rightPhysMap.TryGetValue(c.Name, out var phys))
                    rightPhysToMeta[phys] = c;
            }

            var resultCols = new List<ISeries>(leftOrderedCols.Count + rightPhysOrdered.Count);
            foreach (var lPhys in leftOrderedCols)
            {
                var src = FindColumnIgnoreCase(leftDf, lPhys);
                leftMetaMap.TryGetValue(lPhys, out var meta);
                resultCols.Add(TakeSeriesWithNullableIndices(src, meta, lPhys, lSpan));
            }

            foreach (var rPhys in rightPhysOrdered)
            {
                rightPhysToMeta.TryGetValue(rPhys, out var meta);
                var src = meta != null ? FindColumnIgnoreCase(rightDf, meta.Name) : null;
                resultCols.Add(TakeSeriesWithNullableIndices(src, meta, rPhys, rSpan));
            }

            return new DataFrame(resultCols);
        }

        private static ISeries TakeSeriesWithNullableIndices(ISeries? src, ColumnMetadata? fallbackMeta, string targetName, ReadOnlySpan<int> indices)
        {
            if (src == null)
            {
                return CreateTypedNullSeries(null, fallbackMeta, targetName, indices.Length);
            }

            int len = indices.Length;
            if (src is Utf8ViewSeries uv)
            {
                var dst = uv.TakeView(indices);
                if (!dst.Name.Equals(targetName, StringComparison.Ordinal))
                    dst.Rename(targetName);
                return dst;
            }
            if (src is Utf8StringSeries u8)
            {
                long totalBytes = 0;
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx >= 0 && u8.ValidityMask.IsValid(idx))
                    {
                        totalBytes += u8.GetStringSpan(idx).Length;
                    }
                }
                var dst = new Utf8StringSeries(targetName, len, checked((int)totalBytes));
                var dstData = dst.DataBytes.Span;
                var dstOffsets = dst.Offsets.Span;
                int offset = 0;
                for (int i = 0; i < len; i++)
                {
                    dstOffsets[i] = offset;
                    int idx = indices[i];
                    if (idx >= 0 && u8.ValidityMask.IsValid(idx))
                    {
                        var sp = u8.GetStringSpan(idx);
                        sp.CopyTo(dstData.Slice(offset));
                        offset += sp.Length;
                        dst.ValidityMask.SetValid(i);
                    }
                    else
                    {
                        dst.ValidityMask.SetNull(i);
                    }
                }
                dstOffsets[len] = offset;
                return dst;
            }

            if (src is Int32Series i32)
            {
                var dst = new Int32Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx < 0 || !i32.ValidityMask.IsValid(idx)) dst.ValidityMask.SetNull(i);
                    else { dst.Memory.Span[i] = i32.Memory.Span[idx]; dst.ValidityMask.SetValid(i); }
                }
                return dst;
            }
            if (src is Int64Series i64)
            {
                var dst = new Int64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx < 0 || !i64.ValidityMask.IsValid(idx)) dst.ValidityMask.SetNull(i);
                    else { dst.Memory.Span[i] = i64.Memory.Span[idx]; dst.ValidityMask.SetValid(i); }
                }
                return dst;
            }
            if (src is Float64Series f64)
            {
                var dst = new Float64Series(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx < 0 || !f64.ValidityMask.IsValid(idx)) dst.ValidityMask.SetNull(i);
                    else { dst.Memory.Span[i] = f64.Memory.Span[idx]; dst.ValidityMask.SetValid(i); }
                }
                return dst;
            }
            if (src is BooleanSeries bs)
            {
                var dst = new BooleanSeries(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx < 0 || !bs.ValidityMask.IsValid(idx)) dst.ValidityMask.SetNull(i);
                    else { dst.Memory.Span[i] = bs.Memory.Span[idx]; dst.ValidityMask.SetValid(i); }
                }
                return dst;
            }
            if (src is TimeSeries ts)
            {
                var dst = new TimeSeries(targetName, len);
                for (int i = 0; i < len; i++)
                {
                    int idx = indices[i];
                    if (idx < 0 || !ts.ValidityMask.IsValid(idx)) dst.ValidityMask.SetNull(i);
                    else { dst.Memory.Span[i] = ts.Memory.Span[idx]; dst.ValidityMask.SetValid(i); }
                }
                return dst;
            }

            var cloned = src.CloneEmpty(len);
            cloned.Rename(targetName);
            var safeIdx = new int[len];
            for (int i = 0; i < len; i++) safeIdx[i] = indices[i] < 0 ? 0 : indices[i];
            if (src.Length > 0) src.Take(cloned, safeIdx);
            for (int i = 0; i < len; i++)
            {
                if (indices[i] < 0 || !src.ValidityMask.IsValid(indices[i])) cloned.ValidityMask.SetNull(i);
            }
            return cloned;
        }
    }
}
