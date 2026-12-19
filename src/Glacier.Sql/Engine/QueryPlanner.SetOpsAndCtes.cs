using System;
using System.Collections.Generic;
using System.IO;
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
        private async Task<CteScope> EvaluateCtesAsync(
            SelectStatement select,
            CteScope? parentScope,
            DataFrame? inserted,
            DataFrame? deleted,
            PlanExecutionOptions? options)
        {
            var scope = new CteScope(parentScope);
            const int DefaultMaxRecursion = 100;
            const int HardMaxRecursionCap = 1000;
            int hostLimit = options?.MaxRecursionDepth > 0
                ? Math.Min(options.MaxRecursionDepth, HardMaxRecursionCap)
                : DefaultMaxRecursion;
            int requested = select.MaxRecursion ?? hostLimit;
            int maxRecursion = requested <= 0 ? hostLimit : Math.Min(requested, hostLimit);

            foreach (var cte in select.WithCtes)
            {
                DataFrame cteDf;
                if (cte.IsRecursive)
                {
                    cteDf = await EvaluateRecursiveCteAsync(cte, scope, maxRecursion, inserted, deleted, options).ConfigureAwait(false);
                }
                else
                {
                    var cteLazy = await PlanQueryInternalAsync(CloneSelectStatement(cte.Query), inserted, deleted, scope, options).ConfigureAwait(false);
                    cteDf = await cteLazy.Collect().ConfigureAwait(false);
                    if (cte.ColumnNames != null)
                    {
                        cteDf = RenameDataFrameColumnsForCte(cteDf, cte.ColumnNames, cte.Name);
                    }
                }

                var meta = CreateVirtualTableMetadata(cte.Name, cteDf);
                scope.Set(cte.Name, new CteBoundEntry(cte.Name, meta, cteDf));
            }

            return scope;
        }

        private async Task<DataFrame> EvaluateRecursiveCteAsync(
            CteDefinition cte,
            CteScope scope,
            int maxRecursion,
            DataFrame? inserted,
            DataFrame? deleted,
            PlanExecutionOptions? options)
        {
            if (cte.Query.SetOperations.Count == 0)
            {
                // Degenerate RECURSIVE keyword on non-recursive CTE
                var nonRecLazy = await PlanQueryInternalAsync(CloneSelectStatement(cte.Query), inserted, deleted, scope, options).ConfigureAwait(false);
                var nonRecDf = await nonRecLazy.Collect().ConfigureAwait(false);
                return cte.ColumnNames != null ? RenameDataFrameColumnsForCte(nonRecDf, cte.ColumnNames, cte.Name) : nonRecDf;
            }

            // Anchor = left branch (all leading non-self-referencing branches or the first branch)
            var anchorSelect = CloneSelectWithoutSetOps(cte.Query);
            var anchorLazy = await PlanQueryInternalAsync(anchorSelect, inserted, deleted, scope, options).ConfigureAwait(false);
            var anchorDf = await anchorLazy.Collect().ConfigureAwait(false);
            if (cte.ColumnNames != null)
            {
                anchorDf = RenameDataFrameColumnsForCte(anchorDf, cte.ColumnNames, cte.Name);
            }

            bool isUnionDistinct = cte.Query.SetOperations.All(op => op.Kind == SetOperationKind.Union);
            HashSet<CorrelationKey>? seenKeys = null;
            if (isUnionDistinct)
            {
                seenKeys = new HashSet<CorrelationKey>();
                anchorDf = FilterNewDistinctRows(anchorDf, seenKeys);
            }

            var accumulated = anchorDf;
            var working = anchorDf;
            int iteration = 0;

            while (working.RowCount > 0)
            {
                iteration++;
                if (maxRecursion > 0 && iteration > maxRecursion)
                {
                    throw new InvalidOperationException(
                        $"Recursive CTE '{cte.Name}' exceeded maximum recursion depth of {maxRecursion}. Specify OPTION (MAXRECURSION n) to adjust.");
                }

                var iterScope = new CteScope(scope);
                var workingMeta = CreateVirtualTableMetadata(cte.Name, working);
                iterScope.Set(cte.Name, new CteBoundEntry(cte.Name, workingMeta, working));

                DataFrame? nextStepCombined = null;
                foreach (var op in cte.Query.SetOperations)
                {
                    var stepLazy = await PlanQueryInternalAsync(CloneSelectStatement(op.Right), inserted, deleted, iterScope, options).ConfigureAwait(false);
                    var stepDf = await stepLazy.Collect().ConfigureAwait(false);
                    if (stepDf.Columns.Count != accumulated.Columns.Count)
                    {
                        throw new Exception($"Recursive CTE '{cte.Name}' anchor ({accumulated.Columns.Count}) and recursive member ({stepDf.Columns.Count}) must have the same number of columns.");
                    }

                    stepDf = AlignBranchColumnsToSchema(stepDf, accumulated);
                    if (op.Kind == SetOperationKind.Union || isUnionDistinct)
                    {
                        seenKeys ??= SeedSeenKeys(accumulated);
                        stepDf = FilterNewDistinctRows(stepDf, seenKeys);
                    }

                    if (nextStepCombined == null)
                    {
                        nextStepCombined = stepDf;
                    }
                    else
                    {
                        nextStepCombined = ConcatAlignedDataFrames(nextStepCombined, stepDf);
                    }
                }

                if (nextStepCombined == null || nextStepCombined.RowCount == 0)
                {
                    break;
                }

                accumulated = ConcatAlignedDataFrames(accumulated, nextStepCombined);
                working = nextStepCombined;
            }

            return accumulated;
        }

        private async Task<LazyFrame> ExecuteSetOperationsAsync(
            SelectStatement select,
            DataFrame? inserted,
            DataFrame? deleted,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            var leftBranch = CloneSelectWithoutSetOps(select);
            var leftLazy = await PlanQueryCoreAsync(leftBranch, inserted, deleted, cteScope, options).ConfigureAwait(false);
            var currentDf = await leftLazy.Collect().ConfigureAwait(false);

            foreach (var op in select.SetOperations)
            {
                var rightLazy = await PlanQueryInternalAsync(CloneSelectStatement(op.Right), inserted, deleted, cteScope, options).ConfigureAwait(false);
                var rightDf = await rightLazy.Collect().ConfigureAwait(false);

                if (currentDf.Columns.Count != rightDf.Columns.Count)
                {
                    throw new Exception($"All queries combined using {op.Kind} must have an equal number of expressions in their target lists ({currentDf.Columns.Count} vs {rightDf.Columns.Count}).");
                }

                (currentDf, rightDf) = HarmonizeSetOperationSchemas(currentDf, rightDf);

                switch (op.Kind)
                {
                    case SetOperationKind.UnionAll:
                        currentDf = ConcatAlignedDataFrames(currentDf, rightDf);
                        break;

                    case SetOperationKind.Union:
                    {
                        var combined = ConcatAlignedDataFrames(currentDf, rightDf);
                        var seen = new HashSet<CorrelationKey>();
                        currentDf = FilterNewDistinctRows(combined, seen);
                        break;
                    }

                    case SetOperationKind.Intersect:
                    {
                        var rightSet = SeedSeenKeys(rightDf);
                        var emitted = new HashSet<CorrelationKey>();
                        var keepIndices = new List<int>();
                        for (int r = 0; r < currentDf.RowCount; r++)
                        {
                            var key = BuildRowKey(currentDf, r);
                            if (rightSet.Contains(key) && emitted.Add(key))
                            {
                                keepIndices.Add(r);
                            }
                        }
                        currentDf = TableStorage.TakeRows(currentDf, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(keepIndices));
                        break;
                    }

                    case SetOperationKind.Except:
                    {
                        var rightSet = SeedSeenKeys(rightDf);
                        var emitted = new HashSet<CorrelationKey>();
                        var keepIndices = new List<int>();
                        for (int r = 0; r < currentDf.RowCount; r++)
                        {
                            var key = BuildRowKey(currentDf, r);
                            if (!rightSet.Contains(key) && emitted.Add(key))
                            {
                                keepIndices.Add(r);
                            }
                        }
                        currentDf = TableStorage.TakeRows(currentDf, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(keepIndices));
                        break;
                    }
                }
            }

            LazyFrame combinedLazy = currentDf.Lazy();

            if (select.IsDistinct)
            {
                var seen = new HashSet<CorrelationKey>();
                combinedLazy = FilterNewDistinctRows(currentDf, seen).Lazy();
            }

            if (select.OrderBy.Count > 0)
            {
                var meta = CreateVirtualTableMetadata("__setop", currentDf);
                var active = new List<ActiveTableInfo> { CreateIdentityActiveTable("__setop", null, meta) };
                combinedLazy = await ApplyOrderByAsync(combinedLazy, select.OrderBy, active, null, null, inserted, deleted, null, cteScope, options).ConfigureAwait(false);
            }

            combinedLazy = ApplyOffsetAndLimit(combinedLazy, select);
            return combinedLazy;
        }

        private static SelectStatement CloneSelectWithoutSetOps(SelectStatement src)
        {
            var clone = new SelectStatement
            {
                MaxRecursion = src.MaxRecursion,
                IsDistinct = src.IsDistinct,
                From = src.From,
                Where = src.Where,
                Having = src.Having
            };
            clone.Projections.AddRange(src.Projections);
            clone.Joins.AddRange(src.Joins);
            clone.GroupBy.AddRange(src.GroupBy);
            if (src.SetOperations.Count == 0)
            {
                clone.Top = src.Top;
                clone.Offset = src.Offset;
                clone.Fetch = src.Fetch;
                clone.OrderBy.AddRange(src.OrderBy);
            }
            return clone;
        }

        private static DataFrame RenameDataFrameColumnsForCte(DataFrame df, List<string> targetNames, string cteName)
        {
            if (df.Columns.Count != targetNames.Count)
            {
                throw new Exception($"CTE '{cteName}' has {df.Columns.Count} columns in query, but {targetNames.Count} column names were specified.");
            }
            var renamed = new List<ISeries>(df.Columns.Count);
            for (int i = 0; i < df.Columns.Count; i++)
            {
                renamed.Add(CloneSeriesWithName(df.Columns[i], targetNames[i]));
            }
            return new DataFrame(renamed);
        }

        private static DataFrame AlignBranchColumnsToSchema(DataFrame branch, DataFrame schemaTemplate)
        {
            var aligned = new List<ISeries>(schemaTemplate.Columns.Count);
            for (int i = 0; i < schemaTemplate.Columns.Count; i++)
            {
                var target = schemaTemplate.Columns[i];
                var src = branch.Columns[i];
                string targetType = GetSqlTypeFromSeries(target);
                aligned.Add(WidenSeriesToSqlType(src, targetType, target.Name));
            }
            return new DataFrame(aligned);
        }

        private static (DataFrame Left, DataFrame Right) HarmonizeSetOperationSchemas(DataFrame left, DataFrame right)
        {
            int colCount = left.Columns.Count;
            var newLeft = new List<ISeries>(colCount);
            var newRight = new List<ISeries>(colCount);
            for (int i = 0; i < colCount; i++)
            {
                string colName = left.Columns[i].Name;
                string unified = InferUnifiedSqlType(new[] { left.Columns[i], right.Columns[i] });
                newLeft.Add(WidenSeriesToSqlType(left.Columns[i], unified, colName));
                newRight.Add(WidenSeriesToSqlType(right.Columns[i], unified, colName));
            }
            return (new DataFrame(newLeft), new DataFrame(newRight));
        }

        private static DataFrame ConcatAlignedDataFrames(DataFrame left, DataFrame right)
        {
            if (left.RowCount == 0 && right.RowCount == 0)
            {
                return left;
            }
            if (left.RowCount == 0)
            {
                var renamedRight = new List<ISeries>(left.Columns.Count);
                for (int i = 0; i < left.Columns.Count; i++)
                {
                    renamedRight.Add(CloneSeriesWithName(right.Columns[i], left.Columns[i].Name));
                }
                return new DataFrame(renamedRight);
            }
            if (right.RowCount == 0)
            {
                return left;
            }
            return DataFrame.Concat(new[] { left, right });
        }

        private static CorrelationKey BuildRowKey(DataFrame df, int row)
        {
            var vals = new object?[df.Columns.Count];
            for (int c = 0; c < df.Columns.Count; c++)
            {
                var col = df.Columns[c];
                vals[c] = col.ValidityMask.IsValid(row) ? col.Get(row) : null;
            }
            return new CorrelationKey(vals);
        }

        private static HashSet<CorrelationKey> SeedSeenKeys(DataFrame df)
        {
            var seen = new HashSet<CorrelationKey>();
            for (int r = 0; r < df.RowCount; r++)
            {
                seen.Add(BuildRowKey(df, r));
            }
            return seen;
        }

        private static DataFrame FilterNewDistinctRows(DataFrame df, HashSet<CorrelationKey> seen)
        {
            var keepIndices = new List<int>(df.RowCount);
            for (int r = 0; r < df.RowCount; r++)
            {
                if (seen.Add(BuildRowKey(df, r)))
                {
                    keepIndices.Add(r);
                }
            }
            if (keepIndices.Count == df.RowCount)
            {
                return df;
            }
            return TableStorage.TakeRows(df, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(keepIndices));
        }

        private static LazyFrame ApplyOffsetAndLimit(LazyFrame lazy, SelectStatement select)
        {
            int? offset = select.Offset;
            int? limit = select.Fetch ?? select.Top;

            if (select.Fetch.HasValue && select.Top.HasValue)
            {
                limit = Math.Min(select.Fetch.Value, select.Top.Value);
            }

            if (offset.HasValue && offset.Value > 0)
            {
                if (limit.HasValue)
                {
                    return lazy.Slice(offset.Value, limit.Value);
                }
                return lazy.Map(df => df.Slice(offset.Value, Math.Max(0, df.RowCount - offset.Value)));
            }

            if (limit.HasValue)
            {
                return lazy.Limit(limit.Value);
            }

            return lazy;
        }

        private static string ValidateAndResolveExternalFilePath(SqlFileTableSource fileSource, PlanExecutionOptions? options)
        {
            if (options != null && !options.AllowExternalFileQueries)
            {
                throw new UnauthorizedAccessException($"External file query '{fileSource.FilePath}' is disabled in this ExecutionContext.");
            }

            string rawPath = fileSource.FilePath;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                throw new ArgumentException("File path in FROM/JOIN cannot be empty.");
            }

            string? baseFull = null;
            string fullPath;
            if (options != null && !string.IsNullOrWhiteSpace(options.ExternalFileBaseDirectory))
            {
                baseFull = Path.GetFullPath(options.ExternalFileBaseDirectory);
                fullPath = Path.IsPathRooted(rawPath)
                    ? Path.GetFullPath(rawPath)
                    : Path.GetFullPath(rawPath, baseFull);
            }
            else
            {
                fullPath = Path.GetFullPath(rawPath);
            }

            if (baseFull != null)
            {
                EnsureContainedWithoutSymlinkEscape(fullPath, baseFull, fileSource.FilePath);
            }

            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"SQL direct file source not found: '{fileSource.FilePath}'.", fullPath);
            }

            return fullPath;
        }

        private static void EnsureContainedWithoutSymlinkEscape(string fullPath, string baseFull, string rawPath)
        {
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            string normalizedBase = Path.TrimEndingDirectorySeparator(baseFull);
            string basePrefix = normalizedBase + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(basePrefix, cmp) && !string.Equals(fullPath, normalizedBase, cmp))
            {
                throw new UnauthorizedAccessException($"Access denied to external file '{rawPath}' outside allowed base directory.");
            }

            // Root-down symlink/reparse check skipping drive roots (e.g. C:\) where ResolveLinkTarget throws.
            string relative = Path.GetRelativePath(normalizedBase, fullPath);
            string current = normalizedBase;
            foreach (string segment in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                if (string.Equals(current, Path.GetPathRoot(current), cmp))
                {
                    continue;
                }
                if (Directory.Exists(current))
                {
                    var target = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                    if (target != null)
                    {
                        string resolvedDir = Path.GetFullPath(target.FullName);
                        if (!resolvedDir.StartsWith(basePrefix, cmp) && !string.Equals(resolvedDir, normalizedBase, cmp))
                        {
                            throw new UnauthorizedAccessException($"Access denied: symlink '{rawPath}' resolves outside allowed base directory.");
                        }
                    }
                }
                else if (File.Exists(current))
                {
                    var target = File.ResolveLinkTarget(current, returnFinalTarget: true);
                    if (target != null)
                    {
                        string resolvedFile = Path.GetFullPath(target.FullName);
                        if (!resolvedFile.StartsWith(basePrefix, cmp) && !string.Equals(resolvedFile, normalizedBase, cmp))
                        {
                            throw new UnauthorizedAccessException($"Access denied: symlink '{rawPath}' resolves outside allowed base directory.");
                        }
                    }
                }
            }
        }

        private async Task<(TableMetadata Metadata, LazyFrame Frame)> ResolveTableRefAsync(
            SqlTableRef tableRef,
            DataFrame? inserted,
            DataFrame? deleted,
            bool isJoinedTable,
            CteScope? cteScope,
            PlanExecutionOptions? options,
            HashSet<string>? neededColumns)
        {
            switch (tableRef)
            {
                case SqlTableSource ts:
                {
                    if (cteScope != null && cteScope.TryGet(ts.TableName, out var cteEntry) && cteEntry != null)
                    {
                        return (cteEntry.Metadata, CloneDataFrameShallow(cteEntry.MaterializedFrame).Lazy());
                    }
                    return await ResolveTableSourceAsync(ts.TableName, inserted, deleted, isJoinedTable, cteScope, options).ConfigureAwait(false);
                }

                case SqlDerivedTableSource derived:
                {
                    var subLazy = await PlanQueryInternalAsync(CloneSelectStatement(derived.Subquery), inserted, deleted, cteScope, options).ConfigureAwait(false);
                    var subDf = await subLazy.Collect().ConfigureAwait(false);
                    string name = derived.Alias ?? "__derived";
                    var meta = CreateVirtualTableMetadata(name, subDf);
                    return (meta, subDf.Lazy());
                }

                case SqlFileTableSource fileSource:
                {
                    string fullPath = ValidateAndResolveExternalFilePath(fileSource, options);
                    string fmt = fileSource.Format.ToUpperInvariant();
                    string logicalName = fileSource.Alias ?? Path.GetFileNameWithoutExtension(fullPath);

                    if (fmt == "PARQUET")
                    {
                        var headers = Glacier.Polaris.IO.ParquetReader.PeekHeaders(fullPath);
                        var meta = new TableMetadata
                        {
                            TableName = logicalName,
                            BackingFile = fullPath,
                            Columns = headers.Select(h => new ColumnMetadata { Name = h, DataType = "UNKNOWN" }).ToList()
                        };
                        LazyFrame lazy = LazyFrame.ScanParquet(fullPath);
                        if (neededColumns != null && neededColumns.Count > 0)
                        {
                            var cols = headers.Where(neededColumns.Contains).Select(Expr.Col).ToArray();
                            if (cols.Length > 0) lazy = lazy.Select(cols);
                        }
                        return (meta, lazy);
                    }

                    if (fmt == "CSV")
                    {
                        var headers = Glacier.Polaris.IO.CsvReader.PeekHeaders(fullPath);
                        var meta = new TableMetadata
                        {
                            TableName = logicalName,
                            BackingFile = fullPath,
                            Columns = headers.Select(h => new ColumnMetadata { Name = h, DataType = "UNKNOWN" }).ToList()
                        };
                        LazyFrame lazy = LazyFrame.ScanCsv(fullPath);
                        if (neededColumns != null && neededColumns.Count > 0)
                        {
                            var cols = headers.Where(neededColumns.Contains).Select(Expr.Col).ToArray();
                            if (cols.Length > 0) lazy = lazy.Select(cols);
                        }
                        return (meta, lazy);
                    }

                    if (fmt == "IPC")
                    {
                        var df = TableStorage.ReadFromFile(fullPath);
                        var meta = CreateVirtualTableMetadata(logicalName, df);
                        return (meta, df.Lazy());
                    }

                    throw new NotSupportedException($"Unsupported direct file format '{fileSource.Format}'.");
                }

                default:
                    throw new NotSupportedException($"Unsupported table reference type '{tableRef.GetType().Name}'.");
            }
        }

        private async Task<LazyFrame> ApplyOrderByAsync(
            LazyFrame currentLazy,
            List<SqlOrderBy> orderBy,
            List<ActiveTableInfo>? activeTables,
            Dictionary<string, Expr>? aliasExprMap,
            Dictionary<string, string>? aliasDirectColMap,
            DataFrame? inserted,
            DataFrame? deleted,
            Dictionary<object, object?>? materializedSubqueries,
            CteScope? cteScope,
            PlanExecutionOptions? options)
        {
            if (orderBy.Count == 0) return currentLazy;

            var sortCols = new List<string>(orderBy.Count);
            var sortDescs = new List<bool>(orderBy.Count);
            var extraSortCols = new List<Expr>();

            for (int i = 0; i < orderBy.Count; i++)
            {
                var order = orderBy[i];
                sortDescs.Add(order.Descending);

                if (order.Expression is SqlColumnRef col)
                {
                    if (col.Prefix == null && aliasDirectColMap != null && aliasDirectColMap.TryGetValue(col.ColumnName, out var directCol))
                    {
                        sortCols.Add(directCol);
                    }
                    else if (col.Prefix == null && aliasExprMap != null && aliasExprMap.TryGetValue(col.ColumnName, out var aliasedExpr))
                    {
                        string helperSort = $"__sort_{i}";
                        extraSortCols.Add(aliasedExpr.Alias(helperSort));
                        sortCols.Add(helperSort);
                    }
                    else if (activeTables != null)
                    {
                        sortCols.Add(ResolveColumnName(col, activeTables));
                    }
                    else
                    {
                        sortCols.Add(col.ColumnName);
                    }
                }
                else
                {
                    if (RequiresColumnarEval(order.Expression, activeTables))
                    {
                        var df = await currentLazy.Collect().ConfigureAwait(false);
                        string helperSort = $"__sort_{i}";
                        var sortSeries = EvaluateSqlExpressionOnDataFrame(df, order.Expression, helperSort, activeTables, inserted, deleted, materializedSubqueries, cteScope, options);
                        var cols = new List<ISeries>(df.Columns.Count + 1);
                        cols.AddRange(df.Columns);
                        cols.Add(sortSeries);
                        currentLazy = new DataFrame(cols).Lazy();
                        sortCols.Add(helperSort);
                    }
                    else
                    {
                        var compiledSortExpr = aliasExprMap != null && activeTables != null
                            ? CompileNonAggregateWithAliases(order.Expression, activeTables, aliasExprMap, inserted, deleted, materializedSubqueries)
                            : CompileExpression(order.Expression, activeTables, false, inserted, deleted, materializedSubqueries);
                        string helperSort = $"__sort_{i}";
                        extraSortCols.Add(compiledSortExpr.Alias(helperSort));
                        sortCols.Add(helperSort);
                    }
                }
            }

            if (extraSortCols.Count > 0)
            {
                currentLazy = currentLazy.WithColumns(extraSortCols.ToArray());
            }

            return currentLazy.Sort(sortCols.ToArray(), sortDescs.ToArray());
        }
    }
}
