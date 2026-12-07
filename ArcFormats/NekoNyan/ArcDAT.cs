//! \file       ArcDAT.cs
//! \date       2026-9-13
//! \brief      NekoNyan Unity Engine Resource Archive
//
// Copyright (C) 2026 by morkt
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

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using CommunityToolkit.HighPerformance;

namespace GameRes.Formats.NekoNyan
{
    internal class NekoNyanDATArchiveV1 : ArcFile
    {
        public readonly ArchiveCryptoBase Crypto;
        public NekoNyanDATArchiveV1(ArcView arc, ArchiveFormat impl, ICollection<Entry> dir, ArchiveCryptoBase crypto)
            :base (arc, impl, dir)
        {
            this.Crypto = crypto;
        }
    }

    internal class NekoNyanDATEntryV1 : Entry
    {
        public uint Key { get; set; }

        public bool CheckValidRange(long maxOffset)
        {
            return this.Offset <= maxOffset && this.Size <= maxOffset && this.Offset <= maxOffset - this.Size;
        }
    }

    [Export(typeof(ArchiveFormat))]
    public class NekoNyanDATOpenerV1 : ArchiveFormat
    {
        public override string Tag => "DAT/NekoNyan";
        public override string Description => "NekoNyan Unity Engine Resource Archive";
        public override uint Signature => 0u;
        public override bool IsHierarchic => true;
        public override bool CanWrite => false;

        public NekoNyanDATOpenerV1()
        {
            Extensions = new string[] { "dat" };
        }

        public override ArcFile TryOpen(ArcView file)
        {
            if (file.MaxOffset <= 1024)
            {
                return null;
            }

            ArchiveCryptoBase hint = QueryTitle(file.Name);
            if (hint != null)
            {
                ArcFile arc = TryBuildArchive(file, hint);
                if (arc != null)
                {
                    return arc;
                }
            }

            foreach (ArchiveCryptoBase crypto in ArchiveCryptoBase.Variants)
            {
                if (ReferenceEquals(crypto, hint))
                {
                    continue;
                }
                ArcFile arc = TryBuildArchive(file, crypto);
                if (arc != null)
                {
                    return arc;
                }
            }

            return null;
        }

        private ArcFile TryBuildArchive(ArcView file, ArchiveCryptoBase crypto)
        {
            if (!crypto.Load(file, out List<ArchiveCryptoBase.FileEntry> entries) || entries is null || entries.Count == 0)
            {
                return null;
            }

            long dataStart = entries[0].Offset;
            List<Entry> dir = new List<Entry>(entries.Count);
            foreach (ArchiveCryptoBase.FileEntry fe in entries)
            {
                NekoNyanDATEntryV1 nnde = Create<NekoNyanDATEntryV1>(fe.FileName);
                nnde.Offset = fe.Offset;
                nnde.Size = fe.Size;
                nnde.Key = fe.Key;

                if (nnde.Offset < dataStart || !nnde.CheckValidRange(file.MaxOffset))
                {
                    return null;
                }

                dir.Add(nnde);
            }

            return new NekoNyanDATArchiveV1(file, this, dir, crypto);
        }

        public override Stream OpenEntry(ArcFile arc, Entry entry)
        {
            if (!(arc is NekoNyanDATArchiveV1 nnarc) || !(entry is NekoNyanDATEntryV1 e))
            {
                return base.OpenEntry(arc, entry);
            }

            byte[] data = arc.File.View.ReadBytes(entry.Offset, entry.Size);
            nnarc.Crypto.DecryptData(data, e.Key);
            return new BinMemoryStream(data, entry.Name);
        }

        private static ArchiveCryptoBase QueryTitle(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            string dir;
            try
            {
                dir = Path.GetDirectoryName(path);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is PathTooLongException)
            {
                return null;
            }

            while (!string.IsNullOrEmpty(dir))
            {
                if (Directory.Exists(dir))
                {
                    string up = Path.Combine(dir, "UnityPlayer.dll");
                    string uch32 = Path.Combine(dir, "UnityCrashHandler32.exe");
                    string uch64 = Path.Combine(dir, "UnityCrashHandler64.exe");
                    if (File.Exists(up) && (File.Exists(uch32) || File.Exists(uch64)))
                    {
                        ArchiveCryptoBase crypto = ArchiveCryptoBase.CreateFactory(dir);
                        if (crypto != null)
                        {
                            return crypto;
                        }
                    }
                }
                dir = Path.GetDirectoryName(dir);
            }

            return null;
        }
    }

    internal abstract class ArchiveCryptoBase
    {
        public struct FileEntry
        {
            public string FileName;
            public uint Offset;
            public uint Size;
            public uint Key;
        }

        private static readonly ArchiveCryptoBase smV10 = new ArchiveCryptoV10();
        private static readonly ArchiveCryptoBase smV11 = new ArchiveCryptoV11();
        private static readonly ArchiveCryptoBase smV12 = new ArchiveCryptoV12();
        private static readonly ArchiveCryptoBase smV13 = new ArchiveCryptoV13();

        public static readonly ArchiveCryptoBase[] Variants = { smV10, smV11, smV12, smV13 };

        private static readonly Dictionary<string, ArchiveCryptoBase> smTitles = new Dictionary<string, ArchiveCryptoBase>()
        {
            { "Aokana.exe", smV10 },
            { "AokanaEXTRA1.exe", smV10 },
            { "Kinkoi.exe", smV10 },
            { "AokanaEXTRA2.exe", smV11 },
            { "Clover Days Plus.exe", smV12 },
            { "KoiChoco.exe", smV13 },
        };

        public static ArchiveCryptoBase CreateFactory(string root)
        {
            foreach(KeyValuePair<string, ArchiveCryptoBase> pair in ArchiveCryptoBase.smTitles)
            {
                string path = Path.Combine(root, pair.Key);
                if (File.Exists(path))
                {
                    return pair.Value;
                }
            }
            return null;
        }

        public bool Load(ArcView file, out List<FileEntry> entries)
        {
            using (ArcViewStream stream = file.CreateStream())
            {
                return this.Initialize(stream, out entries);
            }
        }

        public void DecryptData(byte[] data, uint key)
        {
            this.Decrypt(data, key);
        }

        protected abstract bool Initialize(Stream stream, out List<FileEntry> entries);

        protected abstract List<FileEntry> ParseFileEntry(ReadOnlySpan<byte> rawEntryData, ReadOnlySpan<byte> rawFileNamesData, int fileCount);

        protected abstract void KeyGenerator(Span<byte> tablePtr, uint key);

        protected abstract void Decrypt(Span<byte> data, uint key);
    }

    internal class ArchiveCryptoV10 : ArchiveCryptoBase
    {
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        protected virtual int CountStartIndex => 4;

        protected override bool Initialize(Stream stream, out List<FileEntry> entries)
        {
            entries = null;

            if (stream.Length <= 1024)
            {
                return false;
            }

            byte[] rawPkgInfo = new byte[1024];
            if (stream.Read(rawPkgInfo, 0, rawPkgInfo.Length) != rawPkgInfo.Length)
            {
                return false;
            }

            int fileCount = 0;
            uint rawFileEntryKey = 0u;
            uint rawFileNamesKey = 0u;
            {
                Span<int> rawPkgInfoPack4 = MemoryMarshal.Cast<byte, int>(rawPkgInfo);
                for (int i = this.CountStartIndex; i < 255; ++i)
                {
                    fileCount += rawPkgInfoPack4[i];
                }
                rawFileEntryKey = (uint)rawPkgInfoPack4[53];
                rawFileNamesKey = (uint)rawPkgInfoPack4[23];
            }

            if (!ArchiveFormat.IsSaneCount(fileCount))
            {
                return false;
            }

            long indexLen = 16L * fileCount;
            if (1024L + indexLen > stream.Length)
            {
                return false;
            }

            byte[] firstEntryRaw = new byte[16];
            if (stream.Read(firstEntryRaw, 0, firstEntryRaw.Length) != firstEntryRaw.Length)
            {
                return false;
            }
            Span<byte> firstEntry = stackalloc byte[16];
            firstEntryRaw.CopyTo(firstEntry);
            this.Decrypt(firstEntry, rawFileEntryKey);

            if (MemoryMarshal.Read<uint>(firstEntry.Slice(4, 4)) != 0u)
            {
                return false;
            }

            long namesPos = 1024L + indexLen;
            long dataStart = MemoryMarshal.Read<uint>(firstEntry.Slice(12, 4));
            long namesLen = dataStart - namesPos;
            if (namesLen <= 0 || namesLen > fileCount * 0x101L || dataStart > stream.Length)
            {
                return false;
            }

            byte[] rawEntryData;
            if (fileCount == 1)
            {
                rawEntryData = firstEntry.ToArray();
            }
            else
            {
                rawEntryData = new byte[indexLen];
                Buffer.BlockCopy(firstEntryRaw, 0, rawEntryData, 0, 16);
                if (stream.Read(rawEntryData, 16, rawEntryData.Length - 16) != rawEntryData.Length - 16)
                {
                    return false;
                }
                this.Decrypt(rawEntryData, rawFileEntryKey);
            }

            byte[] rawFileNamesData = new byte[namesLen];
            if (stream.Read(rawFileNamesData, 0, rawFileNamesData.Length) != rawFileNamesData.Length)
            {
                return false;
            }
            this.Decrypt(rawFileNamesData, rawFileNamesKey);

            entries = this.ParseFileEntry(rawEntryData, rawFileNamesData, fileCount);
            return entries != null;
        }

        protected override List<FileEntry> ParseFileEntry(ReadOnlySpan<byte> rawEntryData, ReadOnlySpan<byte> rawFileNamesData, int fileCount)
        {
            List<FileEntry> entries = new List<FileEntry>(fileCount);

            ReadOnlySpan<uint> rawEntryDataPack4 = MemoryMarshal.Cast<byte, uint>(rawEntryData);
            int expectedOff = 0;
            for (int i = 0; i < fileCount; ++i)
            {
                int pos = 4 * i;
                if (rawEntryDataPack4[pos + 1] != (uint)expectedOff)
                {
                    return null;
                }

                int end = expectedOff;
                while (end < rawFileNamesData.Length && rawFileNamesData[end] != 0x00)
                {
                    byte c = rawFileNamesData[end];
                    if (c < 0x20 || c == 0x7F)
                    {
                        return null;
                    }
                    ++end;
                }
                if (end >= rawFileNamesData.Length || end == expectedOff)
                {
                    return null;
                }

                string fileName;
                try
                {
                    fileName = StrictUtf8.GetString(rawFileNamesData.Slice(expectedOff, end - expectedOff).ToArray()).ToLower();
                }
                catch (DecoderFallbackException)
                {
                    return null;
                }

                FileEntry entry = new FileEntry()
                {
                    Size = rawEntryDataPack4[pos + 0],
                    Key = rawEntryDataPack4[pos + 2],
                    Offset = rawEntryDataPack4[pos + 3],
                    FileName = fileName
                };

                entries.Add(entry);
                expectedOff = end + 1;
            }

            return entries;
        }

        protected override void KeyGenerator(Span<byte> tablePtr, uint key)
        {
            uint k1 = key * 0x00001CDF + 0x0000A74C;
            uint k2 = k1 << 0x11 ^ k1;

            for (int i = 0; i < 256; ++i)
            {
                k1 = k1 - key + k2;
                k2 = k1 + 0x38;
                k1 *= k2 & 0xEF;
                tablePtr[i] = (byte)k1;
                k1 >>= 1;
            }
        }

        protected override void Decrypt(Span<byte> data, uint key)
        {
            Span<byte> table = stackalloc byte[256];
            this.KeyGenerator(table, key);
            for (int i = 0; i < data.Length; ++i)
            {
                byte temp = data[i];
                temp ^= table[i % 253];
                temp += 0x03;
                temp += table[i % 89];
                temp ^= 0x99;
                data[i] = temp;
            }
        }
    }

    internal class ArchiveCryptoV11 : ArchiveCryptoV10
    {
        protected override int CountStartIndex => 3;

        protected override void KeyGenerator(Span<byte> tablePtr, uint key)
        {
            uint k1 = key * 0x0000131C + 0x0000A740;
            uint k2 = k1 << 0x07 ^ k1;

            for (int i = 0; i < 256; ++i)
            {
                k1 = k1 - key + k2;
                k2 = k1 + 0x9C;
                k1 *= k2 & 0xCE;
                tablePtr[i] = (byte)k1;
                k1 >>= 3;
            }
        }

        protected override void Decrypt(Span<byte> data, uint key)
        {
            Span<byte> table = stackalloc byte[256];
            this.KeyGenerator(table, key);
            for (int i = 0; i < data.Length; ++i)
            {
                byte temp = data[i];
                temp ^= table[i % 179];
                temp += 0x03;
                temp += table[i % 89];
                temp ^= 0x77;
                data[i] = temp;
            }
        }
    }

    internal class ArchiveCryptoV12 : ArchiveCryptoV10
    {
        protected override void Decrypt(Span<byte> data, uint key)
        {
            Span<byte> table = stackalloc byte[256];
            this.KeyGenerator(table, key);
            for (int i = 0; i < data.Length; ++i)
            {
                byte temp = data[i];
                temp ^= table[i % 253];
                temp += table[i % 59];
                temp ^= 0x99;
                data[i] = temp;
            }
        }
    }

    internal class ArchiveCryptoV13 : ArchiveCryptoV11
    {
        protected override void KeyGenerator(Span<byte> tablePtr, uint key)
        {
            uint k1 = key * 0x00001704u + 0x0000A140u;
            uint k2 = k1 << 0x07 ^ k1;

            for (int i = 0; i < 256; ++i)
            {
                k1 = k1 - key + k2;
                k2 = k1 + 0x155u;
                k1 *= k2 & 0xDCu;
                tablePtr[i] = (byte)k1;
                k1 >>= 2;
            }
        }

        protected override void Decrypt(Span<byte> data, uint key)
        {
            Span<byte> table = stackalloc byte[256];
            this.KeyGenerator(table, key);
            for (int i = 0; i < data.Length; ++i)
            {
                byte temp = data[i];
                temp ^= table[i % 235];
                temp += 0x1F;
                temp += table[i % 87];
                temp ^= 0xA5;
                data[i] = temp;
            }
        }
    }
}
