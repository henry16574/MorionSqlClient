// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Common;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Parser;

namespace Microsoft.Data.SqlClient.ManagedSni
{
    internal sealed partial class SniTcpHandle
    {
        // Connect to server with hostName and port in parallel mode.
        // The IP information will be collected temporarily as the pendingDNSInfo but is not stored in the DNS cache at this point.
        // Only write to the DNS cache when we receive IsSupported flag as true in the Feature Ext Ack from server.
        private Socket TryConnectParallel(string hostName, int port, TimeoutTimer timeout, ref bool callerReportError, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
            {
                Socket availableSocket = null;
                bool isInfiniteTimeOut = timeout.IsInfinite;

                IPAddress[] serverAddresses = isInfiniteTimeOut
                        ? SniCommon.GetDnsIpAddresses(hostName)
                        : SniCommon.GetDnsIpAddresses(hostName, timeout);

                if (serverAddresses.Length > MaxParallelIpAddresses)
                {
                    // Fail if above 64 to match legacy behavior
                    callerReportError = false;
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR, "Connection Id {0} serverAddresses.Length {1} Exception: {2}", args0: _connectionId, args1: serverAddresses.Length, args2: Strings.SNI_ERROR_47);
                    ReportTcpSNIError(0, SniCommon.MultiSubnetFailoverWithMoreThan64IPs, Strings.SNI_ERROR_47);
                    return availableSocket;
                }

                availableSocket = ParallelConnect(serverAddresses, port, timeout, cachedFQDN, ref pendingDNSInfo);

                return availableSocket;
            }
        }

        /// <summary>
        /// Returns array of IP addresses for the given server name, sorted according to the given preference.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when ipPreference is not supported</exception>
        private static IEnumerable<IPAddress> GetHostAddressesSortedByPreference(string serverName, SqlConnectionIPAddressPreference ipPreference)
        {
            IPAddress[] ipAddresses = Dns.GetHostAddresses(serverName);
            AddressFamily? prioritiesFamily = ipPreference switch
            {
                SqlConnectionIPAddressPreference.IPv4First => AddressFamily.InterNetwork,
                SqlConnectionIPAddressPreference.IPv6First => AddressFamily.InterNetworkV6,
                SqlConnectionIPAddressPreference.UsePlatformDefault => null,
                _ => throw ADP.NotSupportedEnumerationValue(typeof(SqlConnectionIPAddressPreference), ipPreference.ToString(), nameof(GetHostAddressesSortedByPreference))
            };

            // Return addresses of the preferred family first
            if (prioritiesFamily != null)
            {
                foreach (IPAddress ipAddress in ipAddresses)
                {
                    if (ipAddress.AddressFamily == prioritiesFamily)
                    {
                        yield return ipAddress;
                    }
                }
            }

            // Return addresses of the other family
            foreach (IPAddress ipAddress in ipAddresses)
            {
                if (ipAddress.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                {
                    if (prioritiesFamily == null || ipAddress.AddressFamily != prioritiesFamily)
                    {
                        yield return ipAddress;
                    }
                }
            }
        }

        // Connect to server with hostName and port.
        // The IP information will be collected temporarily as the pendingDNSInfo but is not stored in the DNS cache at this point.
        // Only write to the DNS cache when we receive IsSupported flag as true in the Feature Ext Ack from server.
        private static Socket Connect(string serverName, int port, TimeoutTimer timeout, SqlConnectionIPAddressPreference ipPreference, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
            {
                if (SqlClientEventSource.Log.IsSNITraceEnabled())
                {
                    SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO, "IP preference : {0}", Enum.GetName(typeof(SqlConnectionIPAddressPreference), ipPreference));
                }
                bool isInfiniteTimeout = timeout.IsInfinite;

                IEnumerable<IPAddress> ipAddresses = GetHostAddressesSortedByPreference(serverName, ipPreference);

                SocketException lastSocketException = null;

                foreach (IPAddress ipAddress in ipAddresses)
                {
                    bool isSocketSelected = false;
                    Socket socket = null;

                    try
                    {
                        socket = new Socket(ipAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                        {
                            Blocking = isInfiniteTimeout
                        };

                        // enable keep-alive on socket
                        SetKeepAliveValues(ref socket);

                        SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                            "Connecting to IP address {0} and port {1} using {2} address family. Is infinite timeout: {3}",
                            ipAddress,
                            port,
                            ipAddress.AddressFamily,
                            isInfiniteTimeout);

                        bool isConnected;
                        try // catching SocketException with SocketErrorCode == WouldBlock to run Socket.Select
                        {
                            socket.Connect(ipAddress, port);
                            if (!isInfiniteTimeout)
                            {
                                throw SQL.SocketDidNotThrow();
                            }

                            isConnected = true;
                        }
                        catch (SocketException socketException) when (!isInfiniteTimeout &&
                                                                      socketException.SocketErrorCode == SocketError.WouldBlock)
                        {
                            // https://github.com/dotnet/SqlClient/issues/826#issuecomment-736224118
                            // Socket.Select is used because it supports timeouts, while Socket.Connect does not

                            List<Socket> checkReadLst = new List<Socket>(1);
                            List<Socket> checkWriteLst = new List<Socket>(1);
                            List<Socket> checkErrorLst = new List<Socket>(1);

                            // Repeating Socket.Select several times if our timeout is greater
                            // than int.MaxValue microseconds because of
                            // https://github.com/dotnet/SqlClient/pull/1029#issuecomment-875364044
                            // which states that Socket.Select can't handle timeouts greater than int.MaxValue microseconds
                            do
                            {
                                if (timeout.IsExpired)
                                {
                                    throw new Win32Exception(
                                        TdsEnums.SNI_WAIT_TIMEOUT,
                                        StringsHelper.GetString(Strings.SQL_ConnectTimeout));
                                }

                                int socketSelectTimeout =
                                    checked((int)(Math.Min(timeout.MillisecondsRemainingInt, int.MaxValue / 1000) * 1000));

                                checkReadLst.Clear();
                                checkReadLst.Add(socket);
                                checkWriteLst.Clear();
                                checkWriteLst.Add(socket);
                                checkErrorLst.Clear();
                                checkErrorLst.Add(socket);

                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                    "Determining the status of the socket during the remaining timeout of {0} microseconds.",
                                    socketSelectTimeout);

                                Socket.Select(checkReadLst, checkWriteLst, checkErrorLst, socketSelectTimeout);
                                // nothing selected means timeout
                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                    "Socket.Select results: checkReadLst.Count: {0}, checkWriteLst.Count: {1}, checkErrorLst.Count: {2}",
                                    checkReadLst.Count, checkWriteLst.Count, checkErrorLst.Count);
                            } while (checkReadLst.Count == 0 && checkWriteLst.Count == 0 && checkErrorLst.Count == 0);

                            // workaround: false positive socket.Connected on linux: https://github.com/dotnet/runtime/issues/55538
                            isConnected = socket.Connected && checkErrorLst.Count == 0;
                            if (!isConnected)
                            {
                                // Retrieve the socket error code
                                int socketErrorCode = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error);
                                SocketError socketError = (SocketError)socketErrorCode;

                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.ERR,
                                "Socket connection failed. SocketError: {0} ({1})", socketError, socketErrorCode);

                                lastSocketException = new SocketException(socketErrorCode);
                            }
                        }

                        if (isConnected)
                        {
                            socket.Blocking = true;
                            string iPv4String = null;
                            string iPv6String = null;
                            if (socket.AddressFamily == AddressFamily.InterNetwork)
                            {
                                iPv4String = ipAddress.ToString();
                            }
                            else
                            {
                                iPv6String = ipAddress.ToString();
                            }
                            pendingDNSInfo = new SQLDNSInfo(cachedFQDN, iPv4String, iPv6String, port.ToString());
                            isSocketSelected = true;
                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                "Connected to socket: {0}", socket.RemoteEndPoint);
                            return socket;
                        }
                    }
                    catch (SocketException e)
                    {
                        SqlClientEventSource.Log.TryAdvancedTraceEvent(
                            "{0}.{1}{2}THIS EXCEPTION IS BEING SWALLOWED: {3}",
                            nameof(SniTcpHandle), nameof(Connect), EventType.ERR, e);
                        lastSocketException = e;
                    }
                    finally
                    {
                        if (!isSocketSelected)
                        {
                            socket?.Dispose();
                        }
                    }
                }

                if (lastSocketException != null)
                {
                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "{0}.{1}{2}Last Socket Exception: {3}",
                        nameof(SniTcpHandle), nameof(Connect), EventType.ERR, lastSocketException);
                    throw lastSocketException;
                }

                return null;
            }
        }

        internal static Socket ParallelConnect(IPAddress[] serverAddresses, int port, TimeoutTimer timeout, string cachedFQDN, ref SQLDNSInfo pendingDNSInfo)
        {
            using (SqlClientSNIEventScope.Create(nameof(SniTcpHandle)))
            {
                if (serverAddresses == null)
                {
                    throw new ArgumentNullException(nameof(serverAddresses));
                }
                if (serverAddresses.Length == 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(serverAddresses));
                }

                Dictionary<Socket, IPAddress> sockets = new(serverAddresses.Length);
                Socket connectedSocket = null;
                SocketException lastError = null;

                try
                {
                    foreach (IPAddress address in serverAddresses)
                    {
                        Socket socket = null;
                        try
                        {
                            socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                            {
                                Blocking = false
                            };
                            sockets.Add(socket, address);

                            // enable keep-alive on socket
                            SetKeepAliveValues(ref socket);

                            SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                "Connecting to IP address {0} and port {1} using {2} address family. Is infinite timeout: {3}",
                                address,
                                port,
                                address.AddressFamily,
                                timeout.IsInfinite);

                            try // catching SocketException with SocketErrorCode == WouldBlock to run Socket.Select
                            {
                                socket.Connect(address, port);
                                throw SQL.SocketDidNotThrow();
                            }
                            catch (SocketException socketException) when (socketException.SocketErrorCode == SocketError.WouldBlock)
                            {
                            }
                        }
                        catch (SocketException e)
                        {
                            // One address failing immediately (e.g. unreachable IPv6) must not stop the
                            // remaining addresses from being tried.
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "{0}.{1}{2}Failed to start connection to endpoint: {3}. Error: {4}", nameof(SniTcpHandle),
                                nameof(ParallelConnect), EventType.INFO, address, e);
                            lastError = e;
                            if (socket != null)
                            {
                                sockets.Remove(socket);
                                socket.Dispose();
                            }
                        }
                    }

                    // The code between here and Socket.Select is all for setting up the Socket.Select method.
                    // https://github.com/dotnet/SqlClient/issues/826#issuecomment-736224118
                    // Socket.Select is used because it supports timeouts, while Socket.Connect does not
                    // Socket.Select also allows us to wait for multiple sockets using a single thread
                    // Socket.Select will return as soon any any socket in the list meets read/write/error

                    List<Socket> socketsInFlight = new List<Socket>(sockets.Count);
                    socketsInFlight.AddRange(sockets.Keys);
                    int socketSelectTimeout;
                    List<Socket> checkReadLst = new(socketsInFlight.Count);
                    List<Socket> checkWriteLst = new(socketsInFlight.Count);
                    List<Socket> checkErrorLst = new(socketsInFlight.Count);

                    // Each time the loop repeats, we will either end with a connected socket or an errored socket
                    // A connected socket results in all other sockets getting disposed and returning that socket
                    // An errored socket results in that socket being removed from socketsInFlight and repeating the loop
                    while (connectedSocket == null && socketsInFlight.Count > 0 && !timeout.IsExpired)
                    {
                        try
                        {
                            // Repeating Socket.Select several times if our timeout is greater
                            // than int.MaxValue microseconds because of
                            // https://github.com/dotnet/SqlClient/pull/1029#issuecomment-875364044
                            // which states that Socket.Select can't handle timeouts greater than int.MaxValue microseconds
                            do
                            { // timeout loop for when select timed out but no sockets have changed state
                              // Socket.Select timeout is in microseconds and can only handle up to int.MaxValue
                              // This means our connection timeout can be greater than the max select timeout
                                socketSelectTimeout =
                                    checked((int)(Math.Min(timeout.MillisecondsRemainingInt, int.MaxValue / 1000) * 1000));

                                checkReadLst.Clear();
                                checkReadLst.AddRange(socketsInFlight);
                                checkWriteLst.Clear();
                                checkWriteLst.AddRange(socketsInFlight);
                                checkErrorLst.Clear();
                                checkErrorLst.AddRange(socketsInFlight);

                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                    "Watching pending sockets during the remaining timeout of {0} microseconds.",
                                    socketSelectTimeout);

                                // Socket.Select will return as soon as any socket is readable, writable, or errored
                                Socket.Select(checkReadLst, checkWriteLst, checkErrorLst, socketSelectTimeout);
                                // nothing selected means select timed out
                            } while (checkReadLst.Count == 0 && checkWriteLst.Count == 0 && checkErrorLst.Count == 0 && !timeout.IsExpired);
                            foreach (Socket socket in checkErrorLst)
                            {
                                // Retrieve the socket error code
                                int socketErrorCode = (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error);
                                SocketError socketError = (SocketError)socketErrorCode;

                                // Log any failed sockets
                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                "Socket connection failed for {0}. SocketError: {1} ({2})",
                                sockets[socket], socketError, socketErrorCode);

                                lastError = new SocketException(socketErrorCode);
                            }

                        }
                        catch (SocketException e)
                        {
                            // Socket.Select can throw if one of the sockets has issues. That socket will be in checkErrorLst.
                            // Log the error and let that socket be removed from socketsInFlight below.
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "{0}.{1}{2}THIS EXCEPTION IS BEING SWALLOWED: {3}", nameof(SniTcpHandle), nameof(ParallelConnect), EventType.ERR, e);
                            lastError = e;
                        }

                        if (timeout.IsExpired)
                        {
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "{0}.{1}{2}ParallelConnect timeout expired.", nameof(SniTcpHandle), nameof(ParallelConnect), EventType.INFO);
                            // We will throw below after cleanup
                            break;
                        }

                        // As the client, we only care about the write list
                        foreach (Socket s in checkWriteLst)
                        {
                            // workaround: false positive socket.Connected on linux: https://github.com/dotnet/runtime/issues/55538
                            if (!checkErrorLst.Contains(s) && s.Connected)
                            {
                                connectedSocket = s;
                                SqlClientEventSource.Log.TrySNITraceEvent(nameof(SniTcpHandle), EventType.INFO,
                                    "Connected to endpoint: {0}", connectedSocket.RemoteEndPoint);
                                connectedSocket.Blocking = true;
                                string iPv4String = null;
                                string iPv6String = null;
                                if (connectedSocket.AddressFamily == AddressFamily.InterNetwork)
                                {
                                    iPv4String = ((IPEndPoint)connectedSocket.RemoteEndPoint).Address.ToString();
                                }
                                else
                                {
                                    iPv6String = ((IPEndPoint)connectedSocket.RemoteEndPoint).Address.ToString();
                                }
                                pendingDNSInfo = new SQLDNSInfo(cachedFQDN, iPv4String, iPv6String, port.ToString());
                                break;
                            }
                        }

                        if (connectedSocket == null)
                        {
                            // Remove any remaining (unsuccessful) sockets from socketsInFlight so that we
                            // loop again on any remaining socketsInFlight

                            foreach (Socket socket in checkErrorLst)
                            {
                                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                    "{0}.{1}{2}Failed to connect to endpoint: {3}. Error: {4}", nameof(SniTcpHandle),
                                    nameof(ParallelConnect), EventType.INFO, sockets[socket], lastError);
                                socketsInFlight.Remove(socket);
                            }
                            // Read/write lists could contain sockets that indicated Connected == false above
                            checkWriteLst.AddRange(checkReadLst);
                            foreach (Socket socket in checkWriteLst)
                            {
                                SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                    "{0}.{1}{2}Failed to connect to endpoint: {3}. Error: {4}", nameof(SniTcpHandle),
                                    nameof(ParallelConnect), EventType.INFO, sockets[socket], lastError);
                                socketsInFlight.Remove(socket);
                            }
                        }
                    }
                }
                catch
                {
                    // Let the finally block dispose every socket, including a selected one.
                    connectedSocket = null;
                    throw;
                }
                finally
                {
                    // Dispose unused sockets
                    foreach (Socket socket in sockets.Keys)
                    {
                        if (socket != connectedSocket)
                        {
                            SqlClientEventSource.Log.TryAdvancedTraceEvent(
                                "{0}.{1}{2}Disposing non-selected socket for endpoint: {3}", nameof(SniTcpHandle),
                                nameof(ParallelConnect), EventType.INFO, sockets[socket]);
                            socket.Dispose();
                        }
                    }
                }

                if (connectedSocket == null)
                {
                    if (timeout.IsExpired)
                    {
                        throw new Win32Exception(
                            TdsEnums.SNI_WAIT_TIMEOUT,
                            StringsHelper.GetString(Strings.SQL_ConnectTimeout));
                    }

                    SqlClientEventSource.Log.TryAdvancedTraceEvent(
                        "{0}.{1}{2} No socket connections succeeded. Last error: {3}",
                        nameof(SniTcpHandle), nameof(ParallelConnect), EventType.ERR, lastError);

                    if (lastError != null)
                    {
                        throw lastError;
                    }
                }

                return connectedSocket;
            }
        }
    }
}
