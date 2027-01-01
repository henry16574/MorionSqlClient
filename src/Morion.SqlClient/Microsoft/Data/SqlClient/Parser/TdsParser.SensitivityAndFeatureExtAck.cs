// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Interop.Common.Sni;
using Microsoft.Data.Common;
using Microsoft.Data.Common.ConnectionString;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.DataClassification;
using Microsoft.Data.SqlClient.Parser.Login;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.Utilities;
using Microsoft.SqlServer.Server;


namespace Microsoft.Data.SqlClient.Parser
{
    internal sealed partial class TdsParser
    {

        private TdsOperationStatus TryReadSensitivityLabel(TdsParserStateObject stateObj, out string label, out string id)
        {
            label = string.Empty;
            id = string.Empty;

            TdsOperationStatus result = TryReadByteString(stateObj, out label);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = TryReadByteString(stateObj, out id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryReadSensitivityInformationType(TdsParserStateObject stateObj, out string informationType, out string id)
        {
            informationType = string.Empty;
            id = string.Empty;

            TdsOperationStatus result = TryReadByteString(stateObj, out informationType);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = TryReadByteString(stateObj, out id);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessDataClassification(TdsParserStateObject stateObj, out SensitivityClassification sensitivityClassification)
        {
            if (DataClassificationVersion == 0)
            {
                throw SQL.ParsingError(ParsingErrorState.DataClassificationNotExpected);
            }

            sensitivityClassification = null;

            // get the labels
            TdsOperationStatus result = stateObj.TryReadUInt16(out ushort numLabels);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<Label> labels = new List<Label>(numLabels);
            for (ushort i = 0; i < numLabels; i++)
            {
                result = TryReadSensitivityLabel(stateObj, out string label, out string id);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                labels.Add(new Label(label, id));
            }

            // get the information types
            result = stateObj.TryReadUInt16(out ushort numInformationTypes);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<InformationType> informationTypes = new List<InformationType>(numInformationTypes);
            for (ushort i = 0; i < numInformationTypes; i++)
            {
                result = TryReadSensitivityInformationType(stateObj, out string informationType, out string id);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                informationTypes.Add(new InformationType(informationType, id));
            }

            // get sensitivity rank
            int sensitivityRank = (int)SensitivityRank.NOT_DEFINED;
            if (DataClassificationVersion > TdsEnums.DATA_CLASSIFICATION_VERSION_WITHOUT_RANK_SUPPORT)
            {
                result = stateObj.TryReadInt32(out sensitivityRank);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (!Enum.IsDefined(typeof(SensitivityRank), sensitivityRank))
                {
                    return TdsOperationStatus.InvalidData;
                }
            }

            // get the per column classification data (corresponds to order of output columns for query)
            result = stateObj.TryReadUInt16(out ushort numResultColumns);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            List<ColumnSensitivity> columnSensitivities = new List<ColumnSensitivity>(numResultColumns);
            for (ushort columnNum = 0; columnNum < numResultColumns; columnNum++)
            {
                // get sensitivity properties for all the different sources which were used in generating the column output
                result = stateObj.TryReadUInt16(out ushort numSources);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                List<SensitivityProperty> sensitivityProperties = new List<SensitivityProperty>(numSources);
                for (ushort sourceNum = 0; sourceNum < numSources; sourceNum++)
                {
                    // get the label index and then lookup label to use for source
                    result = stateObj.TryReadUInt16(out ushort labelIndex);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    Label label = null;
                    if (labelIndex != ushort.MaxValue)
                    {
                        if (labelIndex >= labels.Count)
                        {
                            throw SQL.ParsingError(ParsingErrorState.DataClassificationInvalidLabelIndex);
                        }
                        label = labels[labelIndex];
                    }

                    // get the information type index and then lookup information type to use for source
                    result = stateObj.TryReadUInt16(out ushort informationTypeIndex);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                    InformationType informationType = null;
                    if (informationTypeIndex != ushort.MaxValue)
                    {
                        if (informationTypeIndex >= informationTypes.Count)
                        {
                            throw SQL.ParsingError(ParsingErrorState.DataClassificationInvalidInformationTypeIndex);
                        }
                        informationType = informationTypes[informationTypeIndex];
                    }

                    // get sensitivity rank
                    int sensitivityRankProperty = (int)SensitivityRank.NOT_DEFINED;
                    if (DataClassificationVersion > TdsEnums.DATA_CLASSIFICATION_VERSION_WITHOUT_RANK_SUPPORT)
                    {
                        result = stateObj.TryReadInt32(out sensitivityRankProperty);
                        if (result != TdsOperationStatus.Done)
                        {
                            return result;
                        }
                        if (!Enum.IsDefined(typeof(SensitivityRank), sensitivityRankProperty))
                        {
                            return TdsOperationStatus.InvalidData;
                        }
                    }

                    // add sensitivity properties for the source
                    sensitivityProperties.Add(new SensitivityProperty(label, informationType, (SensitivityRank)sensitivityRankProperty));
                }
                columnSensitivities.Add(new ColumnSensitivity(sensitivityProperties));
            }

            sensitivityClassification = new SensitivityClassification(labels, informationTypes, columnSensitivities, (SensitivityRank)sensitivityRank);
            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessResColSrcs(TdsParserStateObject stateObj, int tokenLength)
        {
            return stateObj.TrySkipBytes(tokenLength);
        }

        private TdsOperationStatus TryProcessSessionState(TdsParserStateObject stateObj, int length, SessionData sdata)
        {
            if (length < 5)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.SessionStateLengthTooShort, length);
            }
            if (length > TdsEnums.MaxTokenDataLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, length);
            }
            uint seqNum;
            TdsOperationStatus result = stateObj.TryReadUInt32(out seqNum);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (seqNum == uint.MaxValue)
            {
                _connHandler.DoNotPoolThisConnection();
            }
            byte status;
            result = stateObj.TryReadByte(out status);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            if (status > 1)
            {
                throw SQL.ParsingErrorStatus(ParsingErrorState.SessionStateInvalidStatus, status);
            }
            bool recoverable = status != 0;
            length -= 5;
            while (length > 0)
            {
                byte stateId;
                result = stateObj.TryReadByte(out stateId);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                int stateLen;
                byte stateLenByte;
                result = stateObj.TryReadByte(out stateLenByte);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
                if (stateLenByte < 0xFF)
                {
                    stateLen = stateLenByte;
                }
                else
                {
                    result = stateObj.TryReadInt32(out stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                if (stateLen < 0 || stateLen > TdsEnums.MaxTokenDataLength)
                {
                    throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, stateLen);
                }
                byte[] buffer = null;
                lock (sdata._deltaLock)
                {
                    if (sdata._delta[stateId] == null)
                    {
                        buffer = new byte[stateLen];
                        sdata._delta[stateId] = new SessionStateRecord { _version = seqNum, _dataLength = stateLen, _data = buffer, _recoverable = recoverable };
                        sdata._deltaDirty = true;
                        if (!recoverable)
                        {
                            checked
                            {
                                sdata._unrecoverableStatesCount++;
                            }
                        }
                    }
                    else
                    {
                        if (sdata._delta[stateId]._version <= seqNum)
                        {
                            SessionStateRecord sv = sdata._delta[stateId];
                            sv._version = seqNum;
                            sv._dataLength = stateLen;
                            if (sv._recoverable != recoverable)
                            {
                                if (recoverable)
                                {
                                    Debug.Assert(sdata._unrecoverableStatesCount > 0, "Unrecoverable states count >0");
                                    sdata._unrecoverableStatesCount--;
                                }
                                else
                                {
                                    checked
                                    {
                                        sdata._unrecoverableStatesCount++;
                                    }
                                }
                                sv._recoverable = recoverable;
                            }
                            buffer = sv._data;
                            if (buffer.Length < stateLen)
                            {
                                buffer = new byte[stateLen];
                                sv._data = buffer;
                            }
                        }
                    }
                }

                if (buffer != null)
                {
                    result = stateObj.TryReadByteArray(buffer, stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }
                else
                {
                    result = stateObj.TrySkipBytes(stateLen);
                    if (result != TdsOperationStatus.Done)
                    {
                        return result;
                    }
                }

                if (stateLenByte < 0xFF)
                {
                    length -= 2 + stateLen;
                }
                else
                {
                    length -= 6 + stateLen;
                }
            }
            sdata.AssertUnrecoverableStateCountIsCorrect();

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessLoginAck(TdsParserStateObject stateObj)
        {
            // read past interface type and version
            TdsOperationStatus result = stateObj.TrySkipBytes(1);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Span<byte> b = stackalloc byte[TdsEnums.VERSION_SIZE];
            result = stateObj.TryReadByteArray(b, b.Length);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            // When connecting to SQL Server 2000, the TDS version sent
            // by the client would be a completely different value to the
            // TDS version received by the server.
            // From SQL Server 2000 SP1, the TDS version is identical. As
            // an artifact of this historical difference, the client sends
            // its TDS version to the server in a little-endian layout, and
            // receives the server's TDS version in a big-endian layout.
            // Reference: MS-TDS, 2.2.7.14, footnote on TDSVersion field.
            uint tdsVersion = BinaryPrimitives.ReadUInt32BigEndian(b);

            ADP.ValidateTdsVersion(tdsVersion);

            stateObj._outBytesUsed = stateObj._outputHeaderLen;
            byte len;
            result = stateObj.TryReadByte(out len);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TrySkipBytes(len * ADP.CharSize);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte majorVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte minorVersion);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte buildNumHi);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out byte buildNumLo);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            ushort buildNumber = (ushort)((buildNumHi << 8) | buildNumLo);

            Capabilities.ServerMajorVersion = majorVersion;
            Capabilities.ServerMinorVersion = minorVersion;
            Capabilities.ServerBuildNumber = buildNumber;
            Capabilities.TdsVersion = tdsVersion;

            Debug.Assert(_state == TdsParserState.OpenNotLoggedIn, "ProcessLoginAck called with state not TdsParserState.OpenNotLoggedIn");
            _state = TdsParserState.OpenLoggedIn;

            {
                if (_fMARS)
                {
                    _resetConnectionEvent = new AutoResetEvent(true);
                }
            }

            // Fail if SSE UserInstance and we have not received this info.
            if (_connHandler.ConnectionOptions.UserInstance &&
                string.IsNullOrEmpty(_connHandler.InstanceName))
            {
                stateObj.AddError(new SqlError(0, 0, TdsEnums.FATAL_ERROR_CLASS, Server, SQLMessage.UserInstanceFailure(), "", 0));
                ThrowExceptionAndWarning(stateObj);
            }

            return TdsOperationStatus.Done;
        }

        private TdsOperationStatus TryProcessFedAuthInfo(TdsParserStateObject stateObj, int tokenLen, out SqlFedAuthInfo sqlFedAuthInfo)
        {
            sqlFedAuthInfo = null;
            string spn = null;
            string stsUrl = null;

            // Skip reading token length, since it has already been read in caller
            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> FEDAUTHINFO token stream length = {0}", tokenLen);
            if (tokenLen < sizeof(uint))
            {
                // the token must at least contain a DWORD indicating the number of info IDs
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream length too short for CountOfInfoIDs.");
                throw SQL.ParsingErrorLength(ParsingErrorState.FedAuthInfoLengthTooShortForCountOfInfoIds, tokenLen);
            }
            if (tokenLen > TdsEnums.MaxTokenDataLength)
            {
                throw SQL.ParsingErrorLength(ParsingErrorState.CorruptedTdsStream, tokenLen);
            }

            // read how many FedAuthInfo options there are
            uint optionsCount;
            if (stateObj.TryReadUInt32(out optionsCount) != TdsOperationStatus.Done)
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read CountOfInfoIDs in FEDAUTHINFO token stream.");
                throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadCountOfInfoIds);
            }
            tokenLen -= sizeof(uint); // remaining length is shortened since we read optCount
            if (SqlClientEventSource.Log.IsAdvancedTraceOn())
            {
                SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> CountOfInfoIDs = {0}", optionsCount.ToString(CultureInfo.InvariantCulture));
            }
            if (tokenLen > 0)
            {
                // read the rest of the token
                byte[] tokenData = new byte[tokenLen];
                int totalRead = 0;
                TdsOperationStatus successfulRead = stateObj.TryReadByteArray(tokenData, tokenLen, out totalRead);
                if (SqlClientEventSource.Log.IsAdvancedTraceOn())
                {
                    SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> Read rest of FEDAUTHINFO token stream: {0}", BitConverter.ToString(tokenData, 0, totalRead));
                }
                if (successfulRead != TdsOperationStatus.Done || totalRead != tokenLen)
                {
                    SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read FEDAUTHINFO token stream. Attempted to read {0} bytes, actually read {1}", tokenLen, totalRead);
                    throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadTokenStream);
                }

                // each FedAuthInfoOpt is 9 bytes:
                //    1 byte for FedAuthInfoID
                //    4 bytes for FedAuthInfoDataLen
                //    4 bytes for FedAuthInfoDataOffset
                // So this is the index in tokenData for the i-th option
                const uint optionSize = 9;

                // the total number of bytes for all FedAuthInfoOpts together
                uint totalOptionsSize = checked(optionsCount * optionSize);

                for (uint i = 0; i < optionsCount; i++)
                {
                    uint currentOptionOffset = checked(i * optionSize);

                    byte id = tokenData[currentOptionOffset];
                    uint dataLen = BinaryPrimitives.ReadUInt32LittleEndian(tokenData.AsSpan(checked((int)(currentOptionOffset + 1))));
                    uint dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(tokenData.AsSpan(checked((int)(currentOptionOffset + 5))));
                    if (SqlClientEventSource.Log.IsAdvancedTraceOn())
                    {
                        SqlClientEventSource.Log.AdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> FedAuthInfoOpt: ID={0}, DataLen={1}, Offset={2}", id, dataLen.ToString(CultureInfo.InvariantCulture), dataOffset.ToString(CultureInfo.InvariantCulture));
                    }

                    // offset is measured from optCount, so subtract to make offset measured
                    // from the beginning of tokenData
                    checked
                    {
                        dataOffset -= sizeof(uint);
                    }

                    // if dataOffset points to a region within FedAuthInfoOpt or after the end of the token, throw
                    if (dataOffset < totalOptionsSize || dataOffset >= tokenLen)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FedAuthInfoDataOffset points to an invalid location.");
                        throw SQL.ParsingErrorOffset(ParsingErrorState.FedAuthInfoInvalidOffset, unchecked((int)dataOffset));
                    }

                    // try to read data and throw if the arguments are bad, meaning the server sent us a bad token
                    string data;
                    try
                    {
                        data = System.Text.Encoding.Unicode.GetString(tokenData, checked((int)dataOffset), checked((int)dataLen));
                    }
                    catch (ArgumentOutOfRangeException e)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> Failed to read FedAuthInfoData.");
                        throw SQL.ParsingError(ParsingErrorState.FedAuthInfoFailedToReadData, e);
                    }
                    catch (ArgumentException e)
                    {
                        SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FedAuthInfoData is not in unicode format.");
                        throw SQL.ParsingError(ParsingErrorState.FedAuthInfoDataNotUnicode, e);
                    }
                    SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> FedAuthInfoData: {0}", data);

                    // Store data in temporaries.
                    switch ((TdsEnums.FedAuthInfoId)id)
                    {
                        case TdsEnums.FedAuthInfoId.Spn:
                            spn = data;
                            break;

                        case TdsEnums.FedAuthInfoId.Stsurl:
                            stsUrl = data;
                            break;

                        default:
                            SqlClientEventSource.Log.TryAdvancedTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ADV> Ignoring unknown federated authentication info option: {0}", id);
                            break;
                    }
                }
            }
            else
            {
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream is not long enough to contain the data it claims to.");
                throw SQL.ParsingErrorLength(ParsingErrorState.FedAuthInfoLengthTooShortForData, tokenLen);
            }

            if (string.IsNullOrWhiteSpace(spn) || string.IsNullOrWhiteSpace(stsUrl))
            {
                // We should be receiving both stsurl and spn
                SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo|ERR> FEDAUTHINFO token stream does not contain both STSURL and SPN.");
                throw SQL.ParsingError(ParsingErrorState.FedAuthInfoDoesNotContainStsurlAndSpn);
            }

            sqlFedAuthInfo = new(spn, stsUrl);
            SqlClientEventSource.Log.TryTraceEvent("<sc.TdsParser.TryProcessFedAuthInfo> Processed FEDAUTHINFO token stream: {0}", sqlFedAuthInfo);

            return TdsOperationStatus.Done;
        }

        internal TdsOperationStatus TryProcessError(byte token, TdsParserStateObject stateObj, SqlCommand command, out SqlError error)
        {
            ushort shortLen;
            byte byteLen;
            int number;
            byte state;
            byte errorClass;

            error = null;

            TdsOperationStatus result = stateObj.TryReadInt32(out number);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out state);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            result = stateObj.TryReadByte(out errorClass);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            Debug.Assert(((errorClass >= TdsEnums.MIN_ERROR_CLASS) && token == TdsEnums.SQLERROR) ||
                          ((errorClass < TdsEnums.MIN_ERROR_CLASS) && token == TdsEnums.SQLINFO), "class and token don't match!");

            result = stateObj.TryReadUInt16(out shortLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            string message;
            result = stateObj.TryReadString(shortLen, out message);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            string server;

            // MDAC bug #49307 - server sometimes does not send over server field! In those cases
            // we will use our locally cached value.
            if (byteLen == 0)
            {
                server = _server;
            }
            else
            {
                result = stateObj.TryReadString(byteLen, out server);
                if (result != TdsOperationStatus.Done)
                {
                    return result;
                }
            }

            result = stateObj.TryReadByte(out byteLen);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            string procedure;
            result = stateObj.TryReadString(byteLen, out procedure);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }

            int line;

            result = stateObj.TryReadInt32(out line);
            if (result != TdsOperationStatus.Done)
            {
                return result;
            }
            int batchIndex = -1;
            if (command != null)
            {
                batchIndex = command.GetCurrentBatchIndex();
            }
            error = new SqlError(number, state, errorClass, _server, message, procedure, line, exception: null, batchIndex: batchIndex);
            return TdsOperationStatus.Done;
        }
    }
}
