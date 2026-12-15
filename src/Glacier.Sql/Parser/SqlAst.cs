using System;
using System.Collections.Generic;

namespace Glacier.Sql.Parser
{
    public abstract class SqlNode { }

    public abstract class SqlStatement : SqlNode { }

    public class CreateTableStatement : SqlStatement
    {
        public string TableName { get; }
        public List<ColumnDefinition> Columns { get; }

        public CreateTableStatement(string tableName, List<ColumnDefinition> columns)
        {
            TableName = tableName;
            Columns = columns;
        }
    }

    public class ColumnDefinition : SqlNode
    {
        public string Name { get; }
        public string DataType { get; }
        public bool IsNullable { get; }
        public bool IsPrimaryKey { get; }
        public bool IsUnique { get; }
        public string? CheckExpression { get; }

        public ColumnDefinition(string name, string dataType, bool isNullable = true, bool isPrimaryKey = false, bool isUnique = false, string? checkExpression = null)
        {
            Name = name;
            DataType = dataType;
            IsNullable = isNullable;
            IsPrimaryKey = isPrimaryKey;
            IsUnique = isUnique;
            CheckExpression = checkExpression;
        }
    }

    public class DropTableStatement : SqlStatement
    {
        public string TableName { get; }

        public DropTableStatement(string tableName)
        {
            TableName = tableName;
        }
    }

    public class DropTriggerStatement : SqlStatement
    {
        public string TriggerName { get; }

        public DropTriggerStatement(string triggerName)
        {
            TriggerName = triggerName;
        }
    }

    public class InsertStatement : SqlStatement
    {
        public string TableName { get; }
        public List<string>? Columns { get; }
        public List<SqlExpression> Values { get; }
        public List<List<SqlExpression>> Rows { get; }

        public InsertStatement(string tableName, List<string>? columns, List<SqlExpression> values)
        {
            TableName = tableName;
            Columns = columns;
            Values = values;
            Rows = new List<List<SqlExpression>> { values };
        }

        public InsertStatement(string tableName, List<string>? columns, List<List<SqlExpression>> rows)
        {
            TableName = tableName;
            Columns = columns;
            Rows = rows ?? throw new ArgumentNullException(nameof(rows));
            Values = rows.Count > 0 ? rows[0] : new List<SqlExpression>();
        }
    }

    public enum SetOperationKind
    {
        Union,
        UnionAll,
        Intersect,
        Except
    }

    public class CteDefinition : SqlNode
    {
        public string Name { get; }
        public List<string>? ColumnNames { get; }
        public SelectStatement Query { get; }
        public bool IsRecursive { get; }

        public CteDefinition(string name, List<string>? columnNames, SelectStatement query, bool isRecursive = false)
        {
            Name = name;
            ColumnNames = columnNames;
            Query = query;
            IsRecursive = isRecursive;
        }
    }

    public class SetOperationClause : SqlNode
    {
        public SetOperationKind Kind { get; }
        public SelectStatement Right { get; }

        public SetOperationClause(SetOperationKind kind, SelectStatement right)
        {
            Kind = kind;
            Right = right;
        }
    }

    public class SelectStatement : SqlStatement
    {
        public List<CteDefinition> WithCtes { get; } = new();
        public int? MaxRecursion { get; set; }
        public bool IsDistinct { get; set; }
        public int? Top { get; set; }
        public List<SelectItem> Projections { get; } = new();
        public SqlTableRef? From { get; set; }
        public List<SqlJoin> Joins { get; } = new();
        public SqlExpression? Where { get; set; }
        public List<SqlExpression> GroupBy { get; } = new();
        public SqlExpression? Having { get; set; }
        public List<SqlOrderBy> OrderBy { get; } = new();
        public int? Offset { get; set; }
        public int? Fetch { get; set; }
        public List<SetOperationClause> SetOperations { get; } = new();

        public SelectStatement() { }
    }

    public class DeleteStatement : SqlStatement
    {
        public string TableName { get; }
        public SqlExpression? Where { get; }

        public DeleteStatement(string tableName, SqlExpression? where = null)
        {
            TableName = tableName;
            Where = where;
        }
    }

    public class UpdateAssignment : SqlNode
    {
        public string ColumnName { get; }
        public SqlExpression Expression { get; }

        public UpdateAssignment(string columnName, SqlExpression expression)
        {
            ColumnName = columnName;
            Expression = expression;
        }
    }

    public class UpdateStatement : SqlStatement
    {
        public string TableName { get; }
        public List<UpdateAssignment> Assignments { get; }
        public SqlExpression? Where { get; }

        public UpdateStatement(string tableName, List<UpdateAssignment> assignments, SqlExpression? where = null)
        {
            TableName = tableName;
            Assignments = assignments;
            Where = where;
        }
    }

    public class BeginTransactionStatement : SqlStatement { }
    public class CommitTransactionStatement : SqlStatement { }
    public class RollbackTransactionStatement : SqlStatement { }

    public class CreateTriggerStatement : SqlStatement
    {
        public string TriggerName { get; }
        public string TableName { get; }
        public string EventType { get; } // "INSERT", "UPDATE", "DELETE"
        public string Timing { get; } // "AFTER" or "INSTEAD OF"
        public string ActionSql { get; }

        public CreateTriggerStatement(string triggerName, string tableName, string eventType, string timing, string actionSql)
        {
            TriggerName = triggerName;
            TableName = tableName;
            EventType = eventType;
            Timing = timing;
            ActionSql = actionSql;
        }
    }

    public class InsertSelectStatement : SqlStatement
    {
        public string TableName { get; }
        public List<string>? Columns { get; }
        public SelectStatement SelectQuery { get; }

        public InsertSelectStatement(string tableName, List<string>? columns, SelectStatement selectQuery)
        {
            TableName = tableName;
            Columns = columns;
            SelectQuery = selectQuery;
        }
    }

    public abstract class SqlTableRef : SqlNode { }

    public class SqlTableSource : SqlTableRef
    {
        public string TableName { get; }
        public string? Alias { get; }

        public SqlTableSource(string tableName, string? alias = null)
        {
            TableName = tableName;
            Alias = alias;
        }
    }

    public class SqlDerivedTableSource : SqlTableRef
    {
        public SelectStatement Subquery { get; }
        public string? Alias { get; }

        public SqlDerivedTableSource(SelectStatement subquery, string? alias = null)
        {
            Subquery = subquery ?? throw new ArgumentNullException(nameof(subquery));
            Alias = alias;
        }
    }

    public class SqlFileTableSource : SqlTableRef
    {
        public string FilePath { get; }
        public string Format { get; } // "PARQUET", "CSV", "IPC"
        public string? Alias { get; }

        public SqlFileTableSource(string filePath, string format, string? alias = null)
        {
            FilePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
            Format = format ?? throw new ArgumentNullException(nameof(format));
            Alias = alias;
        }
    }

    public class SqlJoin : SqlNode
    {
        public SqlTableRef Table { get; }
        public string JoinType { get; } // "INNER", "LEFT", "RIGHT", "FULL", "CROSS"
        public SqlExpression? On { get; set; }

        public SqlJoin(SqlTableRef table, string joinType, SqlExpression? on = null)
        {
            Table = table;
            JoinType = joinType;
            On = on;
        }
    }

    public class SelectItem : SqlNode
    {
        public SqlExpression Expression { get; }
        public string? Alias { get; }

        public SelectItem(SqlExpression expression, string? alias = null)
        {
            Expression = expression;
            Alias = alias;
        }
    }

    public class SqlOrderBy : SqlNode
    {
        public SqlExpression Expression { get; }
        public bool Descending { get; }

        public SqlOrderBy(SqlExpression expression, bool descending = false)
        {
            Expression = expression;
            Descending = descending;
        }
    }

    // Expressions
    public abstract class SqlExpression : SqlNode { }

    public class SqlColumnRef : SqlExpression
    {
        public string? Prefix { get; } // e.g. "t1" in "t1.col"
        public string ColumnName { get; }

        public SqlColumnRef(string columnName, string? prefix = null)
        {
            ColumnName = columnName;
            Prefix = prefix;
        }

        public override string ToString() => Prefix != null ? $"{Prefix}.{ColumnName}" : ColumnName;
    }

    public class SqlStarRef : SqlExpression
    {
        public string? Prefix { get; }

        public SqlStarRef(string? prefix = null)
        {
            Prefix = prefix;
        }

        public override string ToString() => Prefix != null ? $"{Prefix}.*" : "*";
    }

    public class SqlLiteral : SqlExpression
    {
        public object? Value { get; }

        public SqlLiteral(object? value)
        {
            Value = value;
        }

        public override string ToString() => Value?.ToString() ?? "NULL";
    }

    public class SqlBinaryExpression : SqlExpression
    {
        public SqlExpression Left { get; }
        public string Operator { get; } // "+", "-", "*", "/", "=", "<>", ">", "<", ">=", "<=", "AND", "OR", "IS", "IS NOT"
        public SqlExpression Right { get; }

        public SqlBinaryExpression(SqlExpression left, string op, SqlExpression right)
        {
            Left = left;
            Operator = op;
            Right = right;
        }

        public override string ToString() => $"({Left} {Operator} {Right})";
    }

    public class SqlUnaryExpression : SqlExpression
    {
        public string Operator { get; } // "NOT", "-"
        public SqlExpression Operand { get; }

        public SqlUnaryExpression(string op, SqlExpression operand)
        {
            Operator = op;
            Operand = operand;
        }

        public override string ToString() => $"({Operator} {Operand})";
    }

    public class SqlFunctionCall : SqlExpression
    {
        public string FunctionName { get; }
        public List<SqlExpression> Arguments { get; }

        public SqlFunctionCall(string functionName, List<SqlExpression> arguments)
        {
            FunctionName = functionName;
            Arguments = arguments;
        }

        public override string ToString() => $"{FunctionName}({string.Join(", ", Arguments)})";
    }

    public class AlterTableStatement : SqlStatement
    {
        public string TableName { get; }
        public string AlterAction { get; } // "ADD" or "DROP"
        public string? ColumnName { get; }
        public string? DataType { get; } // null if DROP
        public ColumnDefinition? ColumnDef { get; }

        public AlterTableStatement(string tableName, string alterAction, string? columnName, string? dataType, ColumnDefinition? columnDef = null)
        {
            TableName = tableName;
            AlterAction = alterAction;
            ColumnName = columnName;
            DataType = dataType;
            ColumnDef = columnDef;
        }
    }

    public class CreateViewStatement : SqlStatement
    {
        public string ViewName { get; }
        public SelectStatement SelectQuery { get; }
        public string DefinitionSql { get; }

        public CreateViewStatement(string viewName, SelectStatement selectQuery, string definitionSql)
        {
            ViewName = viewName;
            SelectQuery = selectQuery;
            DefinitionSql = definitionSql;
        }
    }

    public class DropViewStatement : SqlStatement
    {
        public string ViewName { get; }

        public DropViewStatement(string viewName)
        {
            ViewName = viewName;
        }
    }

    public class SqlSubqueryExpression : SqlExpression
    {
        public SelectStatement SelectQuery { get; }

        public SqlSubqueryExpression(SelectStatement selectQuery)
        {
            SelectQuery = selectQuery;
        }

        public override string ToString() => $"(SELECT ...)";
    }

    public class SqlExistsExpression : SqlExpression
    {
        public SelectStatement SelectQuery { get; }

        public SqlExistsExpression(SelectStatement selectQuery)
        {
            SelectQuery = selectQuery;
        }

        public override string ToString() => $"EXISTS (SELECT ...)";
    }

    public class SqlInSubqueryExpression : SqlExpression
    {
        public SqlExpression Left { get; }
        public SelectStatement Subquery { get; }

        public SqlInSubqueryExpression(SqlExpression left, SelectStatement subquery)
        {
            Left = left;
            Subquery = subquery;
        }

        public override string ToString() => $"{Left} IN (SELECT ...)";
    }

    public class SqlInListExpression : SqlExpression
    {
        public SqlExpression Left { get; }
        public List<SqlExpression> List { get; }

        public SqlInListExpression(SqlExpression left, List<SqlExpression> list)
        {
            Left = left;
            List = list;
        }

        public override string ToString() => $"{Left} IN ({string.Join(", ", List)})";
    }

    public class SqlCaseWhen : SqlNode
    {
        public SqlExpression Condition { get; }
        public SqlExpression Result { get; }

        public SqlCaseWhen(SqlExpression condition, SqlExpression result)
        {
            Condition = condition;
            Result = result;
        }
    }

    public class SqlCaseExpression : SqlExpression
    {
        public SqlExpression? InputExpression { get; }
        public List<SqlCaseWhen> WhenClauses { get; }
        public SqlExpression? ElseExpression { get; }

        public SqlCaseExpression(SqlExpression? inputExpression, List<SqlCaseWhen> whenClauses, SqlExpression? elseExpression = null)
        {
            InputExpression = inputExpression;
            WhenClauses = whenClauses ?? throw new ArgumentNullException(nameof(whenClauses));
            ElseExpression = elseExpression;
        }

        public override string ToString() => "CASE ... END";
    }

    public class SqlCastExpression : SqlExpression
    {
        public SqlExpression Expression { get; }
        public string TargetType { get; }
        public bool TryCast { get; }

        public SqlCastExpression(SqlExpression expression, string targetType, bool tryCast = false)
        {
            Expression = expression;
            TargetType = targetType;
            TryCast = tryCast;
        }

        public override string ToString() => $"{(TryCast ? "TRY_CAST" : "CAST")}({Expression} AS {TargetType})";
    }

    public class SqlBetweenExpression : SqlExpression
    {
        public SqlExpression Expression { get; }
        public SqlExpression Low { get; }
        public SqlExpression High { get; }
        public bool Negated { get; }

        public SqlBetweenExpression(SqlExpression expression, SqlExpression low, SqlExpression high, bool negated = false)
        {
            Expression = expression;
            Low = low;
            High = high;
            Negated = negated;
        }

        public override string ToString() => $"{Expression} {(Negated ? "NOT BETWEEN" : "BETWEEN")} {Low} AND {High}";
    }

    public class SqlLikeExpression : SqlExpression
    {
        public SqlExpression Expression { get; }
        public SqlExpression Pattern { get; }
        public char? EscapeChar { get; }
        public bool Negated { get; }

        public SqlLikeExpression(SqlExpression expression, SqlExpression pattern, char? escapeChar = null, bool negated = false)
        {
            Expression = expression;
            Pattern = pattern;
            EscapeChar = escapeChar;
            Negated = negated;
        }

        public override string ToString() => $"{Expression} {(Negated ? "NOT LIKE" : "LIKE")} {Pattern}";
    }

    public class SqlParameterExpression : SqlExpression
    {
        public string Name { get; }
        public int? PositionalIndex { get; }

        public SqlParameterExpression(string name, int? positionalIndex = null)
        {
            Name = name;
            PositionalIndex = positionalIndex;
        }

        public override string ToString() => Name;
    }

    public enum WindowFrameUnit
    {
        Rows,
        Range
    }

    public enum WindowFrameBoundKind
    {
        UnboundedPreceding,
        Preceding,
        CurrentRow,
        Following,
        UnboundedFollowing
    }

    public class WindowFrameBound : SqlNode
    {
        public WindowFrameBoundKind Kind { get; }
        public SqlExpression? Offset { get; }

        public WindowFrameBound(WindowFrameBoundKind kind, SqlExpression? offset = null)
        {
            Kind = kind;
            Offset = offset;
        }
    }

    public class SqlWindowFrame : SqlNode
    {
        public WindowFrameUnit Unit { get; }
        public WindowFrameBound Start { get; }
        public WindowFrameBound End { get; }

        public SqlWindowFrame(WindowFrameUnit unit, WindowFrameBound start, WindowFrameBound end)
        {
            Unit = unit;
            Start = start;
            End = end;
        }
    }

    public class SqlWindowSpec : SqlNode
    {
        public List<SqlExpression> PartitionBy { get; }
        public List<SqlOrderBy> OrderBy { get; }
        public SqlWindowFrame? Frame { get; }

        public SqlWindowSpec(List<SqlExpression> partitionBy, List<SqlOrderBy> orderBy, SqlWindowFrame? frame = null)
        {
            PartitionBy = partitionBy;
            OrderBy = orderBy;
            Frame = frame;
        }
    }

    public class SqlWindowExpression : SqlExpression
    {
        public SqlFunctionCall Function { get; }
        public SqlWindowSpec Over { get; }

        public SqlWindowExpression(SqlFunctionCall function, SqlWindowSpec over)
        {
            Function = function;
            Over = over;
        }

        public override string ToString() => $"{Function} OVER (...)";
    }
}
