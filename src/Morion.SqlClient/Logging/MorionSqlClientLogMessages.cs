using System;
using Microsoft.Extensions.Logging;

#nullable enable

namespace Morion.SqlClient.Internal
{
    internal static partial class MorionSqlClientLogMessages
    {
        [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "Command BeginExecute: ObjectId={ObjectId}, DataSource={DataSource}, Database={Database}, ConnectionId={ConnectionId}, CommandText={CommandText}")]
        internal static partial void BeginExecute(ILogger logger, int objectId, string dataSource, string database, string commandText, string connectionId);

        [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "Command EndExecute: ObjectId={ObjectId}, CompositeState={CompositeState}, SqlError={SqlErrorNumber}, ConnectionId={ConnectionId}")]
        internal static partial void EndExecute(ILogger logger, int objectId, int compositeState, int sqlErrorNumber, string connectionId);

        [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Trace: {Message}")]
        internal static partial void Trace(ILogger logger, string message);

        [LoggerMessage(EventId = 4, Level = LogLevel.Trace, Message = "ScopeEnter: {Message}")]
        internal static partial void ScopeEnter(ILogger logger, string message);

        [LoggerMessage(EventId = 5, Level = LogLevel.Trace, Message = "ScopeLeave: {Message}")]
        internal static partial void ScopeLeave(ILogger logger, string message);

        [LoggerMessage(EventId = 9, Level = LogLevel.Trace, Message = "PoolerScopeEnter: {Message}")]
        internal static partial void PoolerScopeEnter(ILogger logger, string message);

        [LoggerMessage(EventId = 10, Level = LogLevel.Trace, Message = "PoolerScopeLeave: {Message}")]
        internal static partial void PoolerScopeLeave(ILogger logger, string message);

        [LoggerMessage(EventId = 11, Level = LogLevel.Debug, Message = "Pooler: {Message}")]
        internal static partial void PoolerTrace(ILogger logger, string message);

        [LoggerMessage(EventId = 12, Level = LogLevel.Trace, Message = "Advanced: {Message}")]
        internal static partial void AdvancedTrace(ILogger logger, string message);

        [LoggerMessage(EventId = 15, Level = LogLevel.Trace, Message = "AdvancedBin: {Message}")]
        internal static partial void AdvancedTraceBin(ILogger logger, string message);

        [LoggerMessage(EventId = 16, Level = LogLevel.Error, Message = "AdvancedError: {Message}")]
        internal static partial void AdvancedTraceError(ILogger logger, string message);

        [LoggerMessage(EventId = 17, Level = LogLevel.Debug, Message = "Correlation: {Message}")]
        internal static partial void CorrelationTrace(ILogger logger, string message);

        [LoggerMessage(EventId = 18, Level = LogLevel.Trace, Message = "StateDump: {Message}")]
        internal static partial void StateDump(ILogger logger, string message);

        [LoggerMessage(EventId = 19, Level = LogLevel.Debug, Message = "SNI: {Message}")]
        internal static partial void SniTrace(ILogger logger, string message);

        [LoggerMessage(EventId = 20, Level = LogLevel.Trace, Message = "SNIScopeEnter: {Message}")]
        internal static partial void SniScopeEnter(ILogger logger, string message);

        [LoggerMessage(EventId = 21, Level = LogLevel.Trace, Message = "SNIScopeLeave: {Message}")]
        internal static partial void SniScopeLeave(ILogger logger, string message);
    }
}
