using System.Collections.Generic;
using System.Formats.Nrbf;
using System.IO;
using System.Reflection.Metadata;

namespace GameRes.Formats.Unity
{
    internal static class SpVmIndex
    {
        const int MaxBytes = 64 * 1024 * 1024;

        public static List<LinkerInfo> Read (Stream input, long dataLength)
        {
            // An INF inside another archive may be a non-seekable decompressor.
            if (!input.CanSeek)
            {
                using var copy = new MemoryStream();
                var buffer = new byte[81920];
                int count;
                while ((count = input.Read (buffer, 0, buffer.Length)) != 0)
                {
                    if (copy.Length + count > MaxBytes)
                        return null;
                    copy.Write (buffer, 0, count);
                }
                copy.Position = 0;
                return Read (copy, dataLength);
            }
            if (input.Length - input.Position is <= 0 or > MaxBytes)
                return null;

            if (NrbfDecoder.Decode (input, leaveOpen: true) is not ClassRecord list
                || list.TypeName.AssemblyName?.Name != "mscorlib"
                || !list.TypeName.IsConstructedGenericType
                || list.TypeName.GetGenericTypeDefinition().FullName != "System.Collections.Generic.List`1"
                || list.TypeName.GetGenericArguments() is not [var element] || !IsLinkerInfo (element)
                || !list.HasMember ("_size") || list.GetRawValue ("_size") is not int size
                || !ArchiveFormat.IsSaneCount (size)
                || !list.HasMember ("_items") || list.GetRawValue ("_items") is not SZArrayRecord<SerializationRecord> items
                || !IsLinkerInfo (items.TypeName.GetElementType())
                || items.Length < size || items.Length > 0x40000)
                return null;

            // List<T> can have spare capacity (including null slots). Only the
            // first _size records describe actual entries in the paired DAT.
            var records = items.GetArray();
            var result = new List<LinkerInfo> (size);
            for (int i = 0; i < size; ++i)
            {
                if (records[i] is not ClassRecord item || !IsLinkerInfo (item.TypeName)
                    || Field (item, "name") is not string name || name.Length is 0 or > 32767 || name.Contains ('\0')
                    || Field (item, "offset") is not int offset || offset < 0
                    || Field (item, "size") is not int length || length < 0 || offset > dataLength - length)
                    return null;
                result.Add (new LinkerInfo { name = name, offset = offset, size = length });
            }
            return result;
        }

        static bool IsLinkerInfo (TypeName type) =>
            type.FullName == "SpVM.Library.LinkerInfo" && type.AssemblyName?.Name == "Assembly-CSharp";

        static object Field (ClassRecord item, string name)
        {
            string backing = "<" + name + ">k__BackingField";
            if (item.HasMember (backing))
                return item.GetRawValue (backing);
            return item.HasMember (name) ? item.GetRawValue (name) : null;
        }
    }
}
