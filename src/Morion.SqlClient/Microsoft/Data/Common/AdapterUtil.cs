// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Transactions;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.SqlServer.Server;
using Microsoft.Win32;
using IsolationLevel = System.Data.IsolationLevel;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

#if NETFRAMEWORK
using System.Reflection;
using System.Security.Permissions;
#endif

namespace Microsoft.Data.Common
{
    /// <summary>
    /// The class ADP defines the exceptions that are specific to the Adapters.
    /// The class contains functions that take the proper informational variables and then construct
    /// the appropriate exception with an error string obtained from the resource framework.
    /// The exception is then returned to the caller, so that the caller may then throw from its
    /// location so that the catcher of the exception will have the appropriate call stack.
    /// This class is used so that there will be compile time checking of error messages.
    /// The resource Framework.txt will ensure proper string text based on the appropriate locale.
    /// </summary>
    // @TODO: This file needs to be broken up
    internal static partial class ADP
    {
        // NOTE: Initializing a Task in SQL CLR requires the "UNSAFE" permission set (http://msdn.microsoft.com/en-us/library/ms172338.aspx)
        // Therefore we are lazily initializing these Tasks to avoid forcing customers to use the "UNSAFE" set when they are actually using no Async features
        // @TODO: These are not necessary because the TPL has optimized commonly used task return values like true and false.
        private static Task<bool> s_trueTask;
        internal static Task<bool> TrueTask => s_trueTask ??= Task.FromResult(true);

        private static Task<bool> s_falseTask;
        internal static Task<bool> FalseTask => s_falseTask ??= Task.FromResult(false);

        internal const CompareOptions DefaultCompareOptions = CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth | CompareOptions.IgnoreCase;
        internal const int DefaultConnectionTimeout = DbConnectionStringDefaults.ConnectTimeout;
        /// <summary>
        /// Infinite connection timeout identifier in seconds
        /// </summary>
        internal const int InfiniteConnectionTimeout = 0;
        /// <summary>
        /// Max duration for buffer in seconds
        /// </summary>
        internal const int MaxBufferAccessTokenExpiry = 600;

        #region UDT

        #if NETFRAMEWORK
        private static readonly MethodInfo s_udtFactory =
            typeof(InvalidUdtException).GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Static);
        #endif

        /// <summary>
        /// Calls "InvalidUdtException.Create" method when an invalid UDT occurs.
        /// </summary>
        internal static InvalidUdtException CreateInvalidUdtException(Type udtType, string resourceReasonName)
        {
            #if NETFRAMEWORK
            InvalidUdtException e = (InvalidUdtException)s_udtFactory.Invoke(null, [udtType, resourceReasonName]);
            #else
            InvalidUdtException e = InvalidUdtException.Create(udtType, resourceReasonName);
            #endif

            TraceExceptionAsReturnValue(e);
            return e;
        }

        #endregion

        private static void TraceException(string trace, Exception e)
        {
            Debug.Assert(e != null, "TraceException: null Exception");
            if (e is not null)
            {
                SqlClientEventSource.Log.TryTraceEvent(trace, e);
            }
        }

        internal static void TraceExceptionAsReturnValue(Exception e)
        {
            TraceException("<comm.ADP.TraceException|ERR|THROW> '{0}'", e);
        }

        internal static void TraceExceptionWithoutRethrow(Exception e)
        {
            Debug.Assert(IsCatchableExceptionType(e), "Invalid exception type, should have been re-thrown!");
            TraceException("<comm.ADP.TraceException|ERR|CATCH> '{0}'", e);
        }

        internal static bool IsEmptyArray(string[] array) => (array is null) || (array.Length == 0);

        internal static bool IsNull(object value)
        {
            if ((value is null) || (DBNull.Value == value))
            {
                return true;
            }
            INullable nullable = (value as INullable);
            return ((nullable is not null) && nullable.IsNull);
        }

        internal static Exception ExceptionWithStackTrace(Exception e)
        {
            try
            {
                throw e;
            }
            catch (Exception caught)
            {
                return caught;
            }
        }

#nullable enable
        internal static Timer UnsafeCreateTimer(
            TimerCallback callback,
            object? state,
            int dueTimeMilliseconds,
            int periodMilliseconds) =>
            UnsafeCreateTimer(
                callback,
                state,
                TimeSpan.FromMilliseconds(dueTimeMilliseconds),
                TimeSpan.FromMilliseconds(periodMilliseconds));

        internal static Timer UnsafeCreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Don't capture the current ExecutionContext and its AsyncLocals onto
            // a global timer causing them to live forever
            if (ExecutionContext.IsFlowSuppressed())
            {
                return new Timer(callback, state, dueTime, period);
            }

            using (ExecutionContext.SuppressFlow())
            {
                return new Timer(callback, state, dueTime, period);
            }
        }

        /// <summary>
        /// Creates an <see cref="ITimer"/> using the supplied <see cref="TimeProvider"/> without
        /// capturing the current <see cref="ExecutionContext"/>. This overload accepts a strongly
        /// typed <see cref="Action{T}"/> callback that receives the supplied <paramref name="state"/>
        /// when the timer fires.
        /// </summary>
        /// <typeparam name="T">The type of the state passed to the callback.</typeparam>
        /// <param name="timeProvider">The time provider used to create the timer.</param>
        /// <param name="callback">The delegate invoked with <paramref name="state"/> when the timer fires.</param>
        /// <param name="state">The state object passed to <paramref name="callback"/> on each invocation.</param>
        /// <param name="dueTime">The amount of time to wait before the first invocation, or
        /// <see cref="Timeout.InfiniteTimeSpan"/> to create the timer disarmed.</param>
        /// <param name="period">The interval between invocations, or
        /// <see cref="Timeout.InfiniteTimeSpan"/> to disable periodic signaling.</param>
        /// <returns>An <see cref="ITimer"/> created by <paramref name="timeProvider"/>.</returns>
        internal static ITimer UnsafeCreateTimer<T>(
            TimeProvider timeProvider,
            Action<T> callback,
            T state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            if (ExecutionContext.IsFlowSuppressed())
            {
                return timeProvider.CreateTimer(s => callback((T)s!), state, dueTime, period);
            }

            using (ExecutionContext.SuppressFlow())
            {
                return timeProvider.CreateTimer(s => callback((T)s!), state, dueTime, period);
            }
        }


#nullable restore

#region COM+ exceptions
        internal static ArgumentException Argument(string error)
        {
            ArgumentException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException Argument(string error, Exception inner)
        {
            ArgumentException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException Argument(string error, string parameter)
        {
            ArgumentException e = new(error, parameter);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentNullException ArgumentNull(string parameter)
        {
            ArgumentNullException e = new(parameter);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentNullException ArgumentNull(string parameter, string error)
        {
            ArgumentNullException e = new(parameter, error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentOutOfRangeException ArgumentOutOfRange(string parameterName)
        {
            ArgumentOutOfRangeException e = new(parameterName);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentOutOfRangeException ArgumentOutOfRange(string message, string parameterName)
        {
            ArgumentOutOfRangeException e = new(parameterName, message);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static IndexOutOfRangeException IndexOutOfRange(string error)
        {
            IndexOutOfRangeException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static IndexOutOfRangeException IndexOutOfRange(int value)
        {
            IndexOutOfRangeException e = new(value.ToString(CultureInfo.InvariantCulture));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static IndexOutOfRangeException IndexOutOfRange()
        {
            IndexOutOfRangeException e = new();
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidOperationException InvalidOperation(string error, Exception inner)
        {
            InvalidOperationException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static OverflowException Overflow(string error) => Overflow(error, null);

        internal static OverflowException Overflow(string error, Exception inner)
        {
            OverflowException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static TimeoutException TimeoutException(string error, Exception inner = null)
        {
            TimeoutException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static TypeLoadException TypeLoad(string error)
        {
            TypeLoadException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidCastException InvalidCast()
        {
            InvalidCastException e = new();
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidCastException InvalidCast(string error)
        {
            return InvalidCast(error, null);
        }

        internal static InvalidCastException InvalidCast(string error, Exception inner)
        {
            InvalidCastException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidOperationException InvalidOperation(string error)
        {
            InvalidOperationException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static IOException IO(string error)
        {
            IOException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }
        internal static IOException IO(string error, Exception inner)
        {
            IOException e = new(error, inner);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static NotSupportedException NotSupported()
        {
            NotSupportedException e = new();
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static NotSupportedException NotSupported(string error)
        {
            NotSupportedException e = new(error);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidOperationException DataAdapter(string error) => InvalidOperation(error);

        private static InvalidOperationException Provider(string error) => InvalidOperation(error);

        internal static ArgumentException InvalidMultipartName(string property, string value)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_InvalidMultipartName, StringsHelper.GetString(property), value));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException InvalidMultipartNameIncorrectUsageOfQuotes(string property, string value)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_InvalidMultipartNameQuoteUsage, StringsHelper.GetString(property), value));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ArgumentException InvalidMultipartNameToManyParts(string property, string value, int limit)
        {
            ArgumentException e = new(StringsHelper.GetString(Strings.ADP_InvalidMultipartNameToManyParts, StringsHelper.GetString(property), value, limit));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static ObjectDisposedException ObjectDisposed(object instance)
        {
            ObjectDisposedException e = new(instance.GetType().Name);
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static InvalidOperationException MethodCalledTwice(string method)
        {
            InvalidOperationException e = new(StringsHelper.GetString(Strings.ADP_CalledTwice, method));
            TraceExceptionAsReturnValue(e);
            return e;
        }

        internal static AuthenticationException SSLCertificateAuthenticationException(string message)
        {
            AuthenticationException e = new(message);
            TraceExceptionAsReturnValue(e);
            return e;
        }
        #endregion

        #region Helper Functions
        internal static ArgumentOutOfRangeException NotSupportedEnumerationValue(Type type, string value, string method)
            => ArgumentOutOfRange(StringsHelper.GetString(Strings.ADP_NotSupportedEnumerationValue, type.Name, value, method), type.Name);

        internal static ArgumentOutOfRangeException InvalidArraySize(string parameterName) =>
            ArgumentOutOfRange(StringsHelper.GetString(Strings.SqlMisc_InvalidArraySizeMessage), parameterName);

        internal static void CheckArgumentNull(object value, string parameterName)
        {
            if (value is null)
            {
                throw ArgumentNull(parameterName);
            }
        }

        internal static bool IsCatchableExceptionType(Exception e)
        {
            // only StackOverflowException & ThreadAbortException are sealed classes
            // a 'catchable' exception is defined by what it is not.
            Debug.Assert(e != null, "Unexpected null exception!");
            Type type = e.GetType();

            return ((type != typeof(StackOverflowException)) &&
                    (type != typeof(OutOfMemoryException)) &&
                    (type != typeof(ThreadAbortException)) &&
                    (type != typeof(NullReferenceException)) &&
                    (type != typeof(AccessViolationException)) &&
                    !typeof(SecurityException).IsAssignableFrom(type));
        }

        internal static bool IsCatchableOrSecurityExceptionType(Exception e)
        {
            // a 'catchable' exception is defined by what it is not.
            // since IsCatchableExceptionType defined SecurityException as not 'catchable'
            // this method will return true for SecurityException has being catchable.

            // the other way to write this method is, but then SecurityException is checked twice
            // return ((e is SecurityException) || IsCatchableExceptionType(e));

            // only StackOverflowException & ThreadAbortException are sealed classes
            Debug.Assert(e != null, "Unexpected null exception!");
            Type type = e.GetType();

            return ((type != typeof(StackOverflowException)) &&
                    (type != typeof(OutOfMemoryException)) &&
                    (type != typeof(ThreadAbortException)) &&
                    (type != typeof(NullReferenceException)) &&
                    (type != typeof(AccessViolationException)));
        }

        // Invalid Enumeration
        internal static ArgumentOutOfRangeException InvalidEnumerationValue(Type type, int value)
            => ArgumentOutOfRange(StringsHelper.GetString(Strings.ADP_InvalidEnumerationValue, type.Name, value.ToString(CultureInfo.InvariantCulture)), type.Name);

        internal static ArgumentOutOfRangeException InvalidCommandBehavior(CommandBehavior value)
        {
            Debug.Assert((0 > (int)value) || ((int)value > 0x3F), "valid CommandType " + value.ToString());

            return InvalidEnumerationValue(typeof(CommandBehavior), (int)value);
        }

        internal static object LocalMachineRegistryValue(string subkey, string queryvalue)
        {
            #if NET
            if (!OsConstants.IsWindows)
            {
                // No registry in non-Windows environments
                return null;
            }
            #endif

            #if NETFRAMEWORK
            new RegistryPermission(RegistryPermissionAccess.Read, $@"HKEY_LOCAL_MACHINE\{subkey}").Assert();
            #endif

            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(subkey, false))
                {
                    return key?.GetValue(queryvalue);
                }
            }
            catch (SecurityException e)
            {
                // Even though we assert permission - it's possible there are
                // ACL's on registry that cause SecurityException to be thrown.
                ADP.TraceExceptionWithoutRethrow(e);
                return null;
            }
            #if NETFRAMEWORK
            finally
            {
                CodeAccessPermission.RevertAssert();
            }
            #endif
        }

        internal static void ValidateCommandBehavior(CommandBehavior value)
        {
            if (((int)value < 0) || (0x3F < (int)value))
            {
                throw InvalidCommandBehavior(value);
            }
        }

        internal static void ValidateTdsVersion(uint tdsVersion)
        {
            if (tdsVersion is not TdsEnums.SQL2008_VERSION
                          and not TdsEnums.TDS7X_VERSION
                          and not TdsEnums.TDS80_VERSION)
            {
                throw SQL.InvalidTDSVersion();
            }
        }

        internal static ArgumentOutOfRangeException InvalidUserDefinedTypeSerializationFormat(Format value)
        {
#if DEBUG
            switch (value)
            {
                case Format.Unknown:
                case Format.Native:
                case Format.UserDefined:
                    Debug.Assert(false, "valid UserDefinedTypeSerializationFormat " + value.ToString());
                    break;
            }
#endif
            return InvalidEnumerationValue(typeof(Format), (int)value);
        }

        internal static ArgumentException InvalidArgumentLength(string argumentName, int limit)
            => Argument(StringsHelper.GetString(Strings.ADP_InvalidArgumentLength, argumentName, limit));

        internal static ArgumentException MustBeReadOnly(string argumentName) => Argument(StringsHelper.GetString(Strings.ADP_MustBeReadOnly, argumentName));

        internal static Exception CreateSqlException(
            SqlAuthenticationProviderException authException,
            SqlConnectionOptions connectionOptions,
            SqlConnectionInternal sender,
            string username)
        {
            // Error[0]
            SqlErrorCollection sqlErs = new();

            sqlErs.Add(new SqlError(0, (byte)0x00, (byte)TdsEnums.MIN_ERROR_CLASS,
                                    connectionOptions.DataSource,
                                    StringsHelper.GetString(Strings.SQL_MSALFailure, username, connectionOptions.Authentication.ToString("G")),
                                    authException.Method.ToString(), 0));

            // Error[1]
            string errorMessage1 = StringsHelper.GetString(Strings.SQL_MSALInnerException, authException.FailureCode);
            sqlErs.Add(new SqlError(0, (byte)0x00, (byte)TdsEnums.MIN_ERROR_CLASS,
                                    connectionOptions.DataSource, errorMessage1,
                                    authException.Method.ToString(), 0));

            // Error[2]
            if (!string.IsNullOrEmpty(authException.Message))
            {
                sqlErs.Add(new SqlError(0, (byte)0x00, (byte)TdsEnums.MIN_ERROR_CLASS,
                                        connectionOptions.DataSource, authException.Message,
                                        authException.Method.ToString(), 0));
            }
            return SqlException.CreateException(sqlErs, "", sender, innerException: null, batchCommand: null);
        }

#endregion

#region CommandBuilder, Command, BulkCopy
        /// <summary>
        /// This allows the caller to determine if it is an error or not for the quotedString to not be quoted
        /// </summary>
        /// <returns>The return value is true if the string was quoted and false if it was not</returns>
        internal static bool RemoveStringQuotes(string quotePrefix, string quoteSuffix, string quotedString, out string unquotedString)
        {
            int prefixLength = quotePrefix is null ? 0 : quotePrefix.Length;
            int suffixLength = quoteSuffix is null ? 0 : quoteSuffix.Length;

            if ((suffixLength + prefixLength) == 0)
            {
                unquotedString = quotedString;
                return true;
            }

            if (quotedString is null)
            {
                unquotedString = quotedString;
                return false;
            }

            int quotedStringLength = quotedString.Length;

            // is the source string too short to be quoted
            if (quotedStringLength < prefixLength + suffixLength)
            {
                unquotedString = quotedString;
                return false;
            }

            // is the prefix present?
            if (prefixLength > 0)
            {
                if (!quotedString.StartsWith(quotePrefix, StringComparison.Ordinal))
                {
                    unquotedString = quotedString;
                    return false;
                }
            }

            // is the suffix present?
            if (suffixLength > 0)
            {
                if (!quotedString.EndsWith(quoteSuffix, StringComparison.Ordinal))
                {
                    unquotedString = quotedString;
                    return false;
                }
                unquotedString = quotedString.Substring(prefixLength, quotedStringLength - (prefixLength + suffixLength))
                                             .Replace(quoteSuffix + quoteSuffix, quoteSuffix);
            }
            else
            {
                unquotedString = quotedString.Substring(prefixLength, quotedStringLength - prefixLength);
            }
            return true;
        }

        internal static string BuildQuotedString(string quotePrefix, string quoteSuffix, string unQuotedString)
        {
            var resultString = new StringBuilder(unQuotedString.Length + quoteSuffix.Length + quoteSuffix.Length);
            AppendQuotedString(resultString, quotePrefix, quoteSuffix, unQuotedString);
            return resultString.ToString();
        }

        internal static string AppendQuotedString(StringBuilder buffer, string quotePrefix, string quoteSuffix, string unQuotedString)
        {
            Debug.Assert(buffer is not null, "buffer parameter must be initialized!");

            if (!string.IsNullOrEmpty(quotePrefix))
            {
                buffer.Append(quotePrefix);
            }

            // Assuming that the suffix is escaped by doubling it. i.e. foo"bar becomes "foo""bar".
            if (!string.IsNullOrEmpty(quoteSuffix))
            {
                int start = buffer.Length;
                buffer.Append(unQuotedString);
                buffer.Replace(quoteSuffix, quoteSuffix + quoteSuffix, start, unQuotedString.Length);
                buffer.Append(quoteSuffix);
            }
            else
            {
                buffer.Append(unQuotedString);
            }

            return buffer.ToString();
        }

        internal static string BuildMultiPartName(string[] strings)
        {
            StringBuilder bld = new();
            // Assume we want to build a full multi-part name with all parts except trimming separators for
            // leading empty names (null or empty strings, but not whitespace). Separators in the middle
            // should be added, even if the name part is null/empty, to maintain proper location of the parts.
            for (int i = 0; i < strings.Length; i++)
            {
                if (0 < bld.Length)
                {
                    bld.Append('.');
                }
                if (strings[i] is not null && 0 != strings[i].Length)
                {
                    bld.Append(BuildQuotedString("[", "]", strings[i]));
                }
            }
            return bld.ToString();
        }

        // global constant strings
        internal const string ColumnEncryptionSystemProviderNamePrefix = "MSSQL_";
        internal const string Command = "Command";
        internal const string Connection = "Connection";
        internal const string Parameter = "Parameter";
        internal const string ParameterName = "ParameterName";
        internal const string ParameterSetPosition = "set_Position";

        internal const int DefaultCommandTimeout = 30;
        internal const float FailoverTimeoutStep = 0.08F;    // fraction of timeout to use for fast failover connections

        internal const int CharSize = UnicodeEncoding.CharSize;

        internal static Delegate FindBuilder(MulticastDelegate mcd)
        {
            foreach (Delegate del in mcd?.GetInvocationList())
            {
                if (del.Target is DbCommandBuilder)
                {
                    return del;
                }
            }

            return null;
        }

        internal static long TimerCurrent() => DateTime.UtcNow.ToFileTimeUtc();

        internal static long FastTimerCurrent() => Environment.TickCount;

        internal static uint CalculateTickCountElapsed(long startTick, long endTick)
        {
            return (uint)(endTick - startTick);
        }

        internal static long TimerFromSeconds(int seconds)
        {
            long result = checked((long)seconds * TimeSpan.TicksPerSecond);
            return result;
        }

        internal static long TimerFromMilliseconds(long milliseconds)
        {
            long result = checked(milliseconds * TimeSpan.TicksPerMillisecond);
            return result;
        }

        internal static bool TimerHasExpired(long timerExpire)
        {
            bool result = TimerCurrent() > timerExpire;
            return result;
        }

        internal static long TimerRemaining(long timerExpire)
        {
            long timerNow = TimerCurrent();
            long result = checked(timerExpire - timerNow);
            return result;
        }

        internal static long TimerRemainingMilliseconds(long timerExpire)
        {
            long result = TimerToMilliseconds(TimerRemaining(timerExpire));
            return result;
        }

        internal static long TimerRemainingSeconds(long timerExpire)
        {
            long result = TimerToSeconds(TimerRemaining(timerExpire));
            return result;
        }

        internal static long TimerToMilliseconds(long timerValue)
        {
            long result = timerValue / TimeSpan.TicksPerMillisecond;
            return result;
        }

        private static long TimerToSeconds(long timerValue)
        {
            long result = timerValue / TimeSpan.TicksPerSecond;
            return result;
        }

        /// <summary>
        /// Note: In Longhorn you'll be able to rename a machine without
        /// rebooting.  Therefore, don't cache this machine name.
        /// </summary>
#if NETFRAMEWORK
        [EnvironmentPermission(SecurityAction.Assert, Read = "COMPUTERNAME")]
#endif
        internal static string MachineName() => Environment.MachineName;

        internal static Transaction GetCurrentTransaction()
        {
            Transaction transaction = Transaction.Current;
            return transaction;
        }

        internal static bool IsDirection(DbParameter value, ParameterDirection condition)
        {
#if DEBUG
            switch (condition)
            { // @perfnote: Enum.IsDefined
                case ParameterDirection.Input:
                case ParameterDirection.Output:
                case ParameterDirection.InputOutput:
                case ParameterDirection.ReturnValue:
                    break;
                default:
                    throw ADP.InvalidParameterDirection(condition);
            }
#endif
            return (condition == (condition & value.Direction));
        }
        #endregion
    }
}
