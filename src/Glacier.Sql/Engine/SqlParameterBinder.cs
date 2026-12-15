using System;
using System.Collections.Generic;
using System.Globalization;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    internal static class SqlParameterBinder
    {
        public static (List<string> NamedParameters, int PositionalCount) InspectParameters(SqlStatement statement)
        {
            var named = new List<string>();
            var seenNamed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int maxPos = -1;

            void RecordParam(SqlParameterExpression p)
            {
                if (p.PositionalIndex.HasValue)
                {
                    if (p.PositionalIndex.Value > maxPos)
                    {
                        maxPos = p.PositionalIndex.Value;
                    }
                }
                else if (seenNamed.Add(p.Name))
                {
                    named.Add(p.Name);
                }
            }

            void VisitExpr(SqlExpression? expr)
            {
                if (expr == null) return;
                switch (expr)
                {
                    case SqlParameterExpression p:
                        RecordParam(p);
                        break;
                    case SqlBinaryExpression b:
                        VisitExpr(b.Left);
                        VisitExpr(b.Right);
                        break;
                    case SqlUnaryExpression u:
                        VisitExpr(u.Operand);
                        break;
                    case SqlFunctionCall fn:
                        foreach (var a in fn.Arguments) VisitExpr(a);
                        break;
                    case SqlCaseExpression c:
                        VisitExpr(c.InputExpression);
                        foreach (var w in c.WhenClauses)
                        {
                            VisitExpr(w.Condition);
                            VisitExpr(w.Result);
                        }
                        VisitExpr(c.ElseExpression);
                        break;
                    case SqlCastExpression cast:
                        VisitExpr(cast.Expression);
                        break;
                    case SqlBetweenExpression btw:
                        VisitExpr(btw.Expression);
                        VisitExpr(btw.Low);
                        VisitExpr(btw.High);
                        break;
                    case SqlLikeExpression lk:
                        VisitExpr(lk.Expression);
                        VisitExpr(lk.Pattern);
                        break;
                    case SqlWindowExpression win:
                        VisitExpr(win.Function);
                        foreach (var p in win.Over.PartitionBy) VisitExpr(p);
                        foreach (var o in win.Over.OrderBy) VisitExpr(o.Expression);
                        if (win.Over.Frame != null)
                        {
                            VisitExpr(win.Over.Frame.Start.Offset);
                            VisitExpr(win.Over.Frame.End.Offset);
                        }
                        break;
                    case SqlInListExpression inList:
                        VisitExpr(inList.Left);
                        foreach (var item in inList.List) VisitExpr(item);
                        break;
                    case SqlInSubqueryExpression inSub:
                        VisitExpr(inSub.Left);
                        VisitStmt(inSub.Subquery);
                        break;
                    case SqlSubqueryExpression sub:
                        VisitStmt(sub.SelectQuery);
                        break;
                    case SqlExistsExpression ex:
                        VisitStmt(ex.SelectQuery);
                        break;
                }
            }

            void VisitTableRef(SqlTableRef? tableRef)
            {
                if (tableRef is SqlDerivedTableSource derived)
                {
                    VisitStmt(derived.Subquery);
                }
            }

            void VisitStmt(SqlStatement stmt)
            {
                switch (stmt)
                {
                    case SelectStatement s:
                        foreach (var cte in s.WithCtes) VisitStmt(cte.Query);
                        foreach (var p in s.Projections) VisitExpr(p.Expression);
                        VisitTableRef(s.From);
                        foreach (var j in s.Joins)
                        {
                            VisitTableRef(j.Table);
                            VisitExpr(j.On);
                        }
                        VisitExpr(s.Where);
                        foreach (var g in s.GroupBy) VisitExpr(g);
                        VisitExpr(s.Having);
                        foreach (var o in s.OrderBy) VisitExpr(o.Expression);
                        foreach (var op in s.SetOperations) VisitStmt(op.Right);
                        break;

                    case InsertStatement ins:
                        foreach (var row in ins.Rows)
                        {
                            foreach (var v in row) VisitExpr(v);
                        }
                        break;

                    case InsertSelectStatement insSel:
                        VisitStmt(insSel.SelectQuery);
                        break;

                    case UpdateStatement upd:
                        foreach (var a in upd.Assignments) VisitExpr(a.Expression);
                        VisitExpr(upd.Where);
                        break;

                    case DeleteStatement del:
                        VisitExpr(del.Where);
                        break;

                    case CreateViewStatement cv:
                        VisitStmt(cv.SelectQuery);
                        break;
                }
            }

            VisitStmt(statement);
            return (named, maxPos + 1);
        }

        public static SqlStatement Bind(SqlStatement statement, IReadOnlyDictionary<string, object?>? namedParameters)
        {
            var normalized = BuildNormalizedLookup(namedParameters);
            return BindStatement(statement, name => ResolveNamedValue(name, normalized), idx => ResolvePositionalFromDict(idx, normalized));
        }

        public static SqlStatement Bind(SqlStatement statement, object?[]? positionalParameters)
        {
            var arr = positionalParameters ?? Array.Empty<object?>();
            return BindStatement(
                statement,
                name => throw new ArgumentException($"No named parameter value provided for '{name}'."),
                idx =>
                {
                    if ((uint)idx >= (uint)arr.Length)
                    {
                        throw new ArgumentException($"Missing positional parameter at index {idx}.");
                    }
                    return arr[idx];
                });
        }

        private static Dictionary<string, object?> BuildNormalizedLookup(IReadOnlyDictionary<string, object?>? namedParameters)
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            if (namedParameters == null) return dict;
            foreach (var kvp in namedParameters)
            {
                dict[kvp.Key] = kvp.Value;
                string trimmed = kvp.Key.TrimStart('@', '$', '?');
                if (!dict.ContainsKey(trimmed))
                {
                    dict[trimmed] = kvp.Value;
                }
            }
            return dict;
        }

        private static object? ResolveNamedValue(string rawName, Dictionary<string, object?> lookup)
        {
            if (lookup.TryGetValue(rawName, out var val)) return val;
            string stripped = rawName.TrimStart('@', '$');
            if (lookup.TryGetValue(stripped, out val)) return val;
            throw new ArgumentException($"Missing value for SQL parameter '{rawName}'.");
        }

        private static object? ResolvePositionalFromDict(int idx, Dictionary<string, object?> lookup)
        {
            string idxStr = idx.ToString(CultureInfo.InvariantCulture);
            if (lookup.TryGetValue(idxStr, out var val)) return val;
            if (lookup.TryGetValue($"?{idxStr}", out val)) return val;
            if (lookup.TryGetValue($"@p{idxStr}", out val)) return val;
            if (lookup.TryGetValue($"p{idxStr}", out val)) return val;
            throw new ArgumentException($"Missing value for positional SQL parameter '?{idx}'.");
        }

        private static object? NormalizeLiteralValue(object? val)
        {
            return val switch
            {
                null => null,
                DBNull => null,
                bool b => b,
                byte bt => (int)bt,
                sbyte sbt => (int)sbt,
                short sh => (int)sh,
                ushort ush => (int)ush,
                int i => i,
                uint ui => ui <= int.MaxValue ? (object)(int)ui : (long)ui,
                long l => l,
                ulong ul => ul <= long.MaxValue ? (object)(long)ul : (double)ul,
                float f => (double)f,
                double d => d,
                decimal dec => (double)dec,
                string s => s,
                char ch => ch.ToString(),
                DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt).ToUnixTimeMilliseconds(),
                DateTimeOffset dto => dto.ToUnixTimeMilliseconds(),
                Guid g => g.ToString(),
                _ => val.ToString()
            };
        }

        private static SqlStatement BindStatement(
            SqlStatement stmt,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            return stmt switch
            {
                SelectStatement s => BindSelect(s, resolveNamed, resolvePositional),
                InsertStatement ins => BindInsert(ins, resolveNamed, resolvePositional),
                InsertSelectStatement insSel => new InsertSelectStatement(insSel.TableName, insSel.Columns, BindSelect(insSel.SelectQuery, resolveNamed, resolvePositional)),
                UpdateStatement upd => BindUpdate(upd, resolveNamed, resolvePositional),
                DeleteStatement del => new DeleteStatement(del.TableName, del.Where != null ? BindExpr(del.Where, resolveNamed, resolvePositional) : null),
                CreateViewStatement cv => new CreateViewStatement(cv.ViewName, BindSelect(cv.SelectQuery, resolveNamed, resolvePositional), cv.DefinitionSql),
                _ => stmt
            };
        }

        private static SelectStatement BindSelect(
            SelectStatement s,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            var bound = new SelectStatement
            {
                MaxRecursion = s.MaxRecursion,
                IsDistinct = s.IsDistinct,
                Top = s.Top,
                Offset = s.Offset,
                Fetch = s.Fetch,
                From = s.From != null ? BindTableRef(s.From, resolveNamed, resolvePositional) : null,
                Where = s.Where != null ? BindExpr(s.Where, resolveNamed, resolvePositional) : null,
                Having = s.Having != null ? BindExpr(s.Having, resolveNamed, resolvePositional) : null
            };

            foreach (var cte in s.WithCtes)
            {
                bound.WithCtes.Add(new CteDefinition(cte.Name, cte.ColumnNames, BindSelect(cte.Query, resolveNamed, resolvePositional), cte.IsRecursive));
            }
            foreach (var p in s.Projections)
            {
                bound.Projections.Add(new SelectItem(BindExpr(p.Expression, resolveNamed, resolvePositional), p.Alias));
            }
            foreach (var j in s.Joins)
            {
                bound.Joins.Add(new SqlJoin(
                    BindTableRef(j.Table, resolveNamed, resolvePositional),
                    j.JoinType,
                    j.On != null ? BindExpr(j.On, resolveNamed, resolvePositional) : null));
            }
            foreach (var g in s.GroupBy)
            {
                bound.GroupBy.Add(BindExpr(g, resolveNamed, resolvePositional));
            }
            foreach (var o in s.OrderBy)
            {
                bound.OrderBy.Add(new SqlOrderBy(BindExpr(o.Expression, resolveNamed, resolvePositional), o.Descending));
            }
            foreach (var op in s.SetOperations)
            {
                bound.SetOperations.Add(new SetOperationClause(op.Kind, BindSelect(op.Right, resolveNamed, resolvePositional)));
            }
            return bound;
        }

        private static SqlTableRef BindTableRef(
            SqlTableRef tableRef,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            return tableRef switch
            {
                SqlDerivedTableSource d => new SqlDerivedTableSource(BindSelect(d.Subquery, resolveNamed, resolvePositional), d.Alias),
                _ => tableRef
            };
        }

        private static InsertStatement BindInsert(
            InsertStatement ins,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            var rows = new List<List<SqlExpression>>(ins.Rows.Count);
            foreach (var row in ins.Rows)
            {
                var boundRow = new List<SqlExpression>(row.Count);
                foreach (var v in row)
                {
                    boundRow.Add(BindExpr(v, resolveNamed, resolvePositional));
                }
                rows.Add(boundRow);
            }
            return new InsertStatement(ins.TableName, ins.Columns, rows);
        }

        private static UpdateStatement BindUpdate(
            UpdateStatement upd,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            var assignments = new List<UpdateAssignment>(upd.Assignments.Count);
            foreach (var a in upd.Assignments)
            {
                assignments.Add(new UpdateAssignment(a.ColumnName, BindExpr(a.Expression, resolveNamed, resolvePositional)));
            }
            var where = upd.Where != null ? BindExpr(upd.Where, resolveNamed, resolvePositional) : null;
            return new UpdateStatement(upd.TableName, assignments, where);
        }

        private static SqlExpression BindExpr(
            SqlExpression expr,
            Func<string, object?> resolveNamed,
            Func<int, object?> resolvePositional)
        {
            switch (expr)
            {
                case SqlParameterExpression p:
                    object? raw = p.PositionalIndex.HasValue
                        ? resolvePositional(p.PositionalIndex.Value)
                        : resolveNamed(p.Name);
                    return new SqlLiteral(NormalizeLiteralValue(raw));

                case SqlBinaryExpression b:
                    return new SqlBinaryExpression(
                        BindExpr(b.Left, resolveNamed, resolvePositional),
                        b.Operator,
                        BindExpr(b.Right, resolveNamed, resolvePositional));

                case SqlUnaryExpression u:
                    return new SqlUnaryExpression(u.Operator, BindExpr(u.Operand, resolveNamed, resolvePositional));

                case SqlFunctionCall fn:
                    var args = new List<SqlExpression>(fn.Arguments.Count);
                    foreach (var a in fn.Arguments) args.Add(BindExpr(a, resolveNamed, resolvePositional));
                    return new SqlFunctionCall(fn.FunctionName, args);

                case SqlCaseExpression c:
                    var whens = new List<SqlCaseWhen>(c.WhenClauses.Count);
                    foreach (var w in c.WhenClauses)
                    {
                        whens.Add(new SqlCaseWhen(
                            BindExpr(w.Condition, resolveNamed, resolvePositional),
                            BindExpr(w.Result, resolveNamed, resolvePositional)));
                    }
                    return new SqlCaseExpression(
                        c.InputExpression != null ? BindExpr(c.InputExpression, resolveNamed, resolvePositional) : null,
                        whens,
                        c.ElseExpression != null ? BindExpr(c.ElseExpression, resolveNamed, resolvePositional) : null);

                case SqlCastExpression cast:
                    return new SqlCastExpression(BindExpr(cast.Expression, resolveNamed, resolvePositional), cast.TargetType, cast.TryCast);

                case SqlBetweenExpression btw:
                    return new SqlBetweenExpression(
                        BindExpr(btw.Expression, resolveNamed, resolvePositional),
                        BindExpr(btw.Low, resolveNamed, resolvePositional),
                        BindExpr(btw.High, resolveNamed, resolvePositional),
                        btw.Negated);

                case SqlLikeExpression lk:
                    return new SqlLikeExpression(
                        BindExpr(lk.Expression, resolveNamed, resolvePositional),
                        BindExpr(lk.Pattern, resolveNamed, resolvePositional),
                        lk.EscapeChar,
                        lk.Negated);

                case SqlWindowExpression win:
                    var wFn = (SqlFunctionCall)BindExpr(win.Function, resolveNamed, resolvePositional);
                    var partBy = new List<SqlExpression>(win.Over.PartitionBy.Count);
                    foreach (var pb in win.Over.PartitionBy) partBy.Add(BindExpr(pb, resolveNamed, resolvePositional));
                    var ordBy = new List<SqlOrderBy>(win.Over.OrderBy.Count);
                    foreach (var ob in win.Over.OrderBy) ordBy.Add(new SqlOrderBy(BindExpr(ob.Expression, resolveNamed, resolvePositional), ob.Descending));
                    SqlWindowFrame? frame = null;
                    if (win.Over.Frame != null)
                    {
                        var start = new WindowFrameBound(
                            win.Over.Frame.Start.Kind,
                            win.Over.Frame.Start.Offset != null ? BindExpr(win.Over.Frame.Start.Offset, resolveNamed, resolvePositional) : null);
                        var end = new WindowFrameBound(
                            win.Over.Frame.End.Kind,
                            win.Over.Frame.End.Offset != null ? BindExpr(win.Over.Frame.End.Offset, resolveNamed, resolvePositional) : null);
                        frame = new SqlWindowFrame(win.Over.Frame.Unit, start, end);
                    }
                    return new SqlWindowExpression(wFn, new SqlWindowSpec(partBy, ordBy, frame));

                case SqlInListExpression inList:
                    var items = new List<SqlExpression>(inList.List.Count);
                    foreach (var item in inList.List) items.Add(BindExpr(item, resolveNamed, resolvePositional));
                    return new SqlInListExpression(BindExpr(inList.Left, resolveNamed, resolvePositional), items);

                case SqlInSubqueryExpression inSub:
                    return new SqlInSubqueryExpression(
                        BindExpr(inSub.Left, resolveNamed, resolvePositional),
                        BindSelect(inSub.Subquery, resolveNamed, resolvePositional));

                case SqlSubqueryExpression sub:
                    return new SqlSubqueryExpression(BindSelect(sub.SelectQuery, resolveNamed, resolvePositional));

                case SqlExistsExpression ex:
                    return new SqlExistsExpression(BindSelect(ex.SelectQuery, resolveNamed, resolvePositional));

                default:
                    return expr;
            }
        }
    }
}
