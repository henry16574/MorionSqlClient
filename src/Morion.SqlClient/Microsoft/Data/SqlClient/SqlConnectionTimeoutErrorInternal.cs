// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Text;

namespace Microsoft.Data.SqlClient
{
    // VSTFDevDiv# 643319 - Improve timeout error message reported when SqlConnection.Open fails
    internal enum SqlConnectionTimeoutErrorPhase
    {
        Undefined = 0,
        PreLoginBegin,              // [PRE-LOGIN PHASE]        Start of the pre-login phase; Initialize global variables;
        InitializeConnection,       // [PRE-LOGIN PHASE]        Create and initialize socket.
        SendPreLoginHandshake,      // [PRE-LOGIN PHASE]        Make pre-login handshake request.
        ConsumePreLoginHandshake,   // [PRE-LOGIN PHASE]        Receive pre-login handshake response and consume it; Establish an SSL channel.
        LoginBegin,                 // [LOGIN PHASE]            End of the pre-login phase; Start of the login phase; 
        ProcessConnectionAuth,      // [LOGIN PHASE]            Process SSPI or SQL Authenticate.
        PostLogin,                  // [POST-LOGIN PHASE]       End of the login phase; And post-login phase;
        Complete,                   // Marker for the successful completion of the connection
        Count                       // ** This is to track the length of the enum. ** Do not add any phase after this. **
    }

    internal enum SqlConnectionInternalSourceType
    {
        Principle,
        Failover,
        RoutingDestination
    }

    // DEVNOTE: Class to capture the duration spent in each SqlConnectionTimeoutErrorPhase.
    internal sealed class SqlConnectionTimeoutPhaseDuration
    {
        private long _startTimestamp;
        private long _elapsedTicks;
        private bool _isRunning;

        internal void StartCapture()
        {
            if (!_isRunning)
            {
                _startTimestamp = Stopwatch.GetTimestamp();
                _isRunning = true;
            }
        }

        internal void StopCapture()
        {
            if (_isRunning)
            {
                _elapsedTicks += Stopwatch.GetTimestamp() - _startTimestamp;
                _isRunning = false;
            }
        }

        internal long GetMilliSecondDuration()
        {
            // DEVNOTE: If a phase fails in between a phase, the timer may still be running.
            long totalTicks = _isRunning
                ? _elapsedTicks + (Stopwatch.GetTimestamp() - _startTimestamp)
                : _elapsedTicks;
            return (long)Stopwatch.GetElapsedTime(0L, totalTicks).TotalMilliseconds;
        }
    }

    internal sealed class SqlConnectionTimeoutErrorInternal
    {
        private SqlConnectionTimeoutPhaseDuration[] _phaseDurations;
        private SqlConnectionTimeoutPhaseDuration[] _originalPhaseDurations;
        private SqlConnectionTimeoutErrorPhase _currentPhase;
        private SqlConnectionInternalSourceType _currentSourceType;
        private bool _isFailoverScenario;

        internal SqlConnectionTimeoutErrorPhase CurrentPhase => _currentPhase;

        private static long GetDurationMs(SqlConnectionTimeoutPhaseDuration[] durations, SqlConnectionTimeoutErrorPhase phase) =>
            durations is not null ? (durations[(int)phase]?.GetMilliSecondDuration() ?? 0L) : 0L;

        public SqlConnectionTimeoutErrorInternal()
        {
            _phaseDurations = new SqlConnectionTimeoutPhaseDuration[(int)SqlConnectionTimeoutErrorPhase.Count];
            for (int i = 0; i < _phaseDurations.Length; i++)
            {
                _phaseDurations[i] = null;
            }
        }

        public void SetFailoverScenario(bool useFailoverServer)
        {
            _isFailoverScenario = useFailoverServer;
        }

        public void SetInternalSourceType(SqlConnectionInternalSourceType sourceType)
        {
            _currentSourceType = sourceType;

            if (_currentSourceType == SqlConnectionInternalSourceType.RoutingDestination)
            {
                // When we get routed, save the current phase durations so that we can use them in the error message later
                Debug.Assert(_currentPhase == SqlConnectionTimeoutErrorPhase.PostLogin, "Should not be switching to the routing destination until Post Login is completed");
                _originalPhaseDurations = _phaseDurations;
                _phaseDurations = new SqlConnectionTimeoutPhaseDuration[(int)SqlConnectionTimeoutErrorPhase.Count];
                SetAndBeginPhase(SqlConnectionTimeoutErrorPhase.PreLoginBegin);
            }
        }

        internal void ResetAndRestartPhase()
        {
            _currentPhase = SqlConnectionTimeoutErrorPhase.PreLoginBegin;
            for (int i = 0; i < _phaseDurations.Length; i++)
            {
                _phaseDurations[i] = null;
            }
        }

        internal void SetAndBeginPhase(SqlConnectionTimeoutErrorPhase timeoutErrorPhase)
        {
            _currentPhase = timeoutErrorPhase;
            if (_phaseDurations[(int)timeoutErrorPhase] == null)
            {
                _phaseDurations[(int)timeoutErrorPhase] = new SqlConnectionTimeoutPhaseDuration();
            }
            _phaseDurations[(int)timeoutErrorPhase].StartCapture();
        }

        internal void EndPhase(SqlConnectionTimeoutErrorPhase timeoutErrorPhase)
        {
            Debug.Assert(_phaseDurations[(int)timeoutErrorPhase] != null, "End phase capture cannot be invoked when the phase duration object is a null.");
            _phaseDurations[(int)timeoutErrorPhase].StopCapture();
        }

        internal void SetAllCompleteMarker()
        {
            _currentPhase = SqlConnectionTimeoutErrorPhase.Complete;
        }

        internal string GetErrorMessage()
        {
            StringBuilder errorBuilder;
            string durationString;
            switch (_currentPhase)
            {
                case SqlConnectionTimeoutErrorPhase.PreLoginBegin:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_PreLogin_Begin());
                    durationString = SQLMessage.Duration_PreLogin_Begin(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.InitializeConnection:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_PreLogin_InitializeConnection());
                    durationString = SQLMessage.Duration_PreLogin_Begin(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_PreLogin_SendHandshake());
                    durationString = SQLMessage.Duration_PreLoginHandshake(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_PreLogin_ConsumeHandshake());
                    durationString = SQLMessage.Duration_PreLoginHandshake(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.LoginBegin:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_Login_Begin());
                    durationString = SQLMessage.Duration_Login_Begin(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.LoginBegin)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_Login_ProcessConnectionAuth());
                    durationString = SQLMessage.Duration_Login_ProcessConnectionAuth(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.LoginBegin),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth)
                    );
                    break;
                case SqlConnectionTimeoutErrorPhase.PostLogin:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout_PostLogin());
                    durationString = SQLMessage.Duration_PostLogin(
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake) +
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.LoginBegin),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth),
                        GetDurationMs(_phaseDurations, SqlConnectionTimeoutErrorPhase.PostLogin)
                    );
                    break;
                default:
                    errorBuilder = new StringBuilder(SQLMessage.Timeout());
                    durationString = null;
                    break;
            }

            // This message is to be added only when within the various stages of a connection. 
            // In all other cases, it will default to the original error message.
            if ((_currentPhase != SqlConnectionTimeoutErrorPhase.Undefined) && (_currentPhase != SqlConnectionTimeoutErrorPhase.Complete))
            {
                // NOTE: In case of a failover scenario, add a string that this failure occurred as part of the primary or secondary server
                if (_isFailoverScenario)
                {
                    errorBuilder.Append("  ");
                    errorBuilder.AppendFormat((IFormatProvider)null, SQLMessage.Timeout_FailoverInfo(), _currentSourceType);
                }
                else if (_currentSourceType == SqlConnectionInternalSourceType.RoutingDestination)
                {
                    errorBuilder.Append("  ");
                    errorBuilder.AppendFormat((IFormatProvider)null, SQLMessage.Timeout_RoutingDestination(),
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.PreLoginBegin) +
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.InitializeConnection),
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.SendPreLoginHandshake) +
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.ConsumePreLoginHandshake),
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.LoginBegin),
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.ProcessConnectionAuth),
                        GetDurationMs(_originalPhaseDurations, SqlConnectionTimeoutErrorPhase.PostLogin)
                    );
                }
            }

            // NOTE: To display duration in each phase.
            if (durationString != null)
            {
                errorBuilder.Append("  ");
                errorBuilder.Append(durationString);
            }

            return errorBuilder.ToString();
        }
    }
}
