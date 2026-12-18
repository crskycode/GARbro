using System;
using System.Collections.Generic;
using System.Formats.Nrbf;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace GameRes;

// Only the two reviewed, bundled NRBF files may enter this reader.
internal sealed class LegacySchemeReader : SchemeWriter
{
    readonly Dictionary<string, SchemeContracts.Model> models;

    LegacySchemeReader ()
    {
        models = Contracts.ById.Values.ToDictionary (m => m.Type.FullName);
    }

    static IEnumerable<ClassRecord> Pairs (ClassRecord map)
    {
        if (map.GetInt32 ("HashSize") == 0)
            return Array.Empty<ClassRecord>();
        return ((SZArrayRecord<SerializationRecord>)map.GetRawValue ("KeyValuePairs")).GetArray().Cast<ClassRecord>();
    }

    static bool IgnoreCase (ClassRecord map)
    {
        var comparer = (ClassRecord)map.GetRawValue ("Comparer");
        return comparer.TypeName.FullName == "System.OrdinalComparer" && comparer.GetBoolean ("_ignoreCase");
    }

    long? Scalar (object value)
    {
        if (value is PrimitiveTypeRecord primitive)
            value = primitive.Value;
        if (value is ClassRecord c && c.HasMember ("value__"))
            value = c.GetRawValue ("value__");
        return Slot (value);
    }

    protected override SchemeNode MakeNode (object value)
    {
        switch (value)
        {
        case SZArrayRecord<byte> bytes:
            return new SchemeNode { Kind = SchemeNode.Bytes, BytesValue = bytes.GetArray() };
        case SZArrayRecord<uint> numbers:
            return base.MakeNode (numbers.GetArray());
        case SZArrayRecord<string> strings:
            return new SchemeNode { Kind = SchemeNode.Array, Slots = strings.GetArray().Select (Scalar).ToArray() };
        case SZArrayRecord<SerializationRecord> array:
            return new SchemeNode { Kind = SchemeNode.Array, Slots = array.GetArray().Select (Scalar).ToArray() };
        case ArrayRecord nested when nested.TypeNameMatches (typeof(byte[][])):
            return new SchemeNode { Kind = SchemeNode.Array, Slots = nested.GetArray (typeof(byte[][])).Cast<object>().Select (Scalar).ToArray() };
        case byte[]:
            return base.MakeNode (value);
        case ClassRecord c:
            string name = c.TypeName.FullName;
            if (name.StartsWith ("System.Collections.Generic.Dictionary`2[", StringComparison.Ordinal))
            {
                var slots = new List<long?>();
                foreach (var pair in Pairs (c))
                {
                    slots.Add (Scalar (pair.GetRawValue ("key")));
                    slots.Add (Scalar (pair.GetRawValue ("value")));
                }
                return new SchemeNode { Kind = IgnoreCase (c) ? SchemeNode.MapIgnoreCase : SchemeNode.Map, Slots = slots.ToArray() };
            }
            if (name.StartsWith ("System.Collections.Generic.HashSet`1[", StringComparison.Ordinal))
            {
                var elements = (SZArrayRecord<string>)c.GetRawValue ("Elements");
                return new SchemeNode {
                    Kind = IgnoreCase (c) ? SchemeNode.SetIgnoreCase : SchemeNode.Set,
                    Slots = elements.GetArray().Select (Scalar).ToArray()
                };
            }
            if (name.StartsWith ("System.Collections.Generic.List`1[", StringComparison.Ordinal))
            {
                var items = (SZArrayRecord<SerializationRecord>)c.GetRawValue ("_items");
                return new SchemeNode { Kind = SchemeNode.List,
                    Slots = items.GetArray().Take (c.GetInt32 ("_size")).Select (Scalar).ToArray() };
            }
            if (!models.TryGetValue (name, out var model))
                throw new InvalidDataException ("Unexpected scheme type: " + name);
            var fields = model.Fields.Select (f => {
                // Framework serialization sometimes prefixes inherited fields.
                string key = c.HasMember (f.Name) ? f.Name : f.DeclaringType.Name + "+" + f.Name;
                return Scalar (c.GetRawValue (key));
            });
            return new SchemeNode { Kind = model.Id, Slots = fields.ToArray() };
        default:
            throw new InvalidDataException ("Unknown NRBF shape: " + value.GetType());
        }
    }

    // Hosts open the bundled files as seekable streams. Leave current MessagePack
    // inputs and other streams untouched for the normal signature checks.
    internal static MemoryStream TryUpgrade (Stream input, bool hibiki)
    {
        int size = hibiki ? 1_181_126 : 2_120_618;
        if (!input.CanSeek || input.Length - input.Position != size)
            return null;

        long start = input.Position;
        var raw = new byte[size];
        input.ReadExactly (raw);
        string expected = hibiki
            ? "FFA2FB2876568FB0950E22D06849A452095B0DC9CCA960DEDAD5131B52319075"
            : "2F02DE85781FC0F6457BFD120E3D203BCB91A0C457A6240B80CD6453D6904ABF";
        if (Convert.ToHexString (SHA256.HashData (raw)) != expected)
        {
            input.Position = start;
            return null;
        }
        return new LegacySchemeReader().ConvertDatabase (raw, hibiki);
    }

    MemoryStream ConvertDatabase (byte[] raw, bool hibiki)
    {
        var roots = new Dictionary<string, int>();
        var db = new CoreScheme { Version = 1 };
        using var input = new MemoryStream (raw, false);
        if (hibiki)
            roots.Add (SchemeCodec.HibikiTag, Reference (NrbfDecoder.Decode (input)));
        else
        {
            if (!raw.AsSpan (0, 8).SequenceEqual ("GARbroDB"u8))
                throw new InvalidDataException ("Invalid old database header.");
            input.Position = 12;
            using var z = new ZLibStream (input, CompressionMode.Decompress);
            var root = (ClassRecord)NrbfDecoder.Decode (z);
            db.Version = root.GetInt32 ("Version");
            if (db.Version != BitConverter.ToInt32 (raw, 8))
                throw new InvalidDataException ("Inconsistent old database version.");
            foreach (var pair in Pairs ((ClassRecord)root.GetRawValue ("SchemeMap")))
                roots.Add (pair.GetString ("key"), Reference (pair.GetRawValue ("value")));
            var games = (ClassRecord)root.GetRawValue ("GameMap");
            db.IgnoreCase = IgnoreCase (games);
            db.Games = Pairs (games).Select (p =>
                new KeyValuePair<string, string> (p.GetString ("key"), p.GetString ("value"))).ToArray();
        }
        db.Graph = Finish (roots);
        var output = new MemoryStream();
        string signature = hibiki ? "HibikiMP" : "GARbroMP";
        SchemeCodec.Write (output, signature, db);
        output.Position = 0;
        return output;
    }
}
