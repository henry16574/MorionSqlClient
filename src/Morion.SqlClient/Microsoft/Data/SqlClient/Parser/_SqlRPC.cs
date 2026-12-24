// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.Data.SqlClient.Parser;

internal sealed class _SqlRPC
{
    internal string rpcName;
    internal ushort ProcID;       // Used instead of name
    internal ushort options;

    internal bool useInlineExecSql;
    internal string sysCommandText;
    internal string sysParamList;

    internal SqlParameter[] systemParams;
    internal byte[] systemParamOptions;
    internal int systemParamCount;

    internal SqlParameterCollection userParams;
    internal long[] userParamMap;
    internal int userParamCount;

    internal int? recordsAffected;
    internal int cumulativeRecordsAffected;

    internal int errorsIndexStart;
    internal int errorsIndexEnd;
    internal SqlErrorCollection errors;

    internal int warningsIndexStart;
    internal int warningsIndexEnd;
    internal SqlErrorCollection warnings;

    internal bool needsFetchParameterEncryptionMetadata;

    internal SqlBatchCommand batchCommand;

    internal string GetCommandTextOrRpcName()
    {
        if (TdsEnums.RPC_PROCID_EXECUTESQL == ProcID)
        {
            return useInlineExecSql ? sysCommandText : (string)systemParams[0].Value;
        }
        else
        {
            return rpcName;
        }
    }

    internal void ResetForPool()
    {
        rpcName = null;
        ProcID = 0;
        options = 0;
        useInlineExecSql = false;
        sysCommandText = null;
        sysParamList = null;
        if (systemParams is not null)
        {
            for (int i = 0; i < systemParamCount && i < systemParams.Length; i++)
            {
                systemParams[i].Value = null;
            }
        }
        systemParamCount = 0;
        userParams = null;
        userParamCount = 0;
        recordsAffected = null;
        cumulativeRecordsAffected = 0;
        errorsIndexStart = 0;
        errorsIndexEnd = 0;
        errors = null;
        warningsIndexStart = 0;
        warningsIndexEnd = 0;
        warnings = null;
        needsFetchParameterEncryptionMetadata = false;
        batchCommand = null;
    }

    internal SqlParameter GetParameterByIndex(int index, out byte options)
    {
        SqlParameter retval;

        if (index < systemParamCount)
        {
            retval = systemParams[index];
            options = systemParamOptions[index];
        }
        else
        {
            long data = userParamMap[index - systemParamCount];
            int paramIndex = (int)(data & int.MaxValue);
            options = (byte)((data >> 32) & 0xFF);
            retval = userParams[paramIndex];
        }
        return retval;
    }
}
