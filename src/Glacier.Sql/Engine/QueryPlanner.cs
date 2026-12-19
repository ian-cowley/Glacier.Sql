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
        private readonly CatalogManager _catalog;

        public QueryPlanner(CatalogManager catalog)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        public LazyFrame PlanQuery(SelectStatement select, DataFrame? inserted = null, DataFrame? deleted = null)
        {
            return PlanQueryAsync(select, inserted, deleted).GetAwaiter().GetResult();
        }

        public Task<LazyFrame> PlanQueryAsync(SelectStatement select, DataFrame? inserted = null, DataFrame? deleted = null)
        {
            return PlanQueryInternalAsync(select, inserted, deleted, cteScope: null, options: null);
        }

        internal Task<LazyFrame> PlanQueryAsync(
            SelectStatement select,
            DataFrame? inserted,
            DataFrame? deleted,
            PlanExecutionOptions? options)
        {
            return PlanQueryInternalAsync(select, inserted, deleted, cteScope: null, options);
        }

        private async Task<LazyFrame> PlanQueryInternalAsync(
            SelectStatement select,
            DataFrame? inserted,
            DataFrame? deleted,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            ValidateNoWindowInClauses(select);

            if (select.WithCtes.Count > 0)
            {
                cteScope = await EvaluateCtesAsync(select, cteScope, inserted, deleted, options).ConfigureAwait(false);
            }

            if (select.SetOperations.Count > 0)
            {
                return await ExecuteSetOperationsAsync(select, inserted, deleted, cteScope, options).ConfigureAwait(false);
            }

            return await PlanQueryCoreAsync(select, inserted, deleted, cteScope, options).ConfigureAwait(false);
        }

        private async Task<LazyFrame> PlanQueryCoreAsync(
            SelectStatement select,
            DataFrame? inserted,
            DataFrame? deleted,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            var materializedSubqueries = new Dictionary<object, object?>();
            var subqueryCounter = new SubqueryCounter();

            if (select.From == null)
            {
                var dummyCols = new List<ISeries> { new Int32Series("dummy", new[] { 1 }) };
                var dummyDf = new DataFrame(dummyCols);
                var lazy = dummyDf.Lazy();

                var clonedDummyProjs = new List<SelectItem>(select.Projections.Count);
                foreach (var p in select.Projections)
                {
                    var (rewrittenExpr, updatedLazy) = await MaterializeSubqueriesInExpressionAsync(
                        p.Expression,
                        activeTables: null,
                        currentLazy: lazy,
                        inserted,
                        deleted,
                        materializedSubqueries,
                        subqueryCounter,
                        cteScope,
                        options).ConfigureAwait(false);
                    if (updatedLazy != null) lazy = updatedLazy;
                    clonedDummyProjs.Add(new SelectItem(rewrittenExpr, p.Alias));
                }

                (lazy, clonedDummyProjs, _) = await MaterializeWindowExpressionsAsync(
                    lazy, clonedDummyProjs, new List<SqlOrderBy>(), null, null, null, inserted, deleted, materializedSubqueries, cteScope, options).ConfigureAwait(false);

                for (int i = 0; i < clonedDummyProjs.Count; i++)
                {
                    var p = clonedDummyProjs[i];
                    var (rewrittenColExpr, nextLazy) = await MaterializeColumnarExpressionsAsync(
                        p.Expression, null, lazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                    lazy = nextLazy;
                    clonedDummyProjs[i] = new SelectItem(rewrittenColExpr, p.Alias);
                }

                var dummyProj = clonedDummyProjs
                    .Select(p => CompileExpression(p.Expression, null, false, inserted, deleted, materializedSubqueries).Alias(p.Alias ?? "result"))
                    .ToArray();
                lazy = lazy.Select(dummyProj);
                return ApplyOffsetAndLimit(lazy, select);
            }

            // 1. Resolve all leaf table references (catalog tables, views, CTEs, derived subqueries, Parquet/CSV/IPC files)
            int totalLeaves = 1 + select.Joins.Count;
            var leafRefs = new List<SqlTableRef>(totalLeaves) { select.From };
            foreach (var j in select.Joins) leafRefs.Add(j.Table);

            var leafMetas = new List<TableMetadata>(totalLeaves);
            var leafLazys = new List<LazyFrame>(totalLeaves);
            var origLeafInfos = new List<ActiveTableInfo>(totalLeaves);
            var estLeafRows = new List<long>(totalLeaves);

            for (int i = 0; i < totalLeaves; i++)
            {
                var (meta, leafLazy) = await ResolveTableRefAsync(leafRefs[i], inserted, deleted, isJoinedTable: i > 0, cteScope, options, neededColumns: null).ConfigureAwait(false);
                leafMetas.Add(meta);
                leafLazys.Add(leafLazy);
                string logicalName = GetTableRefLogicalName(leafRefs[i], meta);
                string? alias = GetTableRefAlias(leafRefs[i]);
                origLeafInfos.Add(CreateIdentityActiveTable(logicalName, alias, meta));

                long est = 1000;
                if (leafRefs[i] is SqlTableSource ts && cteScope?.TryGet(ts.TableName, out var cteBound) == true && cteBound != null)
                {
                    est = cteBound.MaterializedFrame.RowCount;
                }
                else if (leafRefs[i] is SqlTableSource ts2 && _catalog.TableExists(ts2.TableName))
                {
                    var catMeta = _catalog.GetTable(ts2.TableName)!;
                    var bufEntry = _catalog.BufferPool.GetOrLoad(catMeta);
                    using (bufEntry.AcquireReadLock())
                    {
                        est = bufEntry.RowCount;
                    }
                }
                estLeafRows.Add(est);
            }

            // 2. Projection Pushdown for external file scans + Predicate Pushdown into leaves before joins
            var neededColsByLeaf = ComputeNeededColumnsByLeaf(select, origLeafInfos);
            var (pushedByLeaf, remainingWhere) = PartitionWhereForPushdown(select.Where, origLeafInfos, select.Joins);

            for (int i = 0; i < totalLeaves; i++)
            {
                var leafActive = new List<ActiveTableInfo> { origLeafInfos[i] };

                if (leafRefs[i] is SqlFileTableSource && neededColsByLeaf.TryGetValue(i, out var neededSet) && neededSet.Count > 0)
                {
                    var projCols = leafMetas[i].Columns
                        .Where(c => neededSet.Contains(c.Name))
                        .Select(c => Expr.Col(c.Name))
                        .ToArray();
                    if (projCols.Length > 0 && projCols.Length < leafMetas[i].Columns.Count)
                    {
                        leafLazys[i] = leafLazys[i].Select(projCols);
                    }
                }

                if (pushedByLeaf.TryGetValue(i, out var leafPreds))
                {
                    foreach (var pred in leafPreds)
                    {
                        var (rewrittenPred, nextLeafLazy) = await MaterializeColumnarExpressionsAsync(
                            pred, leafActive, leafLazys[i], inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        leafLazys[i] = nextLeafLazy.Filter(CompileExpression(rewrittenPred, leafActive, false, inserted, deleted, materializedSubqueries));
                        estLeafRows[i] = Math.Max(1L, (long)(estLeafRows[i] * 0.33));
                    }
                }
            }

            // 3. Process JOINS (using cost-based inner-join reordering when safe, else textual order)
            var usedPhysicalCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var orderedPhysicalCols = new List<string>();
            var activeTablesByOrigIdx = new ActiveTableInfo[totalLeaves];
            LazyFrame currentLazy;

            if (TryComputeOptimalInnerJoinOrder(select, origLeafInfos, estLeafRows, out int startLeafIdx, out var reorderedSteps))
            {
                currentLazy = leafLazys[startLeafIdx];
                var startMeta = leafMetas[startLeafIdx];
                var startRef = leafRefs[startLeafIdx];
                foreach (var c in startMeta.Columns) usedPhysicalCols.Add(c.Name);
                orderedPhysicalCols.AddRange(startMeta.Columns.Select(c => c.Name));
                activeTablesByOrigIdx[startLeafIdx] = CreateIdentityActiveTable(GetTableRefLogicalName(startRef, startMeta), GetTableRefAlias(startRef), startMeta);

                var currentJoinedTables = new List<ActiveTableInfo> { activeTablesByOrigIdx[startLeafIdx] };

                for (int stepIdx = 0; stepIdx < reorderedSteps.Count; stepIdx++)
                {
                    var step = reorderedSteps[stepIdx];
                    int rIdx = step.RightLeafIndex;
                    var joinTableMeta = leafMetas[rIdx];
                    var joinLazy = leafLazys[rIdx];
                    var joinRef = leafRefs[rIdx];

                    var rightPhysMap = new Dictionary<string, string>(joinTableMeta.Columns.Count, StringComparer.OrdinalIgnoreCase);
                    var rightPhysOrdered = new List<string>(joinTableMeta.Columns.Count);
                    foreach (var col in joinTableMeta.Columns)
                    {
                        string physName = AllocateUniquePhysicalName(col.Name, usedPhysicalCols);
                        rightPhysMap[col.Name] = physName;
                        rightPhysOrdered.Add(physName);
                    }

                    var rightActiveInfo = new ActiveTableInfo(GetTableRefLogicalName(joinRef, joinTableMeta), GetTableRefAlias(joinRef), joinTableMeta, rightPhysMap);
                    activeTablesByOrigIdx[rIdx] = rightActiveInfo;

                    var leftTablesSnapshot = new List<ActiveTableInfo>(currentJoinedTables);
                    var leftOrderedCols = new List<string>(orderedPhysicalCols);
                    currentJoinedTables.Add(rightActiveInfo);

                    string leftKeyPhys = activeTablesByOrigIdx[step.EdgeLeftLeafIndex!.Value].PhysicalColumns[step.LeftColOrig!];
                    string rightKeyOrig = step.RightColOrig!;

                    var leftDf = await currentLazy.Collect().ConfigureAwait(false);
                    var rightDf = await joinLazy.Collect().ConfigureAwait(false);

                    if (leftDf.RowCount == 0 || rightDf.RowCount == 0)
                    {
                        currentLazy = BuildZeroRowJoinResult(leftDf, rightDf, leftTablesSnapshot, joinTableMeta, leftOrderedCols, rightPhysMap, rightPhysOrdered, "INNER").Lazy();
                    }
                    else
                    {
                        currentLazy = ExecutePureEquiJoin(
                            leftDf.Lazy(),
                            rightDf.Lazy(),
                            new List<(string, string)> { (leftKeyPhys, rightKeyOrig) },
                            "INNER",
                            stepIdx,
                            leftOrderedCols,
                            rightPhysMap,
                            rightPhysOrdered,
                            usedPhysicalCols);
                    }
                    orderedPhysicalCols.AddRange(rightPhysOrdered);
                }
            }
            else
            {
                currentLazy = leafLazys[0];
                var firstMeta = leafMetas[0];
                var firstRef = leafRefs[0];
                foreach (var c in firstMeta.Columns) usedPhysicalCols.Add(c.Name);
                orderedPhysicalCols.AddRange(firstMeta.Columns.Select(c => c.Name));
                activeTablesByOrigIdx[0] = CreateIdentityActiveTable(GetTableRefLogicalName(firstRef, firstMeta), GetTableRefAlias(firstRef), firstMeta);

                var currentJoinedTables = new List<ActiveTableInfo> { activeTablesByOrigIdx[0] };

                for (int joinHop = 0; joinHop < select.Joins.Count; joinHop++)
                {
                    var join = select.Joins[joinHop];
                    int rIdx = joinHop + 1;
                    var joinTableMeta = leafMetas[rIdx];
                    var joinLazy = leafLazys[rIdx];
                    var joinRef = leafRefs[rIdx];

                    var rightPhysMap = new Dictionary<string, string>(joinTableMeta.Columns.Count, StringComparer.OrdinalIgnoreCase);
                    var rightPhysOrdered = new List<string>(joinTableMeta.Columns.Count);
                    bool anyRightRenamed = false;

                    foreach (var col in joinTableMeta.Columns)
                    {
                        string physName = AllocateUniquePhysicalName(col.Name, usedPhysicalCols);
                        rightPhysMap[col.Name] = physName;
                        rightPhysOrdered.Add(physName);
                        if (!physName.Equals(col.Name, StringComparison.Ordinal))
                        {
                            anyRightRenamed = true;
                        }
                    }

                    var rightActiveInfo = new ActiveTableInfo(GetTableRefLogicalName(joinRef, joinTableMeta), GetTableRefAlias(joinRef), joinTableMeta, rightPhysMap);
                    activeTablesByOrigIdx[rIdx] = rightActiveInfo;

                    var leftTablesSnapshot = new List<ActiveTableInfo>(currentJoinedTables);
                    var leftOrderedCols = new List<string>(orderedPhysicalCols);
                    currentJoinedTables.Add(rightActiveInfo);

                    currentLazy = await ExecuteSingleJoinAsync(
                        currentLazy,
                        joinLazy,
                        join,
                        joinHop,
                        leftTablesSnapshot,
                        rightActiveInfo,
                        joinTableMeta,
                        leftOrderedCols,
                        rightPhysMap,
                        rightPhysOrdered,
                        anyRightRenamed,
                        usedPhysicalCols,
                        inserted,
                        deleted,
                        materializedSubqueries,
                        cteScope,
                        options).ConfigureAwait(false);

                    orderedPhysicalCols.AddRange(rightPhysOrdered);
                }
            }

            // Preserve original SQL FROM/JOIN order in activeTables for SELECT * and unprefixed ambiguity resolution
            var activeTables = activeTablesByOrigIdx.ToList();

            // 4. Process remaining WHERE clause
            if (remainingWhere != null)
            {
                var (rewrittenWhere, updatedLazy) = await MaterializeSubqueriesInExpressionAsync(
                    remainingWhere,
                    activeTables,
                    currentLazy,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    subqueryCounter,
                    cteScope,
                    options).ConfigureAwait(false);

                if (updatedLazy != null)
                {
                    currentLazy = updatedLazy;
                }

                (rewrittenWhere, currentLazy) = await MaterializeColumnarExpressionsAsync(
                    rewrittenWhere,
                    activeTables,
                    currentLazy,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    subqueryCounter,
                    cteScope,
                    options).ConfigureAwait(false);

                var predicate = CompileExpression(rewrittenWhere, activeTables, false, inserted, deleted, materializedSubqueries);
                currentLazy = currentLazy.Filter(predicate);
            }

            // Pre-materialize any subqueries in SELECT projections, HAVING, or ORDER BY
            var materializedProjections = new List<SelectItem>(select.Projections.Count);
            foreach (var proj in select.Projections)
            {
                var (rewrittenExpr, updatedLazy) = await MaterializeSubqueriesInExpressionAsync(
                    proj.Expression,
                    activeTables,
                    currentLazy,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    subqueryCounter,
                    cteScope,
                    options).ConfigureAwait(false);
                if (updatedLazy != null) currentLazy = updatedLazy;
                materializedProjections.Add(new SelectItem(rewrittenExpr, proj.Alias));
            }

            SqlExpression? materializedHaving = select.Having;
            if (materializedHaving != null)
            {
                var (rewrittenHaving, updatedLazy) = await MaterializeSubqueriesInExpressionAsync(
                    materializedHaving,
                    activeTables,
                    currentLazy,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    subqueryCounter,
                    cteScope,
                    options).ConfigureAwait(false);
                if (updatedLazy != null) currentLazy = updatedLazy;
                materializedHaving = rewrittenHaving;
            }

            var materializedOrderBy = new List<SqlOrderBy>(select.OrderBy.Count);
            foreach (var order in select.OrderBy)
            {
                var (rewrittenOrderExpr, updatedLazy) = await MaterializeSubqueriesInExpressionAsync(
                    order.Expression,
                    activeTables,
                    currentLazy,
                    inserted,
                    deleted,
                    materializedSubqueries,
                    subqueryCounter,
                    cteScope,
                    options).ConfigureAwait(false);
                if (updatedLazy != null) currentLazy = updatedLazy;
                materializedOrderBy.Add(new SqlOrderBy(rewrittenOrderExpr, order.Descending));
            }

            // 5. Process Grouping, Aggregations, HAVING, Windows, ORDER BY, and Final Projections
            bool isAggregateQuery = select.GroupBy.Count > 0 ||
                                    materializedProjections.Any(p => HasAggregateFunction(p.Expression)) ||
                                    (materializedHaving != null && HasAggregateFunction(materializedHaving));

            if (isAggregateQuery)
            {
                var groupColumns = select.GroupBy
                    .Select(g =>
                    {
                        if (g is not SqlColumnRef col)
                            throw new NotSupportedException("GROUP BY only supports direct column references.");
                        return ResolveColumnName(col, activeTables);
                    })
                    .ToArray();

                var groupColumnsSet = new HashSet<string>(groupColumns, StringComparer.OrdinalIgnoreCase);
                var extractedAggs = new List<(string Key, SqlFunctionCall Call, string TempAlias)>();
                var keyToTempAlias = new Dictionary<string, string>(StringComparer.Ordinal);

                foreach (var proj in materializedProjections)
                {
                    ExtractAggregateCalls(proj.Expression, extractedAggs, keyToTempAlias, activeTables);
                }

                if (materializedHaving != null)
                {
                    ExtractAggregateCalls(materializedHaving, extractedAggs, keyToTempAlias, activeTables);
                }

                foreach (var order in materializedOrderBy)
                {
                    ExtractAggregateCalls(order.Expression, extractedAggs, keyToTempAlias, activeTables);
                }

                bool isGrouped = groupColumns.Length > 0;
                var aggProjections = new List<Expr>(extractedAggs.Count);
                foreach (var (_, call, tempAlias) in extractedAggs)
                {
                    SqlFunctionCall evalCall = call;
                    if (call.Arguments.Count == 1 && RequiresColumnarEval(call.Arguments[0], activeTables))
                    {
                        var (rewrittenArg, nextLazy) = await MaterializeColumnarExpressionsAsync(
                            call.Arguments[0], activeTables, currentLazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        currentLazy = nextLazy;
                        evalCall = new SqlFunctionCall(call.FunctionName, new List<SqlExpression> { rewrittenArg });
                    }
                    var compiledAgg = CompileExpression(evalCall, activeTables, isAggregating: true, inserted, deleted, materializedSubqueries, isGrouped: isGrouped);
                    aggProjections.Add(compiledAgg.Alias(tempAlias));
                }

                if (isGrouped)
                {
                    currentLazy = currentLazy.GroupBy(groupColumns).Agg(aggProjections.ToArray());
                }
                else if (materializedHaving != null || materializedOrderBy.Count > 0 || materializedProjections.Any(p => ContainsWindowExpression(p.Expression)))
                {
                    var globalAggDf = await currentLazy.Select(aggProjections.ToArray()).Collect().ConfigureAwait(false);
                    currentLazy = globalAggDf.Lazy();
                }
                else
                {
                    currentLazy = currentLazy.Select(aggProjections.ToArray());
                }

                var preWindowAliasExprMap = new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase);
                foreach (var proj in materializedProjections)
                {
                    if (!ContainsWindowExpression(proj.Expression) && !RequiresColumnarEval(proj.Expression, activeTables))
                    {
                        var prePostExpr = CompilePostAggregateExpression(proj.Expression, activeTables, keyToTempAlias, aliasExprMap: null, groupColumnsSet, inserted, deleted, materializedSubqueries);
                        if (proj.Alias != null)
                        {
                            preWindowAliasExprMap[proj.Alias] = prePostExpr;
                        }
                        else if (proj.Expression is SqlColumnRef unaliasedRef)
                        {
                            string resolved = ResolveColumnName(unaliasedRef, activeTables);
                            preWindowAliasExprMap[unaliasedRef.ColumnName] = Expr.Col(resolved);
                        }
                    }
                }

                // HAVING evaluated BEFORE window functions and final projections (supports SELECT aliases)
                if (materializedHaving != null)
                {
                    if (RequiresColumnarEval(materializedHaving, activeTables))
                    {
                        var rewrittenHaving = RewriteAggregatesToTempCols(materializedHaving, keyToTempAlias, activeTables);
                        var (matHaving, nextLazy) = await MaterializeColumnarExpressionsAsync(
                            rewrittenHaving, activeTables, currentLazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        currentLazy = nextLazy.Filter(CompileExpression(matHaving, activeTables, false, inserted, deleted, materializedSubqueries));
                    }
                    else
                    {
                        var havingPredicate = CompilePostAggregateExpression(materializedHaving, activeTables, keyToTempAlias, preWindowAliasExprMap, groupColumnsSet, inserted, deleted, materializedSubqueries);
                        currentLazy = currentLazy.Filter(havingPredicate);
                    }
                }

                (currentLazy, materializedProjections, materializedOrderBy) = await MaterializeWindowExpressionsAsync(
                    currentLazy, materializedProjections, materializedOrderBy, activeTables, keyToTempAlias, null, inserted, deleted, materializedSubqueries, cteScope, options).ConfigureAwait(false);

                for (int i = 0; i < materializedProjections.Count; i++)
                {
                    var p = materializedProjections[i];
                    if (RequiresColumnarEval(p.Expression, activeTables))
                    {
                        var rewrittenProj = RewriteAggregatesToTempCols(p.Expression, keyToTempAlias, activeTables);
                        var (matProj, nextLazy) = await MaterializeColumnarExpressionsAsync(
                            rewrittenProj, activeTables, currentLazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        currentLazy = nextLazy;
                        materializedProjections[i] = new SelectItem(matProj, p.Alias);
                    }
                }

                var finalProjections = new List<Expr>(materializedProjections.Count);
                var aliasExprMap = new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase);
                var aliasDirectColMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var proj in materializedProjections)
                {
                    string finalAlias = proj.Alias ?? (proj.Expression is SqlColumnRef cr ? cr.ColumnName : proj.Expression.ToString() ?? "result");
                    var postExpr = CompilePostAggregateExpression(proj.Expression, activeTables, keyToTempAlias, aliasExprMap: null, groupColumnsSet, inserted, deleted, materializedSubqueries);
                    finalProjections.Add(postExpr.Alias(finalAlias));

                    if (proj.Alias != null)
                    {
                        aliasExprMap[proj.Alias] = postExpr;
                        if (proj.Expression is SqlFunctionCall fnCall && IsAggregateFunction(fnCall))
                        {
                            string key = GetAggregateCanonicalKey(fnCall, activeTables);
                            aliasDirectColMap[proj.Alias] = keyToTempAlias[key];
                        }
                        else if (proj.Expression is SqlColumnRef groupedRef)
                        {
                            if (groupedRef.Prefix == null && groupedRef.ColumnName.StartsWith("__win_", StringComparison.Ordinal))
                                aliasDirectColMap[proj.Alias] = groupedRef.ColumnName;
                            else if (groupedRef.Prefix == null && groupedRef.ColumnName.StartsWith("__expr_", StringComparison.Ordinal))
                                aliasDirectColMap[proj.Alias] = groupedRef.ColumnName;
                            else
                                aliasDirectColMap[proj.Alias] = ResolveColumnName(groupedRef, activeTables);
                        }
                    }
                    else if (proj.Expression is SqlColumnRef unaliasedRef)
                    {
                        string resolved = ResolveColumnName(unaliasedRef, activeTables);
                        aliasExprMap[unaliasedRef.ColumnName] = Expr.Col(resolved);
                        aliasDirectColMap[unaliasedRef.ColumnName] = resolved;
                    }
                }

                // 6a. ORDER BY on grouped/aggregated frame
                if (materializedOrderBy.Count > 0)
                {
                    var sortCols = new List<string>(materializedOrderBy.Count);
                    var sortDescs = new List<bool>(materializedOrderBy.Count);
                    var extraSortCols = new List<Expr>();

                    for (int i = 0; i < materializedOrderBy.Count; i++)
                    {
                        var order = materializedOrderBy[i];
                        sortDescs.Add(order.Descending);

                        if (order.Expression is SqlColumnRef orderCol)
                        {
                            if (orderCol.Prefix == null && aliasDirectColMap.TryGetValue(orderCol.ColumnName, out var directCol))
                            {
                                sortCols.Add(directCol);
                            }
                            else if (orderCol.Prefix == null && aliasExprMap.TryGetValue(orderCol.ColumnName, out var computedAliasExpr))
                            {
                                string helperSort = $"__sort_{i}";
                                extraSortCols.Add(computedAliasExpr.Alias(helperSort));
                                sortCols.Add(helperSort);
                            }
                            else if (orderCol.Prefix == null && (orderCol.ColumnName.StartsWith("__win_", StringComparison.Ordinal) || orderCol.ColumnName.StartsWith("__expr_", StringComparison.Ordinal)))
                            {
                                sortCols.Add(orderCol.ColumnName);
                            }
                            else
                            {
                                string resolvedGrp = ResolveColumnName(orderCol, activeTables);
                                if (!groupColumnsSet.Contains(resolvedGrp))
                                {
                                    throw new Exception($"Column '{orderCol}' in ORDER BY must appear in the GROUP BY clause or match a SELECT alias.");
                                }
                                sortCols.Add(resolvedGrp);
                            }
                        }
                        else if (order.Expression is SqlFunctionCall fnCall && IsAggregateFunction(fnCall))
                        {
                            string key = GetAggregateCanonicalKey(fnCall, activeTables);
                            sortCols.Add(keyToTempAlias[key]);
                        }
                        else
                        {
                            var computedSortExpr = CompilePostAggregateExpression(order.Expression, activeTables, keyToTempAlias, aliasExprMap, groupColumnsSet, inserted, deleted, materializedSubqueries);
                            string helperSort = $"__sort_{i}";
                            extraSortCols.Add(computedSortExpr.Alias(helperSort));
                            sortCols.Add(helperSort);
                        }
                    }

                    if (extraSortCols.Count > 0)
                    {
                        currentLazy = currentLazy.WithColumns(extraSortCols.ToArray());
                    }

                    currentLazy = currentLazy.Sort(sortCols.ToArray(), sortDescs.ToArray());
                }

                // Project final SELECT columns (stripping __agg_* and __sort_* helper columns)
                currentLazy = currentLazy.Select(finalProjections.ToArray());
            }
            else
            {
                // Standard query (no grouping or aggregation)
                (currentLazy, materializedProjections, materializedOrderBy) = await MaterializeWindowExpressionsAsync(
                    currentLazy, materializedProjections, materializedOrderBy, activeTables, null, null, inserted, deleted, materializedSubqueries, cteScope, options).ConfigureAwait(false);

                var preRewriteStringAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < materializedProjections.Count; i++)
                {
                    var p = materializedProjections[i];
                    if (p.Alias != null && MightEvaluateToString(p.Expression, activeTables, preRewriteStringAliases))
                    {
                        preRewriteStringAliases.Add(p.Alias);
                    }
                    if (RequiresColumnarEval(p.Expression, activeTables))
                    {
                        var (matExpr, nextLazy) = await MaterializeColumnarExpressionsAsync(
                            p.Expression, activeTables, currentLazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        currentLazy = nextLazy;
                        materializedProjections[i] = new SelectItem(matExpr, p.Alias);
                    }
                }

                var projections = new List<Expr>();
                var aliasExprMap = new Dictionary<string, Expr>(StringComparer.OrdinalIgnoreCase);
                var aliasDirectColMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var aliasSqlExprMap = new Dictionary<string, SqlExpression>(StringComparer.OrdinalIgnoreCase);
                var stringAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var projectedPhysicalCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var seenOutputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var proj in materializedProjections)
                {
                    if (proj.Expression is SqlStarRef star)
                    {
                        var tablesToExpand = (star.Prefix == null
                            ? activeTables
                            : activeTables.Where(t => (t.Alias ?? t.Name).Equals(star.Prefix, StringComparison.OrdinalIgnoreCase))).ToList();
                        if (star.Prefix != null && tablesToExpand.Count == 0)
                        {
                            throw new Exception($"Unknown table alias/prefix '{star.Prefix}' for '*'.");
                        }

                        foreach (var t in tablesToExpand)
                        {
                            foreach (var col in t.Metadata.Columns)
                            {
                                string physicalName = t.PhysicalColumns[col.Name];
                                string outputName = seenOutputNames.Add(col.Name) ? col.Name : physicalName;
                                while (!outputName.Equals(col.Name, StringComparison.OrdinalIgnoreCase) && !seenOutputNames.Add(outputName))
                                {
                                    outputName += "_";
                                }
                                projections.Add(Expr.Col(physicalName).Alias(outputName));
                                projectedPhysicalCols.Add(physicalName);
                            }
                        }
                    }
                    else
                    {
                        var compiled = CompileExpression(proj.Expression, activeTables, false, inserted, deleted, materializedSubqueries);
                        if (proj.Alias != null)
                        {
                            aliasExprMap[proj.Alias] = compiled;
                            aliasSqlExprMap[proj.Alias] = proj.Expression;
                            seenOutputNames.Add(proj.Alias);
                            if (preRewriteStringAliases.Contains(proj.Alias) || MightEvaluateToString(proj.Expression, activeTables, stringAliases))
                            {
                                stringAliases.Add(proj.Alias);
                            }
                            compiled = compiled.Alias(proj.Alias);
                            if (proj.Expression is SqlColumnRef cr)
                            {
                                string resolved = ResolveColumnName(cr, activeTables);
                                projectedPhysicalCols.Add(resolved);
                                aliasDirectColMap[proj.Alias] = resolved;
                            }
                        }
                        else if (proj.Expression is SqlColumnRef colRef)
                        {
                            string resolved = ResolveColumnName(colRef, activeTables);
                            projectedPhysicalCols.Add(resolved);
                            seenOutputNames.Add(colRef.ColumnName);
                            aliasExprMap[colRef.ColumnName] = Expr.Col(resolved);
                            aliasDirectColMap[colRef.ColumnName] = resolved;
                            compiled = compiled.Alias(colRef.ColumnName);
                        }
                        projections.Add(compiled);
                    }
                }

                // 5b. Non-aggregate HAVING evaluated BEFORE final Select projection
                if (materializedHaving != null)
                {
                    if (RequiresColumnarEval(materializedHaving, activeTables, stringAliases))
                    {
                        var expandedHaving = ExpandAliasesInExpression(materializedHaving, aliasSqlExprMap);
                        var (matHaving, nextLazy) = await MaterializeColumnarExpressionsAsync(
                            expandedHaving, activeTables, currentLazy, inserted, deleted, materializedSubqueries, subqueryCounter, cteScope, options).ConfigureAwait(false);
                        currentLazy = nextLazy.Filter(CompileExpression(matHaving, activeTables, false, inserted, deleted, materializedSubqueries));
                    }
                    else
                    {
                        var havingPredicate = CompileNonAggregateWithAliases(materializedHaving, activeTables, aliasExprMap, inserted, deleted, materializedSubqueries);
                        currentLazy = currentLazy.Filter(havingPredicate);
                    }
                }

                // 6b. Non-aggregate ORDER BY evaluated BEFORE final Select projection
                if (materializedOrderBy.Count > 0)
                {
                    var sortCols = new List<string>(materializedOrderBy.Count);
                    var sortDescs = new List<bool>(materializedOrderBy.Count);
                    var extraSortCols = new List<Expr>();

                    for (int i = 0; i < materializedOrderBy.Count; i++)
                    {
                        var order = materializedOrderBy[i];
                        sortDescs.Add(order.Descending);

                        if (order.Expression is SqlColumnRef col)
                        {
                            if (col.Prefix == null && aliasDirectColMap.TryGetValue(col.ColumnName, out var directSortCol))
                            {
                                sortCols.Add(directSortCol);
                            }
                            else if (col.Prefix == null && aliasExprMap.TryGetValue(col.ColumnName, out var aliasedSortExpr))
                            {
                                string helperSort = $"__sort_{i}";
                                extraSortCols.Add(aliasedSortExpr.Alias(helperSort));
                                sortCols.Add(helperSort);
                            }
                            else if (col.Prefix == null && (col.ColumnName.StartsWith("__win_", StringComparison.Ordinal) || col.ColumnName.StartsWith("__expr_", StringComparison.Ordinal)))
                            {
                                sortCols.Add(col.ColumnName);
                            }
                            else
                            {
                                string resolvedCol = ResolveColumnName(col, activeTables);
                                if (!projectedPhysicalCols.Contains(resolvedCol))
                                {
                                    throw new Exception($"Column '{col}' in ORDER BY must appear in the SELECT list.");
                                }
                                sortCols.Add(resolvedCol);
                            }
                        }
                        else if (RequiresColumnarEval(order.Expression, activeTables, stringAliases))
                        {
                            var expandedOrder = ExpandAliasesInExpression(order.Expression, aliasSqlExprMap);
                            var df = await currentLazy.Collect().ConfigureAwait(false);
                            string helperSort = $"__sort_{i}";
                            var sortSeries = EvaluateSqlExpressionOnDataFrame(df, expandedOrder, helperSort, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                            var cols = new List<ISeries>(df.Columns.Count + 1);
                            cols.AddRange(df.Columns);
                            cols.Add(sortSeries);
                            currentLazy = new DataFrame(cols).Lazy();
                            sortCols.Add(helperSort);
                        }
                        else
                        {
                            var compiledSortExpr = CompileNonAggregateWithAliases(order.Expression, activeTables, aliasExprMap, inserted, deleted, materializedSubqueries);
                            string helperSort = $"__sort_{i}";
                            extraSortCols.Add(compiledSortExpr.Alias(helperSort));
                            sortCols.Add(helperSort);
                        }
                    }

                    if (extraSortCols.Count > 0)
                    {
                        currentLazy = currentLazy.WithColumns(extraSortCols.ToArray());
                    }

                    currentLazy = currentLazy.Sort(sortCols.ToArray(), sortDescs.ToArray());
                }

                // Final Select strips __sort_* and __subq_* helper columns
                currentLazy = currentLazy.Select(projections.ToArray());
            }

            // 6c. SELECT DISTINCT
            if (select.IsDistinct)
            {
                var preDistinctDf = await currentLazy.Collect().ConfigureAwait(false);
                var seen = new HashSet<CorrelationKey>();
                currentLazy = FilterNewDistinctRows(preDistinctDf, seen).Lazy();
            }

            // 7. Process TOP / LIMIT / OFFSET / FETCH
            return ApplyOffsetAndLimit(currentLazy, select);
        }

        private static SqlExpression ExpandAliasesInExpression(SqlExpression expr, Dictionary<string, SqlExpression> aliasSqlExprMap) => expr switch
        {
            SqlColumnRef cr when cr.Prefix == null && aliasSqlExprMap.TryGetValue(cr.ColumnName, out var mapped) => mapped,
            SqlBinaryExpression b => new SqlBinaryExpression(ExpandAliasesInExpression(b.Left, aliasSqlExprMap), b.Operator, ExpandAliasesInExpression(b.Right, aliasSqlExprMap)),
            SqlUnaryExpression u => new SqlUnaryExpression(u.Operator, ExpandAliasesInExpression(u.Operand, aliasSqlExprMap)),
            SqlFunctionCall fn => new SqlFunctionCall(fn.FunctionName, fn.Arguments.Select(a => ExpandAliasesInExpression(a, aliasSqlExprMap)).ToList()),
            SqlCastExpression cast => new SqlCastExpression(ExpandAliasesInExpression(cast.Expression, aliasSqlExprMap), cast.TargetType, cast.TryCast),
            SqlLikeExpression lk => new SqlLikeExpression(ExpandAliasesInExpression(lk.Expression, aliasSqlExprMap), ExpandAliasesInExpression(lk.Pattern, aliasSqlExprMap), lk.EscapeChar, lk.Negated),
            SqlBetweenExpression btw => new SqlBetweenExpression(ExpandAliasesInExpression(btw.Expression, aliasSqlExprMap), ExpandAliasesInExpression(btw.Low, aliasSqlExprMap), ExpandAliasesInExpression(btw.High, aliasSqlExprMap), btw.Negated),
            SqlInListExpression il => new SqlInListExpression(ExpandAliasesInExpression(il.Left, aliasSqlExprMap), il.List.Select(e => ExpandAliasesInExpression(e, aliasSqlExprMap)).ToList()),
            SqlCaseExpression c => new SqlCaseExpression(
                c.InputExpression != null ? ExpandAliasesInExpression(c.InputExpression, aliasSqlExprMap) : null,
                c.WhenClauses.Select(w => new SqlCaseWhen(ExpandAliasesInExpression(w.Condition, aliasSqlExprMap), ExpandAliasesInExpression(w.Result, aliasSqlExprMap))).ToList(),
                c.ElseExpression != null ? ExpandAliasesInExpression(c.ElseExpression, aliasSqlExprMap) : null),
            _ => expr
        };

        private static string GetTableRefLogicalName(SqlTableRef tableRef, TableMetadata resolvedMeta)
        {
            return tableRef switch
            {
                SqlTableSource ts => ts.TableName,
                SqlDerivedTableSource ds => ds.Alias ?? resolvedMeta.TableName,
                SqlFileTableSource fs => fs.Alias ?? resolvedMeta.TableName,
                _ => resolvedMeta.TableName
            };
        }

        private static string? GetTableRefAlias(SqlTableRef tableRef)
        {
            return tableRef switch
            {
                SqlTableSource ts => ts.Alias,
                SqlDerivedTableSource ds => ds.Alias,
                SqlFileTableSource fs => fs.Alias,
                _ => null
            };
        }

        private SqlExpression RewriteAggregatesToTempCols(
            SqlExpression expr,
            Dictionary<string, string> keyToTempAlias,
            List<ActiveTableInfo> activeTables)
        {
            return expr switch
            {
                SqlFunctionCall call when IsAggregateFunction(call) =>
                    new SqlColumnRef(keyToTempAlias[GetAggregateCanonicalKey(call, activeTables)]),
                SqlFunctionCall call =>
                    new SqlFunctionCall(call.FunctionName, call.Arguments.Select(a => RewriteAggregatesToTempCols(a, keyToTempAlias, activeTables)).ToList()),
                SqlBinaryExpression b =>
                    new SqlBinaryExpression(RewriteAggregatesToTempCols(b.Left, keyToTempAlias, activeTables), b.Operator, RewriteAggregatesToTempCols(b.Right, keyToTempAlias, activeTables)),
                SqlUnaryExpression u =>
                    new SqlUnaryExpression(u.Operator, RewriteAggregatesToTempCols(u.Operand, keyToTempAlias, activeTables)),
                SqlCaseExpression c =>
                    new SqlCaseExpression(
                        c.InputExpression != null ? RewriteAggregatesToTempCols(c.InputExpression, keyToTempAlias, activeTables) : null,
                        c.WhenClauses.Select(w => new SqlCaseWhen(
                            RewriteAggregatesToTempCols(w.Condition, keyToTempAlias, activeTables),
                            RewriteAggregatesToTempCols(w.Result, keyToTempAlias, activeTables))).ToList(),
                        c.ElseExpression != null ? RewriteAggregatesToTempCols(c.ElseExpression, keyToTempAlias, activeTables) : null),
                SqlCastExpression cast =>
                    new SqlCastExpression(RewriteAggregatesToTempCols(cast.Expression, keyToTempAlias, activeTables), cast.TargetType, cast.TryCast),
                SqlBetweenExpression btw =>
                    new SqlBetweenExpression(
                        RewriteAggregatesToTempCols(btw.Expression, keyToTempAlias, activeTables),
                        RewriteAggregatesToTempCols(btw.Low, keyToTempAlias, activeTables),
                        RewriteAggregatesToTempCols(btw.High, keyToTempAlias, activeTables),
                        btw.Negated),
                SqlLikeExpression lk =>
                    new SqlLikeExpression(
                        RewriteAggregatesToTempCols(lk.Expression, keyToTempAlias, activeTables),
                        RewriteAggregatesToTempCols(lk.Pattern, keyToTempAlias, activeTables),
                        lk.EscapeChar,
                        lk.Negated),
                _ => expr
            };
        }

        private Task<(TableMetadata Metadata, LazyFrame Frame)> ResolveTableSourceAsync(string tableName, DataFrame? inserted, DataFrame? deleted, bool isJoinedTable)
            => ResolveTableSourceAsync(tableName, inserted, deleted, isJoinedTable, cteScope: null, options: null);

        private async Task<(TableMetadata Metadata, LazyFrame Frame)> ResolveTableSourceAsync(
            string tableName,
            DataFrame? inserted,
            DataFrame? deleted,
            bool isJoinedTable,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            if (tableName.Equals("inserted", StringComparison.OrdinalIgnoreCase))
            {
                if (inserted == null)
                {
                    throw new Exception("The virtual table 'inserted' is only available inside trigger context.");
                }
                return (CreateVirtualTableMetadata("inserted", inserted), CloneDataFrameShallow(inserted).Lazy());
            }

            if (tableName.Equals("deleted", StringComparison.OrdinalIgnoreCase))
            {
                if (deleted == null)
                {
                    throw new Exception("The virtual table 'deleted' is only available inside trigger context.");
                }
                return (CreateVirtualTableMetadata("deleted", deleted), CloneDataFrameShallow(deleted).Lazy());
            }

            if (tableName.Equals("INFORMATION_SCHEMA.TABLES", StringComparison.OrdinalIgnoreCase))
            {
                var tableNames = _catalog.ListTables().Select(t => t.TableName).ToArray();
                var s = new Utf8StringSeries("TABLE_NAME", tableNames);
                var transDf = new DataFrame(new List<ISeries> { s });
                var meta = new TableMetadata
                {
                    TableName = "INFORMATION_SCHEMA.TABLES",
                    Columns = new List<ColumnMetadata> { new ColumnMetadata { Name = "TABLE_NAME", DataType = "VARCHAR" } },
                    BackingFile = ""
                };
                return (meta, transDf.Lazy());
            }

            if (tableName.Equals("INFORMATION_SCHEMA.COLUMNS", StringComparison.OrdinalIgnoreCase))
            {
                var tableNames = new List<string>();
                var columnNames = new List<string>();
                var dataTypes = new List<string>();
                var isNullables = new List<string>();

                foreach (var t in _catalog.ListTables())
                {
                    foreach (var c in t.Columns)
                    {
                        tableNames.Add(t.TableName);
                        columnNames.Add(c.Name);
                        dataTypes.Add(c.DataType);
                        isNullables.Add(c.IsNullable ? "YES" : "NO");
                    }
                }

                var sTable = new Utf8StringSeries("TABLE_NAME", tableNames.ToArray());
                var sColumn = new Utf8StringSeries("COLUMN_NAME", columnNames.ToArray());
                var sDataType = new Utf8StringSeries("DATA_TYPE", dataTypes.ToArray());
                var sNullable = new Utf8StringSeries("IS_NULLABLE", isNullables.ToArray());

                var transDf = new DataFrame(new List<ISeries> { sTable, sColumn, sDataType, sNullable });
                var meta = new TableMetadata
                {
                    TableName = "INFORMATION_SCHEMA.COLUMNS",
                    Columns = new List<ColumnMetadata>
                    {
                        new ColumnMetadata { Name = "TABLE_NAME", DataType = "VARCHAR" },
                        new ColumnMetadata { Name = "COLUMN_NAME", DataType = "VARCHAR" },
                        new ColumnMetadata { Name = "DATA_TYPE", DataType = "VARCHAR" },
                        new ColumnMetadata { Name = "IS_NULLABLE", DataType = "VARCHAR" }
                    },
                    BackingFile = ""
                };
                return (meta, transDf.Lazy());
            }

            if (_catalog.ViewExists(tableName))
            {
                var viewMeta = _catalog.GetView(tableName)!;
                SelectStatement viewSelect;
                List<ColumnMetadata>? cachedSchema = null;

                if (_catalog.TryGetCachedView(tableName, viewMeta.DefinitionSql, out var cachedAst, out var cachedCols) && cachedAst != null)
                {
                    viewSelect = CloneSelectStatement(cachedAst);
                    cachedSchema = cachedCols;
                }
                else
                {
                    var lexer = new SqlLexer(viewMeta.DefinitionSql);
                    var tokens = lexer.Tokenize();
                    var parser = new TSqlParser(tokens);
                    var parsed = (SelectStatement)parser.Parse();
                    _catalog.CacheView(tableName, viewMeta.DefinitionSql, parsed, null);
                    viewSelect = CloneSelectStatement(parsed);
                }

                var recursiveLazy = await PlanQueryInternalAsync(viewSelect, inserted, deleted, cteScope, options).ConfigureAwait(false);
                if (cachedSchema == null || inserted != null || deleted != null)
                {
                    var schemaDf = await recursiveLazy.Limit(0).Collect().ConfigureAwait(false);
                    cachedSchema = schemaDf.Columns.Select(c => new ColumnMetadata
                    {
                        Name = c.Name,
                        DataType = GetSqlDataType(c)
                    }).ToList();

                    if (inserted == null && deleted == null)
                    {
                        _catalog.CacheView(tableName, viewMeta.DefinitionSql, viewSelect, cachedSchema);
                    }
                }

                var meta = new TableMetadata
                {
                    TableName = tableName,
                    Columns = cachedSchema,
                    BackingFile = ""
                };
                return (meta, recursiveLazy);
            }

            var physMeta = _catalog.GetTable(tableName);
            if (physMeta == null)
            {
                throw new Exception(isJoinedTable
                    ? $"Joined table '{tableName}' does not exist in catalog."
                    : $"Table '{tableName}' does not exist in catalog.");
            }

            var entry = _catalog.BufferPool.GetOrLoad(physMeta);
            DataFrame df;
            using (entry.AcquireReadLock())
            {
                df = CloneDataFrameShallow(entry.CurrentSnapshot);
            }
            return (physMeta, df.Lazy());
        }

        private static SelectStatement CloneSelectStatement(SelectStatement src)
        {
            var clone = new SelectStatement
            {
                MaxRecursion = src.MaxRecursion,
                IsDistinct = src.IsDistinct,
                Top = src.Top,
                Offset = src.Offset,
                Fetch = src.Fetch,
                From = src.From,
                Where = src.Where,
                Having = src.Having
            };
            clone.WithCtes.AddRange(src.WithCtes);
            clone.Projections.AddRange(src.Projections);
            clone.Joins.AddRange(src.Joins);
            clone.GroupBy.AddRange(src.GroupBy);
            clone.OrderBy.AddRange(src.OrderBy);
            clone.SetOperations.AddRange(src.SetOperations);
            return clone;
        }

        private static DataFrame BuildZeroRowJoinResult(
            DataFrame currentDf,
            DataFrame joinDf,
            List<ActiveTableInfo> leftTables,
            TableMetadata rightMeta,
            List<string> leftOrderedCols,
            Dictionary<string, string> rightPhysMap,
            List<string> rightPhysOrdered,
            string joinKind)
        {
            bool leftEmpty = currentDf.RowCount == 0;
            bool rightEmpty = joinDf.RowCount == 0;

            var leftColMetaMap = new Dictionary<string, ColumnMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in leftTables)
            {
                foreach (var colMeta in t.Metadata.Columns)
                {
                    if (t.PhysicalColumns.TryGetValue(colMeta.Name, out var physName) && !leftColMetaMap.ContainsKey(physName))
                    {
                        leftColMetaMap[physName] = colMeta;
                    }
                }
            }

            var rightColMetaByPhys = new Dictionary<string, ColumnMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (var colMeta in rightMeta.Columns)
            {
                if (rightPhysMap.TryGetValue(colMeta.Name, out var physName))
                {
                    rightColMetaByPhys[physName] = colMeta;
                }
            }

            bool preserveLeft = !leftEmpty && (joinKind == "LEFT" || joinKind == "FULL");
            bool preserveRight = !rightEmpty && (joinKind == "RIGHT" || joinKind == "FULL");

            var resultCols = new List<ISeries>(leftOrderedCols.Count + rightPhysOrdered.Count);

            if (preserveLeft)
            {
                int rowCount = currentDf.RowCount;
                foreach (var leftPhys in leftOrderedCols)
                {
                    ISeries? existing = FindColumnIgnoreCase(currentDf, leftPhys);
                    if (existing != null)
                    {
                        resultCols.Add(CloneSeriesWithName(existing, leftPhys));
                    }
                    else
                    {
                        leftColMetaMap.TryGetValue(leftPhys, out var meta);
                        resultCols.Add(CreateTypedNullSeries(null, meta, leftPhys, rowCount));
                    }
                }

                foreach (var rightColMeta in rightMeta.Columns)
                {
                    string rightPhys = rightPhysMap[rightColMeta.Name];
                    ISeries? sample = FindColumnIgnoreCase(joinDf, rightColMeta.Name);
                    resultCols.Add(CreateTypedNullSeries(sample, rightColMeta, rightPhys, rowCount));
                }

                return new DataFrame(resultCols);
            }

            if (preserveRight)
            {
                int rowCount = joinDf.RowCount;
                foreach (var leftPhys in leftOrderedCols)
                {
                    ISeries? sample = FindColumnIgnoreCase(currentDf, leftPhys);
                    leftColMetaMap.TryGetValue(leftPhys, out var meta);
                    resultCols.Add(CreateTypedNullSeries(sample, meta, leftPhys, rowCount));
                }

                foreach (var rightColMeta in rightMeta.Columns)
                {
                    string rightPhys = rightPhysMap[rightColMeta.Name];
                    ISeries? srcCol = FindColumnIgnoreCase(joinDf, rightColMeta.Name);
                    if (srcCol == null)
                    {
                        resultCols.Add(CreateTypedNullSeries(null, rightColMeta, rightPhys, rowCount));
                    }
                    else
                    {
                        resultCols.Add(CloneSeriesWithName(srcCol, rightPhys));
                    }
                }

                return new DataFrame(resultCols);
            }

            // INNER, CROSS, LEFT (left empty), RIGHT (right empty), FULL (both empty) -> 0-row typed DataFrame
            foreach (var leftPhys in leftOrderedCols)
            {
                ISeries? sample = FindColumnIgnoreCase(currentDf, leftPhys);
                leftColMetaMap.TryGetValue(leftPhys, out var meta);
                resultCols.Add(CreateTypedNullSeries(sample, meta, leftPhys, 0));
            }

            foreach (var rightColMeta in rightMeta.Columns)
            {
                string rightPhys = rightPhysMap[rightColMeta.Name];
                ISeries? sample = FindColumnIgnoreCase(joinDf, rightColMeta.Name);
                resultCols.Add(CreateTypedNullSeries(sample, rightColMeta, rightPhys, 0));
            }

            return new DataFrame(resultCols);
        }

        private static ISeries CreateTypedNullSeries(ISeries? sampleCol, ColumnMetadata? fallbackMeta, string targetName, int length)
        {
            if (length == 0)
            {
                if (sampleCol != null)
                {
                    if (sampleCol is Utf8StringSeries)
                    {
                        return new Utf8StringSeries(targetName, 0, 0);
                    }
                    var empty = sampleCol.CloneEmpty(0);
                    empty.Rename(targetName);
                    return empty;
                }
            }

            if (sampleCol != null)
            {
                if (sampleCol is Utf8StringSeries)
                {
                    var emptyStrings = new string[length];
                    Array.Fill(emptyStrings, string.Empty);
                    var s = new Utf8StringSeries(targetName, emptyStrings);
                    for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                    return s;
                }

                var typed = sampleCol.CloneEmpty(length);
                typed.Rename(targetName);
                for (int i = 0; i < length; i++) typed.ValidityMask.SetNull(i);
                return typed;
            }

            string dt = fallbackMeta?.DataType.ToUpperInvariant() ?? "INT";
            if (dt == "VARCHAR" || dt == "TEXT" || dt == "CHAR")
            {
                if (length == 0) return new Utf8StringSeries(targetName, 0, 0);
                var emptyStrings = new string[length];
                Array.Fill(emptyStrings, string.Empty);
                var s = new Utf8StringSeries(targetName, emptyStrings);
                for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                return s;
            }
            if (dt == "FLOAT" || dt == "DOUBLE" || dt == "REAL")
            {
                var s = new Float64Series(targetName, length);
                for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                return s;
            }
            if (dt == "BIT" || dt == "BOOLEAN")
            {
                var s = new BooleanSeries(targetName, length);
                for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                return s;
            }
            if (dt == "DATETIME" || dt == "DATE")
            {
                var s = new TimeSeries(targetName, length);
                for (int i = 0; i < length; i++) s.ValidityMask.SetNull(i);
                return s;
            }

            var intSeries = new Int32Series(targetName, length);
            for (int i = 0; i < length; i++) intSeries.ValidityMask.SetNull(i);
            return intSeries;
        }

        private static string AllocateUniquePhysicalName(string baseName, HashSet<string> usedNames)
        {
            if (usedNames.Add(baseName))
            {
                return baseName;
            }

            string candidate = $"{baseName}_right";
            if (usedNames.Add(candidate))
            {
                return candidate;
            }

            int suffix = 2;
            while (true)
            {
                candidate = $"{baseName}_right_{suffix}";
                if (usedNames.Add(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }

        private static string AllocateUniqueTempJoinKey(HashSet<string> usedNames, int joinHop)
        {
            string candidate = $"__jk_{joinHop}";
            while (usedNames.Contains(candidate))
            {
                candidate += "_";
            }
            return candidate;
        }

        private static DataFrame RenameColumnsNonMutating(DataFrame df, Dictionary<string, string> targetNames)
        {
            var newCols = new List<ISeries>(df.Columns.Count);
            foreach (var col in df.Columns)
            {
                if (targetNames.TryGetValue(col.Name, out string? targetName) &&
                    !col.Name.Equals(targetName, StringComparison.Ordinal))
                {
                    newCols.Add(CloneSeriesWithName(col, targetName));
                }
                else
                {
                    newCols.Add(col);
                }
            }
            return new DataFrame(newCols);
        }

        private static DataFrame AddCopiedKeyColumn(DataFrame df, string sourceKeyName, string targetKeyName)
        {
            ISeries? keyCol = FindColumnIgnoreCase(df, sourceKeyName);
            if (keyCol == null)
            {
                throw new Exception($"Join key column '{sourceKeyName}' not found in left frame.");
            }

            var newCols = new List<ISeries>(df.Columns.Count + 1);
            newCols.AddRange(df.Columns);
            newCols.Add(CloneSeriesWithName(keyCol, targetKeyName));
            return new DataFrame(newCols);
        }

        private static DataFrame PrepareJoinedRightFrame(
            DataFrame df,
            Dictionary<string, string> targetNames,
            string rightKeyOrig,
            string joinKeyName)
        {
            ISeries? rightKeyCol = FindColumnIgnoreCase(df, rightKeyOrig);
            if (rightKeyCol == null)
            {
                throw new Exception($"Join key column '{rightKeyOrig}' not found in right frame.");
            }

            var newCols = new List<ISeries>(df.Columns.Count + 1);
            foreach (var col in df.Columns)
            {
                if (targetNames.TryGetValue(col.Name, out string? targetName) &&
                    !col.Name.Equals(targetName, StringComparison.Ordinal))
                {
                    newCols.Add(CloneSeriesWithName(col, targetName));
                }
                else
                {
                    newCols.Add(col);
                }
            }

            newCols.Add(CloneSeriesWithName(rightKeyCol, joinKeyName));
            return new DataFrame(newCols);
        }

        private static ISeries? FindColumnIgnoreCase(DataFrame df, string colName)
        {
            foreach (var col in df.Columns)
            {
                if (col.Name.Equals(colName, StringComparison.Ordinal))
                {
                    return col;
                }
            }
            foreach (var col in df.Columns)
            {
                if (col.Name.Equals(colName, StringComparison.OrdinalIgnoreCase))
                {
                    return col;
                }
            }
            return null;
        }

        internal static DataFrame CloneDataFrameShallow(DataFrame source)
        {
            var clonedCols = new List<ISeries>(source.Columns.Count);
            foreach (var col in source.Columns)
            {
                clonedCols.Add(CloneSeriesWithName(col, col.Name));
            }
            return new DataFrame(clonedCols);
        }

        internal static ISeries CloneSeriesWithName(ISeries source, string newName)
        {
            int len = source.Length;
            if (len == 0)
            {
                if (source is Utf8StringSeries)
                {
                    return new Utf8StringSeries(newName, 0, 0);
                }
                var empty = source.CloneEmpty(0);
                empty.Rename(newName);
                return empty;
            }

            if (source is Int32Series i32)
            {
                var dst = new Int32Series(newName, len);
                i32.Memory.Span.Slice(0, len).CopyTo(dst.Memory.Span);
                if (i32.ValidityMask.HasNulls) i32.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }
            if (source is Int64Series i64)
            {
                var dst = new Int64Series(newName, len);
                i64.Memory.Span.Slice(0, len).CopyTo(dst.Memory.Span);
                if (i64.ValidityMask.HasNulls) i64.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }
            if (source is Float64Series f64)
            {
                var dst = new Float64Series(newName, len);
                f64.Memory.Span.Slice(0, len).CopyTo(dst.Memory.Span);
                if (f64.ValidityMask.HasNulls) f64.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }
            if (source is BooleanSeries bs)
            {
                var dst = new BooleanSeries(newName, len);
                bs.Memory.Span.Slice(0, len).CopyTo(dst.Memory.Span);
                if (bs.ValidityMask.HasNulls) bs.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }
            if (source is TimeSeries ts)
            {
                var dst = new TimeSeries(newName, len);
                ts.Memory.Span.Slice(0, len).CopyTo(dst.Memory.Span);
                if (ts.ValidityMask.HasNulls) ts.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }
            if (source is Utf8ViewSeries uv)
            {
                var cloned = (Utf8ViewSeries)uv.Clone();
                if (!cloned.Name.Equals(newName, StringComparison.Ordinal))
                    cloned.Rename(newName);
                return cloned;
            }
            if (source is Utf8StringSeries u8)
            {
                int startOffset = u8.Offsets.Span[0];
                int endOffset = u8.Offsets.Span[len];
                int byteLen = endOffset - startOffset;
                var dst = new Utf8StringSeries(newName, len, byteLen);
                if (byteLen > 0)
                {
                    u8.DataBytes.Span.Slice(startOffset, byteLen).CopyTo(dst.DataBytes.Span);
                }
                if (startOffset == 0)
                {
                    u8.Offsets.Span.Slice(0, len + 1).CopyTo(dst.Offsets.Span);
                }
                else
                {
                    var srcOffsets = u8.Offsets.Span;
                    var dstOffsets = dst.Offsets.Span;
                    for (int i = 0; i <= len; i++)
                    {
                        dstOffsets[i] = srcOffsets[i] - startOffset;
                    }
                }
                if (u8.ValidityMask.HasNulls) u8.ValidityMask.CopyTo(dst.ValidityMask, 0);
                return dst;
            }

            var indices = new int[len];
            for (int i = 0; i < len; i++) indices[i] = i;
            var fallback = source.CloneEmpty(len);
            fallback.Rename(newName);
            source.Take(fallback, indices);
            return fallback;
        }
    }
}
