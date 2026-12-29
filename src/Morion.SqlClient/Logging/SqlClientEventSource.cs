// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses file to you under the MIT license.

using System;
using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using Morion.SqlClient;
using Morion.SqlClient.Internal;

namespace Microsoft.Data.SqlClient.Internal
{
    internal sealed class SqlClientEventSource
    {
        internal static readonly SqlClientEventSource Log = new();

        private const string NullStr = "null";
        private static long s_nextScopeId;
        private static long s_nextPoolerScopeId;
        private static long s_nextSniScopeId;

        private SqlClientEventSource() { }

        private static ILogger CurrentLogger => MorionSqlClientLogging.Logger;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsExecutionTraceEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsTraceEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsScopeEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsPoolerTraceEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsPoolerScopeEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsAdvancedTraceOn() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsAdvancedTraceBinOn() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsCorrelationEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsStateDumpEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSNITraceEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Debug);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsSNIScopeEnabled() => MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Trace);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsNotificationTraceEnabled() => false;

        [InlineArray(8)]
        private struct FormatArgBuffer
        {
            private object _e0;
        }

        private static string Fmt(string message, params ReadOnlySpan<object> args)
        {
            if (args.IsEmpty)
            {
                return message;
            }

            if (args.Length <= 8)
            {
                FormatArgBuffer buffer = default;
                Span<object> normalized = ((Span<object>)buffer).Slice(0, args.Length);
                for (int i = 0; i < args.Length; i++)
                {
                    normalized[i] = args[i] ?? NullStr;
                }
                return string.Format(CultureInfo.InvariantCulture, message, (ReadOnlySpan<object>)normalized);
            }

            object[] rented = ArrayPool<object>.Shared.Rent(args.Length);
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    rented[i] = args[i] ?? NullStr;
                }
                return string.Format(CultureInfo.InvariantCulture, message, rented.AsSpan(0, args.Length));
            }
            finally
            {
                ArrayPool<object>.Shared.Return(rented, clearArray: true);
            }
        }

        private static string FormatMember(string className, string memberName, string eventType, string message) =>
            string.Create(
                className.Length + 1 + memberName.Length + eventType.Length + message.Length,
                (className, memberName, eventType, message),
                static (dest, state) =>
                {
                    int pos = 0;
                    state.className.CopyTo(dest);
                    pos += state.className.Length;
                    dest[pos++] = '.';
                    state.memberName.CopyTo(dest.Slice(pos));
                    pos += state.memberName.Length;
                    state.eventType.CopyTo(dest.Slice(pos));
                    pos += state.eventType.Length;
                    state.message.CopyTo(dest.Slice(pos));
                });

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TraceEvent(string message) { if (IsTraceEnabled()) TraceSlow(message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TraceEvent<T0>(string message, T0 a0) { if (IsTraceEnabled()) TraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsTraceEnabled()) TraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2, a3); }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent(string message) { if (IsTraceEnabled()) TraceSlow(message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0>(string message, T0 a0) { if (IsTraceEnabled()) TraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsTraceEnabled()) TraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2, a3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2, a3, a4); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2, a3, a4, a5); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryTraceEvent<T0, T1, T2, T3, T4, T5, T6>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) { if (IsTraceEnabled()) TraceSlow(message, a0, a1, a2, a3, a4, a5, a6); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow(string message) => MorionSqlClientLogMessages.Trace(CurrentLogger, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0>(string message, T0 a0) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1>(string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1, a2));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1, a2, a3));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void TraceSlow<T0, T1, T2, T3, T4, T5, T6>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) => MorionSqlClientLogMessages.Trace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5, a6));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryScopeEnterEvent(string className, [CallerMemberName] string memberName = "") =>
            IsScopeEnabled() ? ScopeEnterSlow(className, memberName) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryScopeEnterEvent<T0>(string message, T0 a0) =>
            IsScopeEnabled() ? ScopeEnterSlow(message, a0) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryScopeEnterEvent<T0, T1>(string message, T0 a0, T1 a1) =>
            IsScopeEnabled() ? ScopeEnterSlow(message, a0, a1) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryScopeEnterEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) =>
            IsScopeEnabled() ? ScopeEnterSlow(message, a0, a1, a2) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryScopeEnterEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) =>
            IsScopeEnabled() ? ScopeEnterSlow(message, a0, a1, a2, a3) : 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryScopeLeaveEvent(long scopeId) { if (IsScopeEnabled()) ScopeLeaveSlow(scopeId); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ScopeEnterSlow(string className, string memberName)
        {
            long id = Interlocked.Increment(ref s_nextScopeId);
            MorionSqlClientLogMessages.ScopeEnter(CurrentLogger, $"{className}.{memberName} | Scope={id}");
            return id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ScopeEnterSlow<T0>(string message, T0 a0)
        {
            long id = Interlocked.Increment(ref s_nextScopeId);
            MorionSqlClientLogMessages.ScopeEnter(CurrentLogger, Fmt(message, a0));
            return id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ScopeEnterSlow<T0, T1>(string message, T0 a0, T1 a1)
        {
            long id = Interlocked.Increment(ref s_nextScopeId);
            MorionSqlClientLogMessages.ScopeEnter(CurrentLogger, Fmt(message, a0, a1));
            return id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ScopeEnterSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2)
        {
            long id = Interlocked.Increment(ref s_nextScopeId);
            MorionSqlClientLogMessages.ScopeEnter(CurrentLogger, Fmt(message, a0, a1, a2));
            return id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ScopeEnterSlow<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3)
        {
            long id = Interlocked.Increment(ref s_nextScopeId);
            MorionSqlClientLogMessages.ScopeEnter(CurrentLogger, Fmt(message, a0, a1, a2, a3));
            return id;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ScopeLeaveSlow(long scopeId) =>
            MorionSqlClientLogMessages.ScopeLeave(CurrentLogger, $"Exit Scope {scopeId}");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryBeginExecuteEvent(int objectId, string dataSource, string database, string commandText, Guid? connectionId, [CallerMemberName] string memberName = "")
        {
            if (IsExecutionTraceEnabled()) BeginExecuteSlow(objectId, dataSource, database, commandText, connectionId);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryEndExecuteEvent(int objectId, int compositeState, int sqlExceptionNumber, Guid? connectionId, [CallerMemberName] string memberName = "")
        {
            if (IsExecutionTraceEnabled()) EndExecuteSlow(objectId, compositeState, sqlExceptionNumber, connectionId);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void BeginExecuteSlow(int objectId, string dataSource, string database, string commandText, Guid? connectionId) =>
            MorionSqlClientLogMessages.BeginExecute(CurrentLogger, objectId, dataSource ?? string.Empty, database ?? string.Empty, commandText ?? string.Empty, connectionId?.ToString() ?? NullStr);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void EndExecuteSlow(int objectId, int compositeState, int sqlExceptionNumber, Guid? connectionId) =>
            MorionSqlClientLogMessages.EndExecute(CurrentLogger, objectId, compositeState, sqlExceptionNumber, connectionId?.ToString() ?? NullStr);

        public void TryNotificationTraceEvent(string message) { }
        public void TryNotificationTraceEvent<T0>(string message, T0 a0) { }
        public void TryNotificationTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { }
        public void TryNotificationTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { }
        public void TryNotificationTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerTraceEvent(string message) { if (IsPoolerTraceEnabled()) PoolerTraceSlow(message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerTraceEvent<T0>(string message, T0 a0) { if (IsPoolerTraceEnabled()) PoolerTraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsPoolerTraceEnabled()) PoolerTraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsPoolerTraceEnabled()) PoolerTraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsPoolerTraceEnabled()) PoolerTraceSlow(message, a0, a1, a2, a3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TryPoolerScopeEnterEvent<T0>(string message, T0 a0) => IsPoolerScopeEnabled() ? PoolerScopeEnterSlow(message, a0) : 0;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryPoolerScopeLeaveEvent(long scopeId) { if (IsPoolerScopeEnabled()) PoolerScopeLeaveSlow(scopeId); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerTraceSlow(string message) => MorionSqlClientLogMessages.PoolerTrace(CurrentLogger, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerTraceSlow<T0>(string message, T0 a0) => MorionSqlClientLogMessages.PoolerTrace(CurrentLogger, Fmt(message, a0));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerTraceSlow<T0, T1>(string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.PoolerTrace(CurrentLogger, Fmt(message, a0, a1));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerTraceSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.PoolerTrace(CurrentLogger, Fmt(message, a0, a1, a2));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerTraceSlow<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) => MorionSqlClientLogMessages.PoolerTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long PoolerScopeEnterSlow<T0>(string message, T0 a0) { long id = Interlocked.Increment(ref s_nextPoolerScopeId); MorionSqlClientLogMessages.PoolerScopeEnter(CurrentLogger, Fmt(message, a0)); return id; }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void PoolerScopeLeaveSlow(long scopeId) => MorionSqlClientLogMessages.PoolerScopeLeave(CurrentLogger, $"Exit Pooler Scope {scopeId}");

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AdvancedTraceEvent<T0>(string message, T0 a0) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AdvancedTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AdvancedTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AdvancedTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent(string message) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0>(string message, T0 a0) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3, a4); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3, a4, a5); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2, T3, T4, T5, T6>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3, a4, a5, a6); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceEvent<T0, T1, T2, T3, T4, T5, T6, T7>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) { if (IsAdvancedTraceOn()) AdvancedTraceSlow(message, a0, a1, a2, a3, a4, a5, a6, a7); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceBinEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsAdvancedTraceBinOn()) AdvancedTraceBinSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryAdvancedTraceErrorEvent<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4)
        {
            if (MorionSqlClientLogging.HasLogger && CurrentLogger.IsEnabled(LogLevel.Error))
            {
                AdvancedTraceErrorSlow(message, a0, a1, a2, a3, a4);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow(string message) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0>(string message, T0 a0) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1>(string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2, T3, T4, T5, T6>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5, a6));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceSlow<T0, T1, T2, T3, T4, T5, T6, T7>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5, T6 a6, T7 a7) => MorionSqlClientLogMessages.AdvancedTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5, a6, a7));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceBinSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2)
        {
            string arg1Str = a1 is byte[] bytes ? Convert.ToHexString(bytes) : (a1?.ToString() ?? NullStr);
            MorionSqlClientLogMessages.AdvancedTraceBin(CurrentLogger, Fmt(message, a0, arg1Str, a2));
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AdvancedTraceErrorSlow<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) =>
            MorionSqlClientLogMessages.AdvancedTraceError(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent(string message) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0>(string message, T0 a0) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0, a1, a2, a3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0, a1, a2, a3, a4); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TryCorrelationTraceEvent<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) { if (IsCorrelationEnabled()) CorrelationTraceSlow(message, a0, a1, a2, a3, a4, a5); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow(string message) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, message);
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0>(string message, T0 a0) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0, T1>(string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0, a1));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0, a1, a2));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0, T1, T2, T3>(string message, T0 a0, T1 a1, T2 a2, T3 a3) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0, T1, T2, T3, T4>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CorrelationTraceSlow<T0, T1, T2, T3, T4, T5>(string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => MorionSqlClientLogMessages.CorrelationTrace(CurrentLogger, Fmt(message, a0, a1, a2, a3, a4, a5));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StateDumpEvent<T0, T1>(string message, T0 a0, T1 a1) { if (IsStateDumpEnabled()) StateDumpSlow(message, a0, a1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void StateDumpEvent<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) { if (IsStateDumpEnabled()) StateDumpSlow(message, a0, a1, a2); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StateDumpSlow<T0, T1>(string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.StateDump(CurrentLogger, Fmt(message, a0, a1));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void StateDumpSlow<T0, T1, T2>(string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.StateDump(CurrentLogger, Fmt(message, a0, a1, a2));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent(string className, string eventType, string message, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0>(string className, string eventType, string message, T0 args0, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0, T1>(string className, string eventType, string message, T0 args0, T1 args1, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0, args1); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0, T1, T2>(string className, string eventType, string message, T0 args0, T1 args1, T2 args2, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0, args1, args2); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0, T1, T2, T3>(string className, string eventType, string message, T0 args0, T1 args1, T2 args2, T3 args3, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0, args1, args2, args3); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0, T1, T2, T3, T4>(string className, string eventType, string message, T0 args0, T1 args1, T2 args2, T3 args3, T4 args4, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0, args1, args2, args3, args4); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNITraceEvent<T0, T1, T2, T3, T4, T5>(string className, string eventType, string message, T0 args0, T1 args1, T2 args2, T3 args3, T4 args4, T5 args5, [CallerMemberName] string memberName = "") { if (IsSNITraceEnabled()) SniTraceSlow(className, memberName, eventType, message, args0, args1, args2, args3, args4, args5); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow(string className, string memberName, string eventType, string message) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, message));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0>(string className, string memberName, string eventType, string message, T0 a0) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0)));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0, T1>(string className, string memberName, string eventType, string message, T0 a0, T1 a1) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0, a1)));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0, T1, T2>(string className, string memberName, string eventType, string message, T0 a0, T1 a1, T2 a2) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0, a1, a2)));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0, T1, T2, T3>(string className, string memberName, string eventType, string message, T0 a0, T1 a1, T2 a2, T3 a3) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0, a1, a2, a3)));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0, T1, T2, T3, T4>(string className, string memberName, string eventType, string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0, a1, a2, a3, a4)));
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniTraceSlow<T0, T1, T2, T3, T4, T5>(string className, string memberName, string eventType, string message, T0 a0, T1 a1, T2 a2, T3 a3, T4 a4, T5 a5) => MorionSqlClientLogMessages.SniTrace(CurrentLogger, FormatMember(className, memberName, eventType, Fmt(message, a0, a1, a2, a3, a4, a5)));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public long TrySNIScopeEnterEvent(string className, [CallerMemberName] string memberName = "") =>
            IsSNIScopeEnabled() ? SniScopeEnterSlow(className, memberName) : 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long SniScopeEnterSlow(string className, string memberName)
        {
            long id = Interlocked.Increment(ref s_nextSniScopeId);
            MorionSqlClientLogMessages.SniScopeEnter(CurrentLogger, $"{className}.{memberName} | Scope={id}");
            return id;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void TrySNIScopeLeaveEvent(long scopeId) { if (IsSNIScopeEnabled()) SniScopeLeaveSlow(scopeId); }
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void SniScopeLeaveSlow(long scopeId) => MorionSqlClientLogMessages.SniScopeLeave(CurrentLogger, $"Exit SNI Scope {scopeId}");
    }

    internal static class EventType
    {
        public const string INFO = " | INFO | ";
        public const string ERR = " | ERR | ";
    }

    internal readonly ref struct SqlClientSNIEventScope
    {
        private readonly long _scopeId;
        public SqlClientSNIEventScope(long scopeId) => _scopeId = scopeId;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() { if (_scopeId != 0) SqlClientEventSource.Log.TrySNIScopeLeaveEvent(_scopeId); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SqlClientSNIEventScope Create(string className, [CallerMemberName] string memberName = "") =>
            new(SqlClientEventSource.Log.TrySNIScopeEnterEvent(className, memberName));
    }

    internal readonly ref struct SqlClientEventScope
    {
        private readonly long _scopeId;
        public SqlClientEventScope(long scopeId) => _scopeId = scopeId;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() { if (_scopeId != 0) SqlClientEventSource.Log.TryScopeLeaveEvent(_scopeId); }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SqlClientEventScope Create<T0>(string message, T0 a0) => new(SqlClientEventSource.Log.TryScopeEnterEvent(message, a0));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SqlClientEventScope Create<T0, T1>(string message, T0 a0, T1 a1) => new(SqlClientEventSource.Log.TryScopeEnterEvent(message, a0, a1));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SqlClientEventScope Create(string className, [CallerMemberName] string memberName = "") => new(SqlClientEventSource.Log.TryScopeEnterEvent(className, memberName));
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static SqlClientEventScope Create(long scopeId) => new(scopeId);
    }
}
