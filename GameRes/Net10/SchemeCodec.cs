using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MessagePack;
using K4os.Compression.LZ4;

namespace GameRes
{
    [MessagePackObject]
    internal partial class CoreScheme
    {
        [Key(0)] public int Revision { get; set; }
        [Key(1)] public int Version { get; set; }
        [Key(2)] public bool IgnoreCase { get; set; }
        [Key(3)] public KeyValuePair<string, string>[] Games { get; set; }
        [Key(4)] public SchemeGraph Graph { get; set; }
    }

    public static class SchemeCodec
    {
        const int MaxBytes = 16 * 1024 * 1024;
        const int Revision = 2;
        internal const string HibikiTag = "$Hibiki";

        internal static void Write (Stream output, string signature, SchemeDataBase db)
        {
            if (db.Version <= 0)
                throw new InvalidDataException ("Expected a positive database version.");

            var comparer = db.GameMap?.Comparer;
            bool ignoreCase = comparer == StringComparer.OrdinalIgnoreCase;
            if (!ignoreCase && comparer != null && comparer != StringComparer.Ordinal
                && comparer != EqualityComparer<string>.Default)
                throw new NotSupportedException ("Unsupported game name comparison.");

            var data = new CoreScheme {
                Version = db.Version, IgnoreCase = ignoreCase,
                Games = db.GameMap?.ToArray(),
                Graph = db.SchemeMap?.Count > 0 ? new SchemeWriter().Encode (db.SchemeMap, signature == "HibikiMP") : null
            };
            Write (output, signature, data);
        }

        // A legacy import already has a graph. Materialize the plugin objects
        // only once, when the normal MessagePack reader consumes it.
        internal static void Write (Stream output, string signature, CoreScheme data)
        {
            data.Revision = Revision;
            byte[] raw = MessagePackSerializer.Serialize (data);
            if (raw.Length > MaxBytes)
                throw new InvalidDataException ("Game database is too large.");
            byte[] bytes = new byte[LZ4Codec.MaximumOutputSize (raw.Length)];
            int size = LZ4Codec.Encode (raw, bytes);
            if (size <= 0)
                throw new InvalidDataException ("Cannot compress game database.");

            using var writer = new BinaryWriter (output, Encoding.UTF8, true);
            writer.Write (signature.ToCharArray());
            writer.Write (data.Version);
            // Negative size distinguishes a bounded LZ4 block from P2's raw MessagePack.
            writer.Write (-size);
            writer.Write (raw.Length);
            writer.Write (bytes, 0, size);
        }

        // Decode a complete candidate without applying it to any registered format.
        public static SchemeDataBase ReadDatabase (Stream input)
        {
            using var upgraded = LegacySchemeReader.TryUpgrade (input, hibiki: false);
            input = upgraded ?? input;
            int version = FormatCatalog.Instance.GetSerializedSchemeVersion (input);
            if (version <= 0)
                throw new InvalidDataException ("Expected a positive database version.");
            var db = Read (input, version);
            if (input.ReadByte() != -1)
                throw new InvalidDataException ("Trailing game database data.");
            return db;
        }

        public static T ReadHibiki<T> (Stream input) where T : ResourceScheme
        {
            using var upgraded = LegacySchemeReader.TryUpgrade (input, hibiki: true);
            input = upgraded ?? input;
            using var reader = new BinaryReader (input, Encoding.UTF8, true);
            if (new string (reader.ReadChars (8)) != "HibikiMP" || reader.ReadInt32() != 1)
                throw new InvalidDataException ("Invalid Hibiki database.");
            var db = Read (input, 1, true);
            if (db.SchemeMap.Count != 1 || !db.SchemeMap.TryGetValue (HibikiTag, out var root) || root is not T result)
                throw new InvalidDataException ("Missing Hibiki scheme.");
            return result;
        }

        // FormatCatalog has already checked the signature and content version.
        internal static SchemeDataBase Read (Stream input, int version, bool hibiki = false)
        {
            using var reader = new BinaryReader (input, Encoding.UTF8, true);
            int length = reader.ReadInt32();
            bool compressed = length < 0;
            if (length == 0 || length > MaxBytes || length < -LZ4Codec.MaximumOutputSize (MaxBytes))
                throw new InvalidDataException ("Invalid game database length.");
            int rawSize = compressed ? reader.ReadInt32() : length;
            if (rawSize <= 0 || rawSize > MaxBytes)
                throw new InvalidDataException ("Invalid decompressed length.");
            var bytes = new byte[rawSize];
            if (compressed)
            {
                var block = new byte[-length];
                input.ReadExactly (block);
                if (LZ4Codec.Decode (block, bytes) != rawSize)
                    throw new InvalidDataException ("Invalid LZ4 block.");
            }
            else
                input.ReadExactly (bytes);
            var options = MessagePackSerializerOptions.Default with { RejectTrailingData = true, MaxDepth = 16 };
            var data = MessagePackSerializer.Deserialize<CoreScheme> (bytes, options);
            if (data == null || data.Revision != (compressed ? Revision : 1) || data.Version != version
                || (!compressed && data.Graph != null))
                throw new InvalidDataException ("Invalid game database revision or version.");

            var db = new SchemeDataBase {
                Version = version, SchemeMap = data.Graph == null ? new Dictionary<string, ResourceScheme>()
                    : new SchemeReader (data.Graph).Decode (hibiki)
            };
            if (data.Games != null)
            {
                db.GameMap = new Dictionary<string, string> (
                    data.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var pair in data.Games)
                {
                    if (pair.Key == null || !db.GameMap.TryAdd (pair.Key, pair.Value))
                        throw new InvalidDataException ("Invalid or duplicate game name.");
                }
            }
            return db;
        }
    }
}
