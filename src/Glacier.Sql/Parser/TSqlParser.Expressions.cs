using System;
using System.Collections.Generic;
using System.Globalization;

namespace Glacier.Sql.Parser
{
    public partial class TSqlParser
    {
        // Pratt Parsing Precedence Levels
        private static readonly Dictionary<TokenType, int> InfixPrecedences = new()
        {
            { TokenType.Or, 1 },
            { TokenType.And, 2 },
            { TokenType.Equal, 3 },
            { TokenType.NotEqual, 3 },
            { TokenType.GreaterThan, 3 },
            { TokenType.LessThan, 3 },
            { TokenType.GreaterOrEqual, 3 },
            { TokenType.LessOrEqual, 3 },
            { TokenType.Is, 3 },
            { TokenType.In, 3 },
            { TokenType.Between, 3 },
            { TokenType.Like, 3 },
            { TokenType.Plus, 4 },
            { TokenType.Minus, 4 },
            { TokenType.Star, 5 },
            { TokenType.Divide, 5 },
            { TokenType.Modulo, 5 }
        };

        private int GetInfixPrecedence()
        {
            if (Current.Type == TokenType.Not &&
                (Peek.Type == TokenType.In || Peek.Type == TokenType.Between || Peek.Type == TokenType.Like))
            {
                return 3;
            }
            if (InfixPrecedences.TryGetValue(Current.Type, out int precedence))
            {
                return precedence;
            }
            return 0;
        }

        public SqlExpression ParseExpression(int precedence)
        {
            EnterRecursion();
            try
            {
                var left = ParsePrefixExpression();

                while (precedence < GetInfixPrecedence())
                {
                    left = ParseInfixExpression(left);
                }

                return left;
            }
            finally
            {
                ExitRecursion();
            }
        }

        private SqlExpression ParsePrefixExpression()
        {
            var token = Read();

            switch (token.Type)
            {
                case TokenType.Null:
                    return new SqlLiteral(null);

                case TokenType.BooleanLiteral:
                    return new SqlLiteral(token.Text.Equals("TRUE", StringComparison.OrdinalIgnoreCase));

                case TokenType.NumberLiteral:
                    if (token.Text.Contains('.'))
                    {
                        return new SqlLiteral(double.Parse(token.Text, CultureInfo.InvariantCulture));
                    }
                    if (long.TryParse(token.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longVal))
                    {
                        if (longVal >= int.MinValue && longVal <= int.MaxValue)
                        {
                            return new SqlLiteral((int)longVal);
                        }
                        return new SqlLiteral(longVal);
                    }
                    return new SqlLiteral(double.Parse(token.Text, CultureInfo.InvariantCulture));

                case TokenType.StringLiteral:
                    return new SqlLiteral(token.Text);

                case TokenType.Parameter:
                    return new SqlParameterExpression(token.Text);

                case TokenType.PositionalParameter:
                    return new SqlParameterExpression($"?{_nextPositionalParamIndex}", _nextPositionalParamIndex++);

                case TokenType.Star:
                    return new SqlStarRef(null);

                case TokenType.Case:
                    return ParseCaseExpression();

                case TokenType.Cast:
                    return ParseCastExpression(tryCast: false);

                case TokenType.TryCast:
                    return ParseCastExpression(tryCast: true);

                case TokenType.Identifier:
                    if (Current.Type == TokenType.OpenParenthesis)
                    {
                        Consume(TokenType.OpenParenthesis);
                        var args = new List<SqlExpression>();
                        if (Current.Type != TokenType.CloseParenthesis)
                        {
                            while (true)
                            {
                                args.Add(ParseExpression(0));
                                if (Match(TokenType.Comma)) continue;
                                break;
                            }
                        }
                        Consume(TokenType.CloseParenthesis, "Expected ')' at end of function arguments");
                        var fnCall = new SqlFunctionCall(token.Text, args);
                        if (Match(TokenType.Over))
                        {
                            var spec = ParseWindowSpec();
                            return new SqlWindowExpression(fnCall, spec);
                        }
                        return fnCall;
                    }

                    if (Match(TokenType.Dot))
                    {
                        if (Match(TokenType.Star))
                        {
                            return new SqlStarRef(token.Text);
                        }
                        var colName = Consume(TokenType.Identifier, "Expected column identifier after dot").Text;
                        return new SqlColumnRef(colName, token.Text);
                    }
                    return new SqlColumnRef(token.Text);

                case TokenType.OpenParenthesis:
                    if (Current.Type == TokenType.Select || Current.Type == TokenType.With)
                    {
                        var sub = (SelectStatement)ParseSelect();
                        Consume(TokenType.CloseParenthesis);
                        return new SqlSubqueryExpression(sub);
                    }
                    var expr = ParseExpression(0);
                    Consume(TokenType.CloseParenthesis, "Expected ')' after nested expression");
                    return expr;

                case TokenType.Exists:
                    Consume(TokenType.OpenParenthesis, "Expected '(' after EXISTS");
                    var existsSub = (SelectStatement)ParseSelect();
                    Consume(TokenType.CloseParenthesis, "Expected ')' after EXISTS subquery");
                    return new SqlExistsExpression(existsSub);

                case TokenType.Plus:
                    var plusOperand = ParseExpression(6);
                    if (plusOperand is SqlLiteral plusLit && plusLit.Value is int or long or double)
                    {
                        return plusLit;
                    }
                    return new SqlUnaryExpression("+", plusOperand);

                case TokenType.Minus:
                    var operand = ParseExpression(6);
                    if (operand is SqlLiteral minusLit)
                    {
                        if (minusLit.Value is int mi)
                        {
                            long negInt = -(long)mi;
                            return new SqlLiteral(negInt >= int.MinValue && negInt <= int.MaxValue ? (object)(int)negInt : negInt);
                        }
                        if (minusLit.Value is long ml)
                        {
                            if (ml == 2147483648L)
                            {
                                return new SqlLiteral(int.MinValue);
                            }
                            if (ml != long.MinValue)
                            {
                                long negLong = -ml;
                                return new SqlLiteral(negLong >= int.MinValue && negLong <= int.MaxValue ? (object)(int)negLong : negLong);
                            }
                            return new SqlLiteral(-(double)ml);
                        }
                        if (minusLit.Value is double md)
                        {
                            return new SqlLiteral(-md);
                        }
                    }
                    return new SqlUnaryExpression("-", operand);

                case TokenType.Not:
                    var logOperand = ParseExpression(2);
                    return new SqlUnaryExpression("NOT", logOperand);

                default:
                    throw new SqlSyntaxException($"Unexpected token '{token.Text}' in expression at line {token.Line}, col {token.Column}", token.Line, token.Column);
            }
        }

        private SqlExpression ParseInfixExpression(SqlExpression left)
        {
            var opToken = Read();
            bool isNegated = false;

            if (opToken.Type == TokenType.Not)
            {
                if (Current.Type == TokenType.In)
                {
                    Consume(TokenType.In);
                    opToken = new Token(TokenType.In, "IN", opToken.Line, opToken.Column);
                    isNegated = true;
                }
                else if (Current.Type == TokenType.Between)
                {
                    Consume(TokenType.Between);
                    opToken = new Token(TokenType.Between, "BETWEEN", opToken.Line, opToken.Column);
                    isNegated = true;
                }
                else if (Current.Type == TokenType.Like)
                {
                    Consume(TokenType.Like);
                    opToken = new Token(TokenType.Like, "LIKE", opToken.Line, opToken.Column);
                    isNegated = true;
                }
                else
                {
                    throw new SqlSyntaxException($"Expected IN, BETWEEN, or LIKE after NOT at line {Current.Line}, col {Current.Column}", Current.Line, Current.Column);
                }
            }

            if (opToken.Type == TokenType.Between)
            {
                var low = ParseExpression(3);
                Consume(TokenType.And, "Expected AND in BETWEEN expression");
                var high = ParseExpression(3);
                return new SqlBetweenExpression(left, low, high, isNegated);
            }

            if (opToken.Type == TokenType.Like)
            {
                var pattern = ParseExpression(3);
                char? escapeChar = null;
                if (MatchContextualKeyword("ESCAPE"))
                {
                    var escToken = Consume(TokenType.StringLiteral, "Expected single-character string literal after ESCAPE");
                    if (escToken.Text.Length != 1)
                    {
                        throw new SqlSyntaxException("ESCAPE string must be a single character.", escToken.Line, escToken.Column);
                    }
                    escapeChar = escToken.Text[0];
                }
                return new SqlLikeExpression(left, pattern, escapeChar, isNegated);
            }

            if (opToken.Type == TokenType.In)
            {
                Consume(TokenType.OpenParenthesis, "Expected '(' after IN");
                SqlExpression inExpr;
                if (Current.Type == TokenType.Select || Current.Type == TokenType.With)
                {
                    var sub = (SelectStatement)ParseSelect();
                    Consume(TokenType.CloseParenthesis);
                    inExpr = new SqlInSubqueryExpression(left, sub);
                }
                else
                {
                    var list = new List<SqlExpression>();
                    while (true)
                    {
                        list.Add(ParseExpression(0));
                        if (Match(TokenType.Comma)) continue;
                        break;
                    }
                    Consume(TokenType.CloseParenthesis);
                    inExpr = new SqlInListExpression(left, list);
                }

                return isNegated ? new SqlUnaryExpression("NOT", inExpr) : inExpr;
            }

            int prec = InfixPrecedences[opToken.Type];
            string opStr = opToken.Text;

            if (opToken.Type == TokenType.Is && Match(TokenType.Not))
            {
                opStr = "IS NOT";
            }

            var right = ParseExpression(prec);
            return new SqlBinaryExpression(left, opStr, right);
        }

        private SqlExpression ParseCaseExpression()
        {
            SqlExpression? inputExpr = null;
            if (Current.Type != TokenType.When)
            {
                inputExpr = ParseExpression(0);
            }

            var whens = new List<SqlCaseWhen>();
            while (Match(TokenType.When))
            {
                var cond = ParseExpression(0);
                Consume(TokenType.Then, "Expected THEN after WHEN condition in CASE expression");
                var res = ParseExpression(0);
                whens.Add(new SqlCaseWhen(cond, res));
            }

            if (whens.Count == 0)
            {
                throw new SqlSyntaxException("CASE expression requires at least one WHEN ... THEN clause.", Current.Line, Current.Column);
            }

            SqlExpression? elseExpr = null;
            if (Match(TokenType.Else))
            {
                elseExpr = ParseExpression(0);
            }

            Consume(TokenType.End, "Expected END to close CASE expression");
            return new SqlCaseExpression(inputExpr, whens, elseExpr);
        }

        private SqlExpression ParseCastExpression(bool tryCast)
        {
            Consume(TokenType.OpenParenthesis, $"Expected '(' after {(tryCast ? "TRY_CAST" : "CAST")}");
            var inner = ParseExpression(0);
            Consume(TokenType.As, $"Expected AS in {(tryCast ? "TRY_CAST" : "CAST")} expression");
            string targetType = ParseColumnDataType(tryCast ? "TRY_CAST" : "CAST");
            Consume(TokenType.CloseParenthesis, $"Expected ')' to close {(tryCast ? "TRY_CAST" : "CAST")}");
            return new SqlCastExpression(inner, targetType, tryCast);
        }

        private SqlWindowSpec ParseWindowSpec()
        {
            Consume(TokenType.OpenParenthesis, "Expected '(' after OVER");
            var partitionBy = new List<SqlExpression>();
            var orderBy = new List<SqlOrderBy>();
            SqlWindowFrame? frame = null;

            if (Match(TokenType.Partition))
            {
                Consume(TokenType.By, "Expected BY after PARTITION");
                while (true)
                {
                    partitionBy.Add(ParseExpression(0));
                    if (Match(TokenType.Comma)) continue;
                    break;
                }
            }

            if (Match(TokenType.Order))
            {
                Consume(TokenType.By, "Expected BY after ORDER in OVER clause");
                while (true)
                {
                    var expr = ParseExpression(0);
                    bool desc = false;
                    if (Match(TokenType.Desc)) desc = true;
                    else if (Match(TokenType.Asc)) desc = false;
                    orderBy.Add(new SqlOrderBy(expr, desc));
                    if (Match(TokenType.Comma)) continue;
                    break;
                }
            }

            WindowFrameUnit? frameUnit = null;
            if (MatchContextualKeyword("ROWS")) frameUnit = WindowFrameUnit.Rows;
            else if (MatchContextualKeyword("RANGE")) frameUnit = WindowFrameUnit.Range;

            if (frameUnit.HasValue)
            {
                WindowFrameBound startBound;
                WindowFrameBound endBound;
                if (Match(TokenType.Between))
                {
                    startBound = ParseWindowFrameBound();
                    Consume(TokenType.And, "Expected AND between window frame bounds");
                    endBound = ParseWindowFrameBound();
                }
                else
                {
                    startBound = ParseWindowFrameBound();
                    endBound = new WindowFrameBound(WindowFrameBoundKind.CurrentRow);
                }
                frame = new SqlWindowFrame(frameUnit.Value, startBound, endBound);
            }

            Consume(TokenType.CloseParenthesis, "Expected ')' to close OVER clause");
            return new SqlWindowSpec(partitionBy, orderBy, frame);
        }

        private WindowFrameBound ParseWindowFrameBound()
        {
            if (MatchContextualKeyword("UNBOUNDED"))
            {
                if (MatchContextualKeyword("PRECEDING"))
                {
                    return new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding);
                }
                if (MatchContextualKeyword("FOLLOWING"))
                {
                    return new WindowFrameBound(WindowFrameBoundKind.UnboundedFollowing);
                }
                throw new SqlSyntaxException("Expected PRECEDING or FOLLOWING after UNBOUNDED", Current.Line, Current.Column);
            }

            if (MatchContextualKeyword("CURRENT"))
            {
                ConsumeContextualKeyword("ROW", "Expected ROW after CURRENT in window frame");
                return new WindowFrameBound(WindowFrameBoundKind.CurrentRow);
            }

            var offsetExpr = ParseExpression(0);
            if (MatchContextualKeyword("PRECEDING"))
            {
                return new WindowFrameBound(WindowFrameBoundKind.Preceding, offsetExpr);
            }
            if (MatchContextualKeyword("FOLLOWING"))
            {
                return new WindowFrameBound(WindowFrameBoundKind.Following, offsetExpr);
            }

            throw new SqlSyntaxException("Expected PRECEDING or FOLLOWING after window frame offset", Current.Line, Current.Column);
        }
    }
}
