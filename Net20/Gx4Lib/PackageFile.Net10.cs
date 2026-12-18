//! \file       PackageFile.Net10.cs
//! \brief      Unity GX4Lib index reader.
//
// Copyright (C) 2018 by morkt
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to
// deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or
// sell copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
// IN THE SOFTWARE.
//

// GX4Lib's external indexes are NRBF records, not GARbro's scheme database.
// Keep the legacy Net20 public API without loading any types from the index.
using System;
using System.Formats.Nrbf;
using System.IO;
using System.Reflection.Metadata;

namespace GameRes.Gx4Lib
{
    public class PackageFile
    {
        const int MaxIndexBytes = 64 * 1024 * 1024;
        const int MaxEntries = 0x40000; // Match ArchiveFormat.IsSaneCount.
        const string HeaderType = "GX4.PackageFile`1+PFHeader";

        public PFHeaders Deserialize (Stream input)
        {
            ArgumentNullException.ThrowIfNull (input);
            // ArcView passes a bounded, seekable slice. Also bound other callers
            // before decoding so advertised record counts cannot dictate allocations.
            if (!input.CanSeek)
            {
                using var copy = new MemoryStream();
                var buffer = new byte[81920];
                int count;
                while ((count = input.Read (buffer, 0, buffer.Length)) != 0)
                {
                    if (copy.Length + count > MaxIndexBytes)
                        return null;
                    copy.Write (buffer, 0, count);
                }
                copy.Position = 0;
                return Deserialize (copy);
            }

            long indexSize = input.Length - input.Position;
            if (indexSize <= 0 || indexSize > MaxIndexBytes)
                return null;

            if (NrbfDecoder.Decode (input, leaveOpen: true) is not ClassRecord root
                || !root.HasMember ("headers")
                || root.GetRawValue ("headers") is not SZArrayRecord<SerializationRecord> entries
                || entries.Length <= 0 || entries.Length >= MaxEntries)
                return null;

            var kind = GetAssetType (root.TypeName, HeaderType + "s");
            if (kind == null || GetAssetType (entries.TypeName.GetElementType(), HeaderType) != kind)
                return null;

            var headers = new PFHeader[entries.Length];
            int i = 0;
            foreach (var record in entries.GetArray())
            {
                if (record is not ClassRecord entry
                    || GetAssetType (entry.TypeName, HeaderType) != kind
                    || !entry.HasMember ("FileName") || entry.GetRawValue ("FileName") is not string name
                    || !entry.HasMember ("readStartBytePos") || entry.GetRawValue ("readStartBytePos") is not long start
                    || !entry.HasMember ("ByteLength") || entry.GetRawValue ("ByteLength") is not long size)
                    return null;

                // ArcDAT adds the index prefix and narrows ByteLength to UInt32.
                // Only the caller knows the full archive length.
                if (name.Length is 0 or > 32767 || name.Contains ('\0') || start < 0 || size < 0
                    || size > uint.MaxValue || start > long.MaxValue - indexSize - 4 - size)
                    return null;
                headers[i++] = new PFHeader { FileName = name, readStartBytePos = start, ByteLength = size };
            }

            PFHeaders result = kind switch
            {
                "UnityEngine.AudioClip" => new PFAudioHeaders(),
                "UnityEngine.Texture2D" => new PFImageHeaders(),
                _ => new PFHeaders()
            };
            result.headers = headers;
            return result;
        }

        static string GetAssetType (TypeName type, string expected)
        {
            if (type.AssemblyName?.Name != "GX4Lib" || !type.IsConstructedGenericType
                || type.GetGenericTypeDefinition().FullName != expected)
                return null;
            var args = type.GetGenericArguments();
            return args.Length == 1 ? args[0].FullName : null;
        }
    }

    [Serializable]
    public class PFHeader
    {
        public string   FileName;
        public long     readStartBytePos;
        public long     ByteLength;
    }

    [Serializable]
    public class PFHeaders
    {
        public PFHeader[] headers;
    }

    [Serializable]
    public class PFAudioHeaders : PFHeaders
    {
    }

    [Serializable]
    public class PFImageHeaders : PFHeaders
    {
    }
}
