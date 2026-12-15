using System;
using System.Collections.Generic;
using System.Linq;
using Glacier.Polaris;
using Glacier.Sql.Catalog;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    internal sealed class PlanExecutionOptions
    {
        public int MaxRecursionDepth { get; init; } = 100;
        public bool AllowExternalFileQueries { get; init; } = true;
        public string? ExternalFileBaseDirectory { get; init; }
    }

    internal sealed class CteBoundEntry
    {
        public string Name { get; }
        public TableMetadata Metadata { get; }
        public DataFrame MaterializedFrame { get; }

        public CteBoundEntry(string name, TableMetadata metadata, DataFrame materializedFrame)
        {
            Name = name;
            Metadata = metadata;
            MaterializedFrame = materializedFrame;
        }
    }

    internal sealed class CteScope
    {
        private readonly Dictionary<string, CteBoundEntry> _entries;

        public CteScope(CteScope? parent = null)
        {
            _entries = parent != null
                ? new Dictionary<string, CteBoundEntry>(parent._entries, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CteBoundEntry>(StringComparer.OrdinalIgnoreCase);
        }

        public void Set(string name, CteBoundEntry entry) => _entries[name] = entry;

        public bool TryGet(string name, out CteBoundEntry? entry) => _entries.TryGetValue(name, out entry);

        public bool Contains(string name) => _entries.ContainsKey(name);
    }

    public sealed class QueryOptimizationSummary
    {
        public IReadOnlyList<string> ReorderedSourceSequence { get; }
        public IReadOnlyDictionary<int, int> PushedPredicateCountsByLeaf { get; }
        public bool WasJoinReordered { get; }

        internal QueryOptimizationSummary(
            IReadOnlyList<string> reorderedSourceSequence,
            IReadOnlyDictionary<int, int> pushedPredicateCountsByLeaf,
            bool wasJoinReordered)
        {
            ReorderedSourceSequence = reorderedSourceSequence;
            PushedPredicateCountsByLeaf = pushedPredicateCountsByLeaf;
            WasJoinReordered = wasJoinReordered;
        }
    }

    public partial class QueryPlanner
    {
        internal sealed class OptimizedJoinStep
        {
            public int RightLeafIndex { get; init; }
            public SqlJoin JoinAst { get; init; } = null!;
            public int? EdgeLeftLeafIndex { get; init; }
            public string? LeftColOrig { get; init; }
            public string? RightColOrig { get; init; }
        }

        private static bool ContainsSubqueryNode(SqlExpression? expr)
        {
            if (expr == null) return false;
            return expr switch
            {
                SqlSubqueryExpression => true,
                SqlExistsExpression => true,
                SqlInSubqueryExpression => true,
                SqlBinaryExpression b => ContainsSubqueryNode(b.Left) || ContainsSubqueryNode(b.Right),
                SqlUnaryExpression u => ContainsSubqueryNode(u.Operand),
                SqlFunctionCall fn => fn.Arguments.Any(ContainsSubqueryNode),
                SqlCaseExpression c => (c.InputExpression != null && ContainsSubqueryNode(c.InputExpression)) ||
                                       c.WhenClauses.Any(w => ContainsSubqueryNode(w.Condition) || ContainsSubqueryNode(w.Result)) ||
                                       (c.ElseExpression != null && ContainsSubqueryNode(c.ElseExpression)),
                SqlCastExpression cast => ContainsSubqueryNode(cast.Expression),
                SqlBetweenExpression btw => ContainsSubqueryNode(btw.Expression) || ContainsSubqueryNode(btw.Low) || ContainsSubqueryNode(btw.High),
                SqlLikeExpression lk => ContainsSubqueryNode(lk.Expression) || ContainsSubqueryNode(lk.Pattern),
                SqlInListExpression il => ContainsSubqueryNode(il.Left) || il.List.Any(ContainsSubqueryNode),
                _ => false
            };
        }

        private static bool TryGetSingleLeafIndex(
            SqlExpression expr,
            IReadOnlyList<ActiveTableInfo> leaves,
            out int leafIndex)
        {
            var referencedLeaves = new HashSet<int>();
            bool ok = CollectReferencedLeafIndices(expr, leaves, referencedLeaves);
            if (ok && referencedLeaves.Count == 1)
            {
                leafIndex = referencedLeaves.First();
                return true;
            }
            leafIndex = -1;
            return false;
        }

        private static bool CollectReferencedLeafIndices(
            SqlExpression? expr,
            IReadOnlyList<ActiveTableInfo> leaves,
            HashSet<int> referencedLeaves)
        {
            if (expr == null) return true;
            switch (expr)
            {
                case SqlColumnRef col:
                {
                    if (col.Prefix != null)
                    {
                        for (int i = 0; i < leaves.Count; i++)
                        {
                            var t = leaves[i];
                            if ((t.Alias ?? t.Name).Equals(col.Prefix, StringComparison.OrdinalIgnoreCase) &&
                                t.Metadata.Columns.Any(c => c.Name.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase)))
                            {
                                referencedLeaves.Add(i);
                                return true;
                            }
                        }
                        return false;
                    }

                    int matchIdx = -1;
                    int matchCount = 0;
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        if (leaves[i].Metadata.Columns.Any(c => c.Name.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase)))
                        {
                            matchIdx = i;
                            matchCount++;
                        }
                    }
                    if (matchCount == 1)
                    {
                        referencedLeaves.Add(matchIdx);
                        return true;
                    }
                    // Ambiguous unprefixed column across multiple leaves or unknown column -> do not push down
                    return false;
                }
                case SqlBinaryExpression b:
                    return CollectReferencedLeafIndices(b.Left, leaves, referencedLeaves) &&
                           CollectReferencedLeafIndices(b.Right, leaves, referencedLeaves);
                case SqlUnaryExpression u:
                    return CollectReferencedLeafIndices(u.Operand, leaves, referencedLeaves);
                case SqlFunctionCall fn:
                    foreach (var a in fn.Arguments)
                        if (!CollectReferencedLeafIndices(a, leaves, referencedLeaves)) return false;
                    return true;
                case SqlCaseExpression c:
                    if (c.InputExpression != null && !CollectReferencedLeafIndices(c.InputExpression, leaves, referencedLeaves)) return false;
                    foreach (var w in c.WhenClauses)
                    {
                        if (!CollectReferencedLeafIndices(w.Condition, leaves, referencedLeaves) ||
                            !CollectReferencedLeafIndices(w.Result, leaves, referencedLeaves)) return false;
                    }
                    return c.ElseExpression == null || CollectReferencedLeafIndices(c.ElseExpression, leaves, referencedLeaves);
                case SqlCastExpression cast:
                    return CollectReferencedLeafIndices(cast.Expression, leaves, referencedLeaves);
                case SqlBetweenExpression btw:
                    return CollectReferencedLeafIndices(btw.Expression, leaves, referencedLeaves) &&
                           CollectReferencedLeafIndices(btw.Low, leaves, referencedLeaves) &&
                           CollectReferencedLeafIndices(btw.High, leaves, referencedLeaves);
                case SqlLikeExpression lk:
                    return CollectReferencedLeafIndices(lk.Expression, leaves, referencedLeaves) &&
                           CollectReferencedLeafIndices(lk.Pattern, leaves, referencedLeaves);
                case SqlInListExpression il:
                    if (!CollectReferencedLeafIndices(il.Left, leaves, referencedLeaves)) return false;
                    foreach (var item in il.List)
                        if (!CollectReferencedLeafIndices(item, leaves, referencedLeaves)) return false;
                    return true;
                case SqlLiteral:
                    return true;
                default:
                    return false;
            }
        }

        private static bool IsLeafSafeForWherePushdown(int leafIndex, IReadOnlyList<SqlJoin> joins)
        {
            if (joins.Count == 0) return true;

            if (leafIndex > 0)
            {
                string incomingType = joins[leafIndex - 1].JoinType.ToUpperInvariant();
                if (incomingType != "INNER")
                {
                    return false;
                }
            }

            for (int j = leafIndex; j < joins.Count; j++)
            {
                string downstreamType = joins[j].JoinType.ToUpperInvariant();
                if (downstreamType is "RIGHT" or "FULL")
                {
                    return false;
                }
            }

            return true;
        }

        private static SqlExpression RewriteExprStripPrefixForLeaf(SqlExpression expr)
        {
            return expr switch
            {
                SqlColumnRef col => new SqlColumnRef(col.ColumnName, prefix: null),
                SqlBinaryExpression b => new SqlBinaryExpression(RewriteExprStripPrefixForLeaf(b.Left), b.Operator, RewriteExprStripPrefixForLeaf(b.Right)),
                SqlUnaryExpression u => new SqlUnaryExpression(u.Operator, RewriteExprStripPrefixForLeaf(u.Operand)),
                SqlFunctionCall fn => new SqlFunctionCall(fn.FunctionName, fn.Arguments.Select(RewriteExprStripPrefixForLeaf).ToList()),
                SqlCaseExpression c => new SqlCaseExpression(
                    c.InputExpression != null ? RewriteExprStripPrefixForLeaf(c.InputExpression) : null,
                    c.WhenClauses.Select(w => new SqlCaseWhen(RewriteExprStripPrefixForLeaf(w.Condition), RewriteExprStripPrefixForLeaf(w.Result))).ToList(),
                    c.ElseExpression != null ? RewriteExprStripPrefixForLeaf(c.ElseExpression) : null),
                SqlCastExpression cast => new SqlCastExpression(RewriteExprStripPrefixForLeaf(cast.Expression), cast.TargetType, cast.TryCast),
                SqlBetweenExpression btw => new SqlBetweenExpression(
                    RewriteExprStripPrefixForLeaf(btw.Expression),
                    RewriteExprStripPrefixForLeaf(btw.Low),
                    RewriteExprStripPrefixForLeaf(btw.High),
                    btw.Negated),
                SqlLikeExpression lk => new SqlLikeExpression(
                    RewriteExprStripPrefixForLeaf(lk.Expression),
                    RewriteExprStripPrefixForLeaf(lk.Pattern),
                    lk.EscapeChar,
                    lk.Negated),
                SqlInListExpression il => new SqlInListExpression(
                    RewriteExprStripPrefixForLeaf(il.Left),
                    il.List.Select(RewriteExprStripPrefixForLeaf).ToList()),
                _ => expr
            };
        }

        private static (Dictionary<int, List<SqlExpression>> PushedByLeaf, SqlExpression? RemainingWhere) PartitionWhereForPushdown(
            SqlExpression? where,
            IReadOnlyList<ActiveTableInfo> leaves,
            IReadOnlyList<SqlJoin> joins)
        {
            var pushed = new Dictionary<int, List<SqlExpression>>();
            if (where == null) return (pushed, null);

            var conjuncts = new List<SqlExpression>();
            FlattenAndConjuncts(where, conjuncts);

            var remaining = new List<SqlExpression>();
            foreach (var c in conjuncts)
            {
                if (!ContainsSubqueryNode(c) &&
                    TryGetSingleLeafIndex(c, leaves, out int leafIdx) &&
                    IsLeafSafeForWherePushdown(leafIdx, joins))
                {
                    if (!pushed.TryGetValue(leafIdx, out var list))
                    {
                        list = new List<SqlExpression>();
                        pushed[leafIdx] = list;
                    }
                    list.Add(RewriteExprStripPrefixForLeaf(c));
                }
                else
                {
                    remaining.Add(c);
                }
            }

            return (pushed, CombineWithAnd(remaining));
        }

        private static bool[] ComputeWildcardLeaves(SelectStatement select, IReadOnlyList<ActiveTableInfo> leaves)
        {
            var allColsNeeded = new bool[leaves.Count];
            foreach (var p in select.Projections)
            {
                if (p.Expression is SqlStarRef star)
                {
                    if (star.Prefix == null)
                    {
                        Array.Fill(allColsNeeded, true);
                        return allColsNeeded;
                    }
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        if ((leaves[i].Alias ?? leaves[i].Name).Equals(star.Prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            allColsNeeded[i] = true;
                        }
                    }
                }
            }
            return allColsNeeded;
        }

        private static Dictionary<int, HashSet<string>> ComputeNeededColumnsByLeaf(
            SelectStatement select,
            IReadOnlyList<ActiveTableInfo> leaves)
        {
            var needed = new Dictionary<int, HashSet<string>>();
            var wildcardLeaves = ComputeWildcardLeaves(select, leaves);

            void MarkCol(SqlColumnRef col)
            {
                if (col.Prefix != null)
                {
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        var t = leaves[i];
                        if ((t.Alias ?? t.Name).Equals(col.Prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            var match = t.Metadata.Columns.FirstOrDefault(c => c.Name.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase));
                            if (match != null)
                            {
                                if (!needed.TryGetValue(i, out var set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); needed[i] = set; }
                                set.Add(match.Name);
                            }
                            return;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < leaves.Count; i++)
                    {
                        var match = leaves[i].Metadata.Columns.FirstOrDefault(c => c.Name.Equals(col.ColumnName, StringComparison.OrdinalIgnoreCase));
                        if (match != null)
                        {
                            if (!needed.TryGetValue(i, out var set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); needed[i] = set; }
                            set.Add(match.Name);
                            return;
                        }
                    }
                }
            }

            void VisitExpr(SqlExpression? expr)
            {
                if (expr == null) return;
                switch (expr)
                {
                    case SqlColumnRef col: MarkCol(col); break;
                    case SqlBinaryExpression b: VisitExpr(b.Left); VisitExpr(b.Right); break;
                    case SqlUnaryExpression u: VisitExpr(u.Operand); break;
                    case SqlFunctionCall fn: foreach (var a in fn.Arguments) VisitExpr(a); break;
                    case SqlCaseExpression c:
                        VisitExpr(c.InputExpression);
                        foreach (var w in c.WhenClauses) { VisitExpr(w.Condition); VisitExpr(w.Result); }
                        VisitExpr(c.ElseExpression);
                        break;
                    case SqlCastExpression cast: VisitExpr(cast.Expression); break;
                    case SqlBetweenExpression btw: VisitExpr(btw.Expression); VisitExpr(btw.Low); VisitExpr(btw.High); break;
                    case SqlLikeExpression lk: VisitExpr(lk.Expression); VisitExpr(lk.Pattern); break;
                    case SqlWindowExpression win:
                        foreach (var a in win.Function.Arguments) VisitExpr(a);
                        foreach (var pb in win.Over.PartitionBy) VisitExpr(pb);
                        foreach (var ob in win.Over.OrderBy) VisitExpr(ob.Expression);
                        break;
                    case SqlInListExpression il: VisitExpr(il.Left); foreach (var item in il.List) VisitExpr(item); break;
                    case SqlInSubqueryExpression isq: VisitExpr(isq.Left); break;
                }
            }

            foreach (var p in select.Projections) VisitExpr(p.Expression);
            foreach (var j in select.Joins) VisitExpr(j.On);
            VisitExpr(select.Where);
            foreach (var g in select.GroupBy) VisitExpr(g);
            VisitExpr(select.Having);
            foreach (var o in select.OrderBy) VisitExpr(o.Expression);

            for (int i = 0; i < leaves.Count; i++)
            {
                if (wildcardLeaves[i])
                {
                    needed.Remove(i); // Absence means all columns needed
                }
            }
            return needed;
        }

        private static bool TryComputeOptimalInnerJoinOrder(
            SelectStatement select,
            IReadOnlyList<ActiveTableInfo> leaves,
            IReadOnlyList<long> estimatedLeafRows,
            out int startLeafIndex,
            out List<OptimizedJoinStep> orderedSteps)
        {
            startLeafIndex = 0;
            orderedSteps = new List<OptimizedJoinStep>();

            int n = leaves.Count;
            if (n < 3 || select.Joins.Count != n - 1)
            {
                return false;
            }

            // Require all INNER joins with single equality predicates for sound associative reordering
            var edges = new List<(int LeftLeaf, int RightLeaf, string LeftCol, string RightCol, SqlJoin JoinAst)>();
            for (int j = 0; j < select.Joins.Count; j++)
            {
                var join = select.Joins[j];
                if (!join.JoinType.Equals("INNER", StringComparison.OrdinalIgnoreCase) ||
                    join.On is not SqlBinaryExpression bin ||
                    bin.Operator != "=" ||
                    bin.Left is not SqlColumnRef lCol ||
                    bin.Right is not SqlColumnRef rCol)
                {
                    return false;
                }

                if (!TryResolveColumnLeafAndName(lCol, leaves, out int lLeaf, out string lColOrig) ||
                    !TryResolveColumnLeafAndName(rCol, leaves, out int rLeaf, out string rColOrig) ||
                    lLeaf == rLeaf)
                {
                    return false;
                }

                edges.Add((lLeaf, rLeaf, lColOrig, rColOrig, join));
            }

            // Verify edges form a single connected component
            var visited = new bool[n];
            var queue = new Queue<int>();
            visited[0] = true;
            queue.Enqueue(0);
            int reached = 0;
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                reached++;
                foreach (var e in edges)
                {
                    int other = e.LeftLeaf == cur ? e.RightLeaf : (e.RightLeaf == cur ? e.LeftLeaf : -1);
                    if (other >= 0 && !visited[other])
                    {
                        visited[other] = true;
                        queue.Enqueue(other);
                    }
                }
            }
            if (reached != n) return false;

            // Cost-based greedy selection: pick smallest estimated leaf as start,
            // then at each step pick the connected neighbor minimizing estimated intermediate cardinality.
            int bestStart = 0;
            for (int i = 1; i < n; i++)
            {
                if (estimatedLeafRows[i] < estimatedLeafRows[bestStart])
                {
                    bestStart = i;
                }
            }

            var inPlan = new bool[n];
            inPlan[bestStart] = true;
            double currentCard = Math.Max(1.0, estimatedLeafRows[bestStart]);
            startLeafIndex = bestStart;

            var remainingEdges = new List<(int LeftLeaf, int RightLeaf, string LeftCol, string RightCol, SqlJoin JoinAst)>(edges);

            for (int step = 1; step < n; step++)
            {
                int bestEdgeIdx = -1;
                double bestJoinCost = double.MaxValue;
                int bestNewLeaf = -1;
                int bestExistingLeaf = -1;
                string bestExistingCol = "";
                string bestNewCol = "";

                for (int eIdx = 0; eIdx < remainingEdges.Count; eIdx++)
                {
                    var e = remainingEdges[eIdx];
                    bool leftIn = inPlan[e.LeftLeaf];
                    bool rightIn = inPlan[e.RightLeaf];
                    if (leftIn == rightIn) continue;

                    int existingLeaf = leftIn ? e.LeftLeaf : e.RightLeaf;
                    int newLeaf = leftIn ? e.RightLeaf : e.LeftLeaf;
                    string existingCol = leftIn ? e.LeftCol : e.RightCol;
                    string newCol = leftIn ? e.RightCol : e.LeftCol;

                    double newLeafRows = Math.Max(1.0, estimatedLeafRows[newLeaf]);
                    // Standard join selectivity heuristic: min(L, R) + 0.1 * max(L, R) + buildCost(R)
                    double estOut = Math.Min(currentCard, newLeafRows) + 0.1 * Math.Max(currentCard, newLeafRows);
                    double totalCost = newLeafRows + estOut;

                    if (totalCost < bestJoinCost)
                    {
                        bestJoinCost = totalCost;
                        bestEdgeIdx = eIdx;
                        bestNewLeaf = newLeaf;
                        bestExistingLeaf = existingLeaf;
                        bestExistingCol = existingCol;
                        bestNewCol = newCol;
                    }
                }

                if (bestEdgeIdx < 0)
                {
                    return false;
                }

                var chosen = remainingEdges[bestEdgeIdx];
                remainingEdges.RemoveAt(bestEdgeIdx);
                inPlan[bestNewLeaf] = true;
                double nextLeafRows = Math.Max(1.0, estimatedLeafRows[bestNewLeaf]);
                currentCard = Math.Max(1.0, Math.Min(currentCard, nextLeafRows));

                orderedSteps.Add(new OptimizedJoinStep
                {
                    RightLeafIndex = bestNewLeaf,
                    JoinAst = chosen.JoinAst,
                    EdgeLeftLeafIndex = bestExistingLeaf,
                    LeftColOrig = bestExistingCol,
                    RightColOrig = bestNewCol
                });
            }

            return true;
        }

        private static bool TryResolveColumnLeafAndName(
            SqlColumnRef colRef,
            IReadOnlyList<ActiveTableInfo> leaves,
            out int leafIndex,
            out string originalColumnName)
        {
            if (colRef.Prefix != null)
            {
                for (int i = 0; i < leaves.Count; i++)
                {
                    var t = leaves[i];
                    if ((t.Alias ?? t.Name).Equals(colRef.Prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var metaCol = t.Metadata.Columns.FirstOrDefault(c => c.Name.Equals(colRef.ColumnName, StringComparison.OrdinalIgnoreCase));
                        if (metaCol != null)
                        {
                            leafIndex = i;
                            originalColumnName = metaCol.Name;
                            return true;
                        }
                        break;
                    }
                }
                leafIndex = -1;
                originalColumnName = string.Empty;
                return false;
            }

            int found = -1;
            string foundName = string.Empty;
            int matches = 0;
            for (int i = 0; i < leaves.Count; i++)
            {
                var metaCol = leaves[i].Metadata.Columns.FirstOrDefault(c => c.Name.Equals(colRef.ColumnName, StringComparison.OrdinalIgnoreCase));
                if (metaCol != null)
                {
                    found = i;
                    foundName = metaCol.Name;
                    matches++;
                }
            }
            if (matches == 1)
            {
                leafIndex = found;
                originalColumnName = foundName;
                return true;
            }
            leafIndex = -1;
            originalColumnName = string.Empty;
            return false;
        }

        public QueryOptimizationSummary ExplainOptimizationPlan(SelectStatement select)
        {
            if (select == null) throw new ArgumentNullException(nameof(select));
            if (select.From is not SqlTableSource fromSrc)
            {
                return new QueryOptimizationSummary(Array.Empty<string>(), new Dictionary<int, int>(), false);
            }

            var leaves = new List<ActiveTableInfo>();
            var estRows = new List<long>();

            void AddLeafMeta(SqlTableSource src)
            {
                var meta = _catalog.GetTable(src.TableName) ?? new TableMetadata { TableName = src.TableName };
                leaves.Add(CreateIdentityActiveTable(src.TableName, src.Alias, meta));
                long rows = 1000;
                if (_catalog.TableExists(src.TableName))
                {
                    var entry = _catalog.BufferPool.GetOrLoad(meta);
                    using (entry.AcquireReadLock())
                    {
                        rows = entry.RowCount;
                    }
                }
                estRows.Add(rows);
            }

            AddLeafMeta(fromSrc);
            foreach (var j in select.Joins)
            {
                if (j.Table is SqlTableSource js)
                {
                    AddLeafMeta(js);
                }
                else
                {
                    return new QueryOptimizationSummary(Array.Empty<string>(), new Dictionary<int, int>(), false);
                }
            }

            var (pushed, _) = PartitionWhereForPushdown(select.Where, leaves, select.Joins);
            var pushedCounts = new Dictionary<int, int>();
            for (int i = 0; i < leaves.Count; i++)
            {
                if (pushed.TryGetValue(i, out var preds))
                {
                    pushedCounts[i] = preds.Count;
                    for (int p = 0; p < preds.Count; p++)
                    {
                        estRows[i] = Math.Max(1L, (long)(estRows[i] * 0.33));
                    }
                }
            }

            if (TryComputeOptimalInnerJoinOrder(select, leaves, estRows, out int startIdx, out var steps))
            {
                var seq = new List<string>(leaves.Count) { leaves[startIdx].Alias ?? leaves[startIdx].Name };
                bool reordered = startIdx != 0;
                for (int s = 0; s < steps.Count; s++)
                {
                    int rIdx = steps[s].RightLeafIndex;
                    if (rIdx != s + 1) reordered = true;
                    seq.Add(leaves[rIdx].Alias ?? leaves[rIdx].Name);
                }
                return new QueryOptimizationSummary(seq, pushedCounts, reordered);
            }

            return new QueryOptimizationSummary(
                leaves.Select(l => l.Alias ?? l.Name).ToList(),
                pushedCounts,
                false);
        }
    }
}
