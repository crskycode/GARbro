//! \file       ArcZestoStudio.cs
//! \date       2026 Dec 04
//! \brief      ZestoStudio engine resource archives (idx + pac pairs).
//
// Copyright (C) 2026 by the GARbro project contributors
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
using System.Text;
using GameRes.Utility;

namespace GameRes.Formats.ZestoStudio
{
    /// <summary>
    /// Resource archives used by games built with ZestoStudio engine. A package consists of a
    /// pair of files with the same base name: "*.idx" holds the list of packed files along with
    /// their offsets and sizes, "*.pac" holds the corresponding file data.
    /// </summary>
    /// <remarks>
    /// The index layout is as follows:
    /// <code>
    /// 0x00  char[3]  "idx" in UTF-16LE
    /// 0x06  uint16   0
    /// 0x08  uint32   0x00FF00FF (marker)
    /// 0x0C  int32    number of entries
    /// 0x10  entries:
    ///         char[]   filename in UTF-16LE (without terminator)
    ///         uint16   0 (optional terminator, sometimes omitted)
    ///         uint32   0x00FF00FF (marker)
    ///         uint32   file offset within the pac
    ///         uint32   0
    ///         uint32   file size
    /// </code>
    /// Neither the index nor the data are compressed or encrypted.
    /// </remarks>
    [Export(typeof(ArchiveFormat))]
    public class ZestoStudioOpener : ArchiveFormat
    {
        public override string         Tag { get { return "PAC/ZESTOSTUDIO"; } }
        public override string Description { get { return "ZestoStudio engine resource archive"; } }
        public override uint     Signature { get { return 0; } }
        public override bool  IsHierarchic { get { return true; } }
        public override bool      CanWrite { get { return false; } }

        public ZestoStudioOpener ()
        {
            Extensions = new string[] { "pac", "idx" };
        }

        const int   HeaderSize = 0x10;
        /// <summary>"i\0d\0" -- the first eight bytes of "idx" encoded as UTF-16LE.</summary>
        const ulong IndexMagic  = 0x0000007800640069;
        /// <summary>Separator that precedes the offset/size fields of every entry.</summary>
        const uint IndexMark   = 0x00FF00FF;
        const int  MaxIndexSize = 0x04000000; // 64MB

        public override ArcFile TryOpen (ArcView file)
        {
            if (file.Name.HasExtension (".idx"))
                return TryOpenIndex (file);
            if (!file.Name.HasExtension (".pac"))
                return null;
            string idx_name = Path.ChangeExtension (file.Name, ".idx");
            if (!VFS.FileExists (idx_name))
                return null;
            var idx_entry = VFS.FindFile (idx_name);
            if (idx_entry.Size < HeaderSize || idx_entry.Size > MaxIndexSize)
                return null;
            List<Entry> dir;
            using (var index = VFS.OpenView (idx_entry))
                dir = ReadIndex (index, file.MaxOffset);
            if (null == dir || 0 == dir.Count)
                return null;
            return new ArcFile (file, this, dir);
        }

        /// <summary>
        /// Open the package when the index file itself was selected. The data file is opened
        /// instead of <paramref name="file"/>, which is released once the index is parsed.
        /// </summary>
        ArcFile TryOpenIndex (ArcView file)
        {
            string pac_name = Path.ChangeExtension (file.Name, ".pac");
            if (!VFS.FileExists (pac_name))
                return null;
            var pac_entry = VFS.FindFile (pac_name);
            if (pac_entry.Size < 4)
                return null;
            var data = VFS.OpenView (pac_entry);
            List<Entry> dir;
            try
            {
                dir = ReadIndex (file, data.MaxOffset);
            }
            catch
            {
                data.Dispose();
                throw;
            }
            if (null == dir || 0 == dir.Count)
            {
                data.Dispose();
                return null;
            }
            file.Dispose();
            return new ArcFile (data, this, dir);
        }

        List<Entry> ReadIndex (ArcView index, long max_offset)
        {
            long index_size = index.MaxOffset;
            if (index_size < HeaderSize || index_size > MaxIndexSize)
                return null;
            byte[] buffer = index.View.ReadBytes (0, (uint)index_size);
            if (IndexMagic != LittleEndian.ToUInt64 (buffer, 0)
                || IndexMark != LittleEndian.ToUInt32 (buffer, 8))
                return null;
            int count = LittleEndian.ToInt32 (buffer, 0xC);
            if (!IsSaneCount (count))
                return null;

            var dir = new List<Entry> (count);
            int pos = HeaderSize;
            for (int i = 0; i < count; ++i)
            {
                int name_pos = pos;
                int ch;
                for (;;)
                {
                    if (pos + 2 > buffer.Length)
                        return null;
                    ch = buffer[pos] | buffer[pos+1] << 8;
                    if (0 == ch || 0xFF == ch) // null terminator or entry separator
                        break;
                    pos += 2;
                }
                if (pos == name_pos)
                    return null;
                string name = Encoding.Unicode.GetString (buffer, name_pos, pos - name_pos);
                if (0 == ch)
                    pos += 2; // the terminator is optional
                if (pos + 4 > buffer.Length || IndexMark != LittleEndian.ToUInt32 (buffer, pos))
                    return null;
                pos += 4;
                if (pos + 0xC > buffer.Length)
                    return null;
                var entry = FormatCatalog.Instance.Create<Entry> (name);
                entry.Offset = LittleEndian.ToUInt32 (buffer, pos);
                entry.Size   = LittleEndian.ToUInt32 (buffer, pos + 8);
                pos += 0xC;
                if (!entry.CheckPlacement (max_offset))
                    return null;
                dir.Add (entry);
            }
            return dir;
        }

        public override Stream OpenEntry (ArcFile arc, Entry entry)
        {
            // entries are stored as is, without compression or encryption
            return arc.File.CreateStream (entry.Offset, entry.Size, entry.Name);
        }
    }
}
