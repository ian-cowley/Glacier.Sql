using System;
using System.Collections.Generic;

namespace Glacier.Sql.Parser
{
    public partial class TSqlParser
    {
        private SqlStatement ParseDelete()
        {
            Consume(TokenType.Delete);
            if (Current.Type == TokenType.From)
            {
                Consume(TokenType.From);
            }
            string tableName = Consume(TokenType.Identifier, "Expected table name in DELETE statement").Text;

            SqlExpression? where = null;
            if (Match(TokenType.Where))
            {
                where = ParseExpression(0);
            }

            return new DeleteStatement(tableName, where);
        }

        private SqlStatement ParseUpdate()
        {
            Consume(TokenType.Update);
            string tableName = Consume(TokenType.Identifier, "Expected table name in UPDATE statement").Text;
            Consume(TokenType.Set, "Expected SET keyword in UPDATE statement");

            var assignments = new List<UpdateAssignment>();
            while (true)
            {
                string colName = Consume(TokenType.Identifier, "Expected column identifier in SET clause").Text;
                Consume(TokenType.Equal, "Expected '=' in column assignment");
                var expr = ParseExpression(0);
                assignments.Add(new UpdateAssignment(colName, expr));

                if (Match(TokenType.Comma)) continue;
                break;
            }

            SqlExpression? where = null;
            if (Match(TokenType.Where))
            {
                where = ParseExpression(0);
            }

            return new UpdateStatement(tableName, assignments, where);
        }

        private SqlStatement ParseBegin()
        {
            Consume(TokenType.Begin);
            if (Current.Type == TokenType.Transaction)
            {
                Consume(TokenType.Transaction);
            }
            return new BeginTransactionStatement();
        }

        private SqlStatement ParseCommit()
        {
            Consume(TokenType.Commit);
            if (Current.Type == TokenType.Transaction)
            {
                Consume(TokenType.Transaction);
            }
            return new CommitTransactionStatement();
        }

        private SqlStatement ParseRollback()
        {
            Consume(TokenType.Rollback);
            if (Current.Type == TokenType.Transaction)
            {
                Consume(TokenType.Transaction);
            }
            return new RollbackTransactionStatement();
        }

        private SqlStatement ParseInsert()
        {
            Consume(TokenType.Insert);
            Consume(TokenType.Into);

            string tableName = Consume(TokenType.Identifier, "Expected table name after INSERT INTO").Text;

            List<string>? columns = null;
            if (Match(TokenType.OpenParenthesis))
            {
                columns = new List<string>();
                while (true)
                {
                    columns.Add(Consume(TokenType.Identifier, "Expected column identifier").Text);
                    if (Match(TokenType.Comma)) continue;
                    break;
                }
                Consume(TokenType.CloseParenthesis, "Expected ')' after insert column list");
            }

            if (Current.Type == TokenType.Select || Current.Type == TokenType.With || Current.Type == TokenType.OpenParenthesis)
            {
                var selectQuery = (SelectStatement)ParseSelect();
                return new InsertSelectStatement(tableName, columns, selectQuery);
            }

            Consume(TokenType.Values, "Expected VALUES keyword");

            var rows = new List<List<SqlExpression>>();
            while (true)
            {
                Consume(TokenType.OpenParenthesis, "Expected '(' before VALUES list");
                var values = new List<SqlExpression>();
                while (true)
                {
                    values.Add(ParseExpression(0));
                    if (Match(TokenType.Comma)) continue;
                    break;
                }
                Consume(TokenType.CloseParenthesis, "Expected ')' to close VALUES list");
                rows.Add(values);

                if (Match(TokenType.Comma)) continue;
                break;
            }

            return new InsertStatement(tableName, columns, rows);
        }

        private bool IsTrailingSelectClauseBoundary()
        {
            if (Current.Type != TokenType.Identifier) return false;
            if (Current.Text.Equals("OFFSET", StringComparison.OrdinalIgnoreCase))
            {
                return Peek.Type == TokenType.NumberLiteral || Peek.Type == TokenType.Parameter || Peek.Type == TokenType.PositionalParameter;
            }
            if (Current.Text.Equals("FETCH", StringComparison.OrdinalIgnoreCase))
            {
                return Peek.Type == TokenType.Identifier &&
                       (Peek.Text.Equals("NEXT", StringComparison.OrdinalIgnoreCase) || Peek.Text.Equals("FIRST", StringComparison.OrdinalIgnoreCase));
            }
            if (Current.Text.Equals("OPTION", StringComparison.OrdinalIgnoreCase))
            {
                return Peek.Type == TokenType.OpenParenthesis;
            }
            return false;
        }

        private SqlStatement ParseSelect()
        {
            List<CteDefinition>? ctes = null;
            if (Match(TokenType.With))
            {
                bool isRecursiveWith = MatchContextualKeyword("RECURSIVE");
                ctes = new List<CteDefinition>();
                while (true)
                {
                    string cteName = Consume(TokenType.Identifier, "Expected CTE name after WITH").Text;
                    List<string>? cteCols = null;
                    if (Match(TokenType.OpenParenthesis))
                    {
                        cteCols = new List<string>();
                        while (true)
                        {
                            cteCols.Add(Consume(TokenType.Identifier, "Expected CTE column name").Text);
                            if (Match(TokenType.Comma)) continue;
                            break;
                        }
                        Consume(TokenType.CloseParenthesis, "Expected ')' after CTE column list");
                    }

                    Consume(TokenType.As, "Expected AS after CTE name");
                    Consume(TokenType.OpenParenthesis, "Expected '(' before CTE query");
                    var cteQuery = (SelectStatement)ParseSelect();
                    Consume(TokenType.CloseParenthesis, "Expected ')' after CTE query");

                    bool selfRecursive = isRecursiveWith || cteQuery.SetOperations.Count > 0 && ReferencesTableInSelect(cteQuery, cteName);
                    ctes.Add(new CteDefinition(cteName, cteCols, cteQuery, selfRecursive));

                    if (Match(TokenType.Comma)) continue;
                    break;
                }
            }

            var root = ParseUnionExceptChain();

            // Outer ORDER BY / OFFSET / FETCH / LIMIT / OPTION (MAXRECURSION n)
            if (root.SetOperations.Count > 0 || root.OrderBy.Count == 0)
            {
                ParseOrderByAndPagination(root);
            }
            else
            {
                // Even if inner branch had ORDER BY (e.g. from parens), allow outer OPTION
                ParseQueryOption(root);
            }

            if (ctes != null)
            {
                root.WithCtes.AddRange(ctes);
            }

            return root;
        }

        private static bool ReferencesTableInSelect(SelectStatement stmt, string name)
        {
            if (stmt.From is SqlTableSource ts && ts.TableName.Equals(name, StringComparison.OrdinalIgnoreCase))
                return true;
            if (stmt.From is SqlDerivedTableSource ds && ReferencesTableInSelect(ds.Subquery, name))
                return true;
            foreach (var j in stmt.Joins)
            {
                if (j.Table is SqlTableSource jts && jts.TableName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (j.Table is SqlDerivedTableSource jds && ReferencesTableInSelect(jds.Subquery, name))
                    return true;
            }
            foreach (var op in stmt.SetOperations)
            {
                if (ReferencesTableInSelect(op.Right, name))
                    return true;
            }
            return false;
        }

        private SelectStatement ParseUnionExceptChain()
        {
            var left = ParseIntersectChain();
            while (Current.Type == TokenType.Union || Current.Type == TokenType.Except)
            {
                SetOperationKind kind;
                if (Match(TokenType.Union))
                {
                    kind = Match(TokenType.All) ? SetOperationKind.UnionAll : SetOperationKind.Union;
                }
                else
                {
                    Consume(TokenType.Except);
                    Match(TokenType.All); // Accept EXCEPT [DISTINCT]
                    kind = SetOperationKind.Except;
                }

                var right = ParseIntersectChain();
                left.SetOperations.Add(new SetOperationClause(kind, right));
            }
            return left;
        }

        private SelectStatement ParseIntersectChain()
        {
            var left = ParseSetPrimary();
            while (Match(TokenType.Intersect))
            {
                var right = ParseSetPrimary();
                left.SetOperations.Add(new SetOperationClause(SetOperationKind.Intersect, right));
            }
            return left;
        }

        private SelectStatement ParseSetPrimary()
        {
            if (Match(TokenType.OpenParenthesis))
            {
                var inner = (SelectStatement)ParseSelect();
                Consume(TokenType.CloseParenthesis, "Expected ')' after parenthesized SELECT");
                return inner;
            }
            return ParseSelectCore();
        }

        private SelectStatement ParseSelectCore()
        {
            Consume(TokenType.Select);
            var stmt = new SelectStatement();

            if (Match(TokenType.Distinct))
            {
                stmt.IsDistinct = true;
            }

            // TOP
            if (Match(TokenType.Top))
            {
                var numToken = Consume(TokenType.NumberLiteral, "Expected number after TOP clause");
                stmt.Top = int.Parse(numToken.Text, System.Globalization.CultureInfo.InvariantCulture);
            }

            // Projections
            while (true)
            {
                var expr = ParseExpression(0);
                string? alias = null;

                if (Match(TokenType.As))
                {
                    alias = Consume(TokenType.Identifier, "Expected alias identifier after AS").Text;
                }
                else if (Current.Type == TokenType.Identifier && !IsTrailingSelectClauseBoundary())
                {
                    alias = Consume(TokenType.Identifier).Text;
                }

                stmt.Projections.Add(new SelectItem(expr, alias));

                if (Match(TokenType.Comma)) continue;
                break;
            }

            // FROM
            if (Match(TokenType.From))
            {
                stmt.From = ParseTableRef();

                // JOINS
                while (true)
                {
                    string? joinType = null;
                    if (Match(TokenType.Inner))
                    {
                        Consume(TokenType.Join, "Expected JOIN after INNER");
                        joinType = "INNER";
                    }
                    else if (Match(TokenType.Left))
                    {
                        Match(TokenType.Outer);
                        if (Current.Type == TokenType.Join) Consume(TokenType.Join);
                        joinType = "LEFT";
                    }
                    else if (Match(TokenType.Right))
                    {
                        Match(TokenType.Outer);
                        Consume(TokenType.Join, "Expected JOIN after RIGHT");
                        joinType = "RIGHT";
                    }
                    else if (Match(TokenType.Full))
                    {
                        Match(TokenType.Outer);
                        Consume(TokenType.Join, "Expected JOIN after FULL");
                        joinType = "FULL";
                    }
                    else if (Match(TokenType.Cross))
                    {
                        Consume(TokenType.Join, "Expected JOIN after CROSS");
                        joinType = "CROSS";
                    }
                    else if (Current.Type == TokenType.Join)
                    {
                        Consume(TokenType.Join);
                        joinType = "INNER"; // default JOIN is INNER
                    }

                    if (joinType == null) break;

                    var tableRef = ParseTableRef();
                    var join = new SqlJoin(tableRef, joinType);

                    if (joinType != "CROSS")
                    {
                        Consume(TokenType.On, "Expected ON clause for join");
                        join.On = ParseExpression(0);
                    }

                    stmt.Joins.Add(join);
                }

                // WHERE
                if (Match(TokenType.Where))
                {
                    stmt.Where = ParseExpression(0);
                }

                // GROUP BY
                if (Match(TokenType.Group))
                {
                    Consume(TokenType.By, "Expected BY after GROUP");
                    while (true)
                    {
                        stmt.GroupBy.Add(ParseExpression(0));
                        if (Match(TokenType.Comma)) continue;
                        break;
                    }
                }

                // HAVING
                if (Match(TokenType.Having))
                {
                    stmt.Having = ParseExpression(0);
                }
            }

            return stmt;
        }

        private void ParseOrderByAndPagination(SelectStatement stmt)
        {
            // ORDER BY
            if (Match(TokenType.Order))
            {
                Consume(TokenType.By, "Expected BY after ORDER");
                while (true)
                {
                    var expr = ParseExpression(0);
                    bool desc = false;
                    if (Match(TokenType.Desc)) desc = true;
                    else if (Match(TokenType.Asc)) desc = false;

                    stmt.OrderBy.Add(new SqlOrderBy(expr, desc));

                    if (Match(TokenType.Comma)) continue;
                    break;
                }
            }

            // SQL OFFSET n ROWS [FETCH NEXT m ROWS ONLY]
            if (IsContextualKeyword("OFFSET") &&
                (Peek.Type == TokenType.NumberLiteral || Peek.Type == TokenType.Parameter || Peek.Type == TokenType.PositionalParameter))
            {
                Read(); // consume OFFSET
                stmt.Offset = ParseNonNegativeIntLiteral("Expected non-negative integer after OFFSET");
                if (!MatchContextualKeyword("ROWS"))
                {
                    MatchContextualKeyword("ROW");
                }

                if (MatchContextualKeyword("FETCH"))
                {
                    if (!MatchContextualKeyword("NEXT"))
                    {
                        ConsumeContextualKeyword("FIRST", "Expected NEXT or FIRST after FETCH");
                    }
                    stmt.Fetch = ParseNonNegativeIntLiteral("Expected row count after FETCH NEXT/FIRST");
                    if (!MatchContextualKeyword("ROWS"))
                    {
                        MatchContextualKeyword("ROW");
                    }
                    ConsumeContextualKeyword("ONLY", "Expected ONLY after FETCH ... ROWS");
                }
            }

            // LIMIT n [OFFSET m]
            if (Match(TokenType.Limit))
            {
                int limitVal = ParseNonNegativeIntLiteral("Expected integer after LIMIT");
                stmt.Top = stmt.Top.HasValue ? Math.Min(stmt.Top.Value, limitVal) : limitVal;

                if (IsContextualKeyword("OFFSET") && Peek.Type == TokenType.NumberLiteral)
                {
                    Read();
                    stmt.Offset = ParseNonNegativeIntLiteral("Expected non-negative integer after OFFSET");
                }
            }

            ParseQueryOption(stmt);
        }

        private void ParseQueryOption(SelectStatement stmt)
        {
            if (IsContextualKeyword("OPTION") && Peek.Type == TokenType.OpenParenthesis)
            {
                Read(); // OPTION
                Consume(TokenType.OpenParenthesis);
                while (true)
                {
                    if (MatchContextualKeyword("MAXRECURSION"))
                    {
                        stmt.MaxRecursion = ParseNonNegativeIntLiteral("Expected integer after MAXRECURSION");
                    }
                    else
                    {
                        throw new SqlSyntaxException($"Unsupported query OPTION '{Current.Text}'", Current.Line, Current.Column);
                    }
                    if (Match(TokenType.Comma)) continue;
                    break;
                }
                Consume(TokenType.CloseParenthesis, "Expected ')' after OPTION clause");
            }
        }

        private int ParseNonNegativeIntLiteral(string errorMessage)
        {
            var numToken = Consume(TokenType.NumberLiteral, errorMessage);
            if (!int.TryParse(numToken.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int val) || val < 0)
            {
                throw new SqlSyntaxException(errorMessage, numToken.Line, numToken.Column);
            }
            return val;
        }

        private SqlTableRef ParseTableRef()
        {
            if (Match(TokenType.OpenParenthesis))
            {
                var sub = (SelectStatement)ParseSelect();
                Consume(TokenType.CloseParenthesis, "Expected ')' after derived table subquery");
                string? derivedAlias = ParseOptionalTableAlias();
                return new SqlDerivedTableSource(sub, derivedAlias);
            }

            if (Current.Type == TokenType.StringLiteral)
            {
                var fileToken = Read();
                string format = InferFileFormat(fileToken.Text, fileToken.Line, fileToken.Column);
                string? fileAlias = ParseOptionalTableAlias();
                return new SqlFileTableSource(fileToken.Text, format, fileAlias);
            }

            if (Current.Type == TokenType.Identifier && Peek.Type == TokenType.OpenParenthesis &&
                (Current.Text.Equals("READ_PARQUET", StringComparison.OrdinalIgnoreCase) ||
                 Current.Text.Equals("READ_CSV", StringComparison.OrdinalIgnoreCase) ||
                 Current.Text.Equals("READ_IPC", StringComparison.OrdinalIgnoreCase)))
            {
                var fnTok = Read();
                Consume(TokenType.OpenParenthesis);
                var pathTok = Consume(TokenType.StringLiteral, $"Expected file path string literal inside {fnTok.Text}(...)");
                Consume(TokenType.CloseParenthesis, $"Expected ')' after {fnTok.Text} path");
                string format = fnTok.Text.ToUpperInvariant() switch
                {
                    "READ_PARQUET" => "PARQUET",
                    "READ_CSV" => "CSV",
                    _ => "IPC"
                };
                string? fnAlias = ParseOptionalTableAlias();
                return new SqlFileTableSource(pathTok.Text, format, fnAlias);
            }

            string tableName = Consume(TokenType.Identifier, "Expected table name in FROM clause").Text;
            while (Match(TokenType.Dot))
            {
                tableName += "." + Consume(TokenType.Identifier, "Expected identifier after '.'").Text;
            }

            string? alias = ParseOptionalTableAlias();
            return new SqlTableSource(tableName, alias);
        }

        private string? ParseOptionalTableAlias()
        {
            if (Match(TokenType.As))
            {
                return Consume(TokenType.Identifier, "Expected table alias").Text;
            }
            if (Current.Type == TokenType.Identifier && !IsTrailingSelectClauseBoundary())
            {
                return Consume(TokenType.Identifier).Text;
            }
            return null;
        }

        private static string InferFileFormat(string filePath, int line, int column)
        {
            string ext = System.IO.Path.GetExtension(filePath);
            if (ext.Equals(".parquet", StringComparison.OrdinalIgnoreCase)) return "PARQUET";
            if (ext.Equals(".csv", StringComparison.OrdinalIgnoreCase)) return "CSV";
            if (ext.Equals(".ipc", StringComparison.OrdinalIgnoreCase) || ext.Equals(".arrow", StringComparison.OrdinalIgnoreCase)) return "IPC";
            throw new SqlSyntaxException(
                $"Unsupported direct file format '{ext}' for path '{filePath}'. Supported extensions: .parquet, .csv, .ipc.",
                line,
                column);
        }
    }
}
