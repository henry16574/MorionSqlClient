using System;
using System.IO;
using Microsoft.SqlServer.Server;
using Morion.SqlClient;

#nullable enable

namespace Microsoft.Data.SqlClient.Server
{
    /// <summary>
    /// Zero-reflection UDT serialization adapter backed exclusively by <see cref="SqlUdtRegistry"/>.
    /// </summary>
    internal static class SerializationHelperSql9
    {
        internal static int SizeInBytes(Type t)
        {
            SqlUdtRegistration reg = SqlUdtRegistry.GetRequired(t);
            return reg.MaxByteSize;
        }

        internal static int SizeInBytes(object instance)
        {
            if (instance is null)
            {
                throw new ArgumentNullException(nameof(instance));
            }

            SqlUdtRegistration reg = SqlUdtRegistry.GetRequired(instance.GetType());
            return reg.GetSizeInBytes(instance);
        }

        internal static int GetUdtMaxLength(Type t)
        {
            SqlUdtRegistration reg = SqlUdtRegistry.GetRequired(t);
            return reg.MaxByteSize;
        }

        internal static object?[]? GetNewBindings(Type t) => null;

        internal static void Serialize(Stream s, object instance)
        {
            if (s is null)
            {
                throw new ArgumentNullException(nameof(s));
            }

            if (instance is null)
            {
                throw new ArgumentNullException(nameof(instance));
            }

            SqlUdtRegistration reg = SqlUdtRegistry.GetRequired(instance.GetType());
            reg.Serialize(s, instance);
        }

        internal static object Deserialize(Stream s, Type? resultType)
        {
            if (s is null)
            {
                throw new ArgumentNullException(nameof(s));
            }

            if (resultType is null)
            {
                throw new ArgumentNullException(nameof(resultType));
            }

            SqlUdtRegistration reg = SqlUdtRegistry.GetRequired(resultType);
            return reg.Deserialize(s);
        }
    }
}
