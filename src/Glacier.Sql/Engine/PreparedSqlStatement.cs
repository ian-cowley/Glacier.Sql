using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Glacier.Sql.Diagnostics;
using Glacier.Sql.Parser;

namespace Glacier.Sql.Engine
{
    public sealed class PreparedSqlStatement
    {
        private readonly SqlEngine _engine;

        public string SqlText { get; }
        public SqlStatement Statement { get; }
        public IReadOnlyList<string> ParameterNames { get; }
        public int PositionalParameterCount { get; }

        internal PreparedSqlStatement(
            SqlEngine engine,
            string sqlText,
            SqlStatement statement,
            IReadOnlyList<string> parameterNames,
            int positionalParameterCount)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            SqlText = sqlText ?? throw new ArgumentNullException(nameof(sqlText));
            Statement = statement ?? throw new ArgumentNullException(nameof(statement));
            ParameterNames = parameterNames;
            PositionalParameterCount = positionalParameterCount;
        }

        public async Task<ExecuteResult> ExecuteAsync(
            ExecutionContext context,
            IReadOnlyDictionary<string, object?>? parameters = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));

            try
            {
                var bound = SqlParameterBinder.Bind(Statement, parameters);
                return await _engine.ExecuteStatementAsync(bound, context, sqlText: SqlText).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GlacierSqlDiagnostics.LogError($"Prepared SQL execution error: {ex.Message}", ex);
                return ExecuteResult.Error($"Execution Error: {ex.Message}");
            }
        }

        public async Task<ExecuteResult> ExecuteAsync(
            ExecutionContext context,
            params object?[] positionalParameters)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));

            try
            {
                var bound = SqlParameterBinder.Bind(Statement, positionalParameters);
                return await _engine.ExecuteStatementAsync(bound, context, sqlText: SqlText).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GlacierSqlDiagnostics.LogError($"Prepared SQL execution error: {ex.Message}", ex);
                return ExecuteResult.Error($"Execution Error: {ex.Message}");
            }
        }
    }
}
