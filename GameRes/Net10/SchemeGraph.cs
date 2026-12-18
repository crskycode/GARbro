using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using MessagePack;

namespace GameRes
{
    // No CLR names on the wire. Slots are interpreted according to the field's
    // declared type: integer, string index or node index. Null has its own encoding.
    [MessagePackObject]
    internal partial class SchemeGraph
    {
        [Key(0)] public Dictionary<string, int> Roots { get; set; }
        [Key(1)] public string[] Strings { get; set; }
        [Key(2)] public SchemeNode[] Nodes { get; set; }
    }

    [MessagePackObject]
    internal partial class SchemeNode
    {
        // Positive IDs are reserved for the plugin's explicit model contracts.
        internal const int Bytes = -1, Array = -2, Map = -3, MapIgnoreCase = -4,
                           Set = -5, SetIgnoreCase = -6, List = -7, Words = -8;
        [Key(0)] public int Kind { get; set; }
        [Key(1)] public long?[] Slots { get; set; }
        [Key(2)] public byte[] BytesValue { get; set; }
    }

    internal sealed class SchemeContracts
    {
        internal sealed record Model (int Id, Type Type, FieldInfo[] Fields, MethodInfo Initialize);
        public readonly Dictionary<int, Model> ById = new();
        public readonly Dictionary<Type, Model> ByType = new();
        public readonly Dictionary<string, Model> ByTag = new(StringComparer.Ordinal);
        internal static readonly Lazy<SchemeContracts> Shared = new (() => new SchemeContracts());

        private SchemeContracts ()
        {
            // The manifest comes from the local plugin, never from a database.
            var assembly = FormatCatalog.Instance.Formats.Select (x => x.GetType().Assembly)
                .FirstOrDefault (a => a.GetName().Name == "ArcFormats")
                ?? throw new NotSupportedException ("ArcFormats is not loaded.");
            using var file = assembly.GetManifestResourceStream ("GameRes.Formats.Schemes.tsv")
                ?? throw new InvalidDataException ("Missing ArcFormats scheme contracts.");
            using var reader = new StreamReader (file);
            while (reader.ReadLine() is string line)
            {
                if (line.StartsWith ('#'))
                    continue;
                var row = line.Split ('\t');
                var type = assembly.GetType (row[1], throwOnError: true);
                var fields = new Dictionary<string, FieldInfo>();
                MethodInfo init = null;
                for (var t = type; t != typeof(object); t = t.BaseType)
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.DeclaredOnly
                                             | BindingFlags.Public | BindingFlags.NonPublic;
                    foreach (var field in t.GetFields (flags))
                        if (!field.IsDefined (typeof(NonSerializedAttribute), false))
                            fields.Add (field.Name, field);
                    // Only these two existing models have a cache to reinitialize.
                    if (t.FullName is "GameRes.Formats.KiriKiri.CxEncryption"
                                    or "GameRes.Formats.KiriKiri.PureMoreCrypt")
                        init = t.GetMethods (flags).Single (m => m.IsDefined (typeof(OnDeserializedAttribute), false));
                }
                var ordered = row[2].Split (',', StringSplitOptions.RemoveEmptyEntries);
                if (ordered.Length != fields.Count)
                    throw new InvalidDataException ("Scheme fields changed: " + type.FullName);
                var model = new Model (int.Parse (row[0]), type, ordered.Select (x => fields[x]).ToArray(), init);
                ById.Add (model.Id, model);
                ByType.Add (type, model);
                if (row[3] != "-")
                    foreach (string tag in row[3].Split (','))
                        ByTag.Add (tag, model);
            }
        }
    }

    internal class SchemeWriter
    {
        protected readonly SchemeContracts Contracts = SchemeContracts.Shared.Value;
        readonly List<SchemeNode> nodes = new();
        readonly Dictionary<object, int> ids = new(ReferenceEqualityComparer.Instance);
        readonly Dictionary<string, int> strings = new(StringComparer.Ordinal);

        public SchemeGraph Encode (IDictionary<string, ResourceScheme> source, bool hibiki)
        {
            var roots = new Dictionary<string, int>();
            foreach (var (tag, value) in source)
            {
                if (hibiki != (tag == SchemeCodec.HibikiTag)
                    || !Contracts.ByTag.TryGetValue (tag, out var model) || value?.GetType() != model.Type)
                    throw new NotSupportedException ("Unregistered scheme for " + tag);
                roots.Add (tag, Reference (value));
            }
            return Finish (roots);
        }

        protected SchemeGraph Finish (Dictionary<string, int> roots) => new SchemeGraph {
            Roots = roots, Nodes = nodes.ToArray(), Strings = strings.OrderBy (p => p.Value).Select (p => p.Key).ToArray()
        };

        protected int Reference (object value)
        {
            if (ids.TryGetValue (value, out int id))
                return id;
            ids.Add (value, id = nodes.Count);
            nodes.Add (null);
            nodes[id] = MakeNode (value);
            return id;
        }

        protected long? Slot (object value)
        {
            if (value == null)
                return null;
            if (value is string s)
            {
                if (!strings.TryGetValue (s, out int id))
                    strings.Add (s, id = strings.Count);
                return id;
            }
            if (value is ulong u)
                return unchecked ((long)u);
            if (value.GetType().IsPrimitive || value.GetType().IsEnum)
                return Convert.ToInt64 (value);
            return Reference (value);
        }

        protected virtual SchemeNode MakeNode (object value)
        {
            if (value is byte[] bytes)
                return new SchemeNode { Kind = SchemeNode.Bytes, BytesValue = bytes };
            // Large tables of 32-bit words are stored as contiguous little-endian
            // bytes on Windows, not one graph slot / boxed integer per element.
            if (value is uint[] words)
            {
                var blob = new byte[Buffer.ByteLength (words)];
                Buffer.BlockCopy (words, 0, blob, 0, blob.Length);
                return new SchemeNode { Kind = SchemeNode.Words, BytesValue = blob };
            }
            if (value is IDictionary map)
            {
                var comparer = value.GetType().GetProperty ("Comparer").GetValue (map);
                var keyType = value.GetType().GetGenericArguments()[0];
                bool ignoreCase = Equals (comparer, StringComparer.OrdinalIgnoreCase);
                if (keyType == typeof(string) && !ignoreCase && !Equals (comparer, StringComparer.Ordinal)
                    && !Equals (comparer, EqualityComparer<string>.Default))
                    throw new NotSupportedException ("Unsupported dictionary comparer.");
                var slots = new long?[map.Count * 2];
                int i = 0;
                foreach (DictionaryEntry kv in map)
                {
                    slots[i++] = Slot (kv.Key);
                    slots[i++] = Slot (kv.Value);
                }
                return new SchemeNode { Kind = ignoreCase ? SchemeNode.MapIgnoreCase : SchemeNode.Map, Slots = slots };
            }
            if (value is HashSet<string> set)
            {
                if (set.Comparer != StringComparer.OrdinalIgnoreCase && set.Comparer != StringComparer.Ordinal
                    && set.Comparer != EqualityComparer<string>.Default)
                    throw new NotSupportedException ("Unsupported set comparer.");
                return new SchemeNode {
                    Kind = set.Comparer == StringComparer.OrdinalIgnoreCase ? SchemeNode.SetIgnoreCase : SchemeNode.Set,
                    Slots = set.Select (Slot).ToArray()
                };
            }
            if (value is IList list)
                return new SchemeNode {
                    Kind = value is Array ? SchemeNode.Array : SchemeNode.List,
                    Slots = list.Cast<object>().Select (Slot).ToArray()
                };
            if (!Contracts.ByType.TryGetValue (value.GetType(), out var model))
                throw new NotSupportedException ("Unregistered scheme model " + value.GetType().FullName);
            return new SchemeNode { Kind = model.Id, Slots = model.Fields.Select (f => Slot (f.GetValue (value))).ToArray() };
        }
    }

    internal sealed class SchemeReader
    {
        readonly SchemeContracts contracts = SchemeContracts.Shared.Value;
        readonly SchemeGraph graph;
        readonly object[] cache;
        readonly HashSet<int> reading = new();

        internal SchemeReader (SchemeGraph graph)
        {
            if (graph.Nodes == null || graph.Nodes.Length > 250000 || graph.Strings == null || graph.Roots == null)
                throw new InvalidDataException ("Invalid scheme graph.");
            this.graph = graph;
            cache = new object[graph.Nodes.Length];
        }

        internal Dictionary<string, ResourceScheme> Decode (bool hibiki)
        {
            var result = new Dictionary<string, ResourceScheme>();
            foreach (var (tag, id) in graph.Roots)
            {
                if (hibiki != (tag == SchemeCodec.HibikiTag) || !contracts.ByTag.TryGetValue (tag, out var model))
                    throw new InvalidDataException ("Unknown scheme tag: " + tag);
                var root = (ResourceScheme)Value (model.Type, id);
                if (root.GetType() != model.Type)
                    throw new InvalidDataException ("Mismatched scheme: " + tag);
                result.Add (tag, root);
            }
            return result;
        }

        object Value (Type expected, long? slot)
        {
            var nullable = Nullable.GetUnderlyingType (expected);
            if (slot == null)
            {
                if (expected.IsValueType && nullable == null)
                    throw new InvalidDataException ("Missing value.");
                return null;
            }
            expected = nullable ?? expected;
            long number = slot.Value;
            if (expected == typeof(string))
            {
                if ((ulong)number >= (ulong)graph.Strings.Length)
                    throw new InvalidDataException ("Invalid string index.");
                return graph.Strings[number];
            }
            if (expected.IsEnum)
                return Enum.ToObject (expected, Convert.ChangeType (number, Enum.GetUnderlyingType (expected)));
            if (expected == typeof(ulong))
                return unchecked ((ulong)number);
            if (expected.IsPrimitive)
                return Convert.ChangeType (number, expected);

            if ((ulong)number >= (ulong)cache.Length || reading.Count >= 64)
                throw new InvalidDataException ("Invalid scheme reference.");
            int id = (int)number;
            if (cache[id] == null)
            {
                if (!reading.Add (id))
                    throw new InvalidDataException ("Cyclic scheme reference.");
                cache[id] = Materialize (expected, graph.Nodes[id]);
                reading.Remove (id);
            }
            if (!expected.IsInstanceOfType (cache[id]))
                throw new InvalidDataException ("Incompatible reference to " + expected.FullName);
            return cache[id];
        }

        object Materialize (Type type, SchemeNode node)
        {
            if (node == null)
                throw new InvalidDataException ("Missing scheme node.");
            if (node.Kind == SchemeNode.Bytes && type == typeof(byte[]))
                return node.BytesValue ?? throw new InvalidDataException ("Missing bytes.");
            if (node.Kind == SchemeNode.Words && type == typeof(uint[]))
            {
                if (node.BytesValue == null || node.BytesValue.Length % 4 != 0)
                    throw new InvalidDataException ("Invalid word array.");
                var words = new uint[node.BytesValue.Length / 4];
                Buffer.BlockCopy (node.BytesValue, 0, words, 0, node.BytesValue.Length);
                return words;
            }

            var slots = node.Slots ?? throw new InvalidDataException ("Missing scheme fields.");
            var args = type.GetGenericArguments();
            var def = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
            if (node.Kind is SchemeNode.Map or SchemeNode.MapIgnoreCase
                && (def == typeof(IDictionary<,>) || def == typeof(Dictionary<,>)))
            {
                bool ignoreCase = node.Kind == SchemeNode.MapIgnoreCase;
                if ((slots.Length & 1) != 0 || (ignoreCase && args[0] != typeof(string)))
                    throw new InvalidDataException ("Invalid map.");
                var concrete = typeof(Dictionary<,>).MakeGenericType (args);
                var map = (IDictionary)(ignoreCase
                    ? Activator.CreateInstance (concrete, StringComparer.OrdinalIgnoreCase)
                    : Activator.CreateInstance (concrete));
                for (int i = 0; i < slots.Length; i += 2)
                    map.Add (Value (args[0], slots[i]), Value (args[1], slots[i + 1]));
                return map;
            }
            if (node.Kind is SchemeNode.Set or SchemeNode.SetIgnoreCase
                && (type == typeof(ISet<string>) || type == typeof(HashSet<string>)))
            {
                var set = new HashSet<string> (node.Kind == SchemeNode.SetIgnoreCase
                    ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                foreach (var slot in slots)
                    if (!set.Add ((string)Value (typeof(string), slot)))
                        throw new InvalidDataException ("Duplicate set element.");
                return set;
            }
            if (node.Kind == SchemeNode.List && (def == typeof(IList<>) || def == typeof(List<>)))
            {
                var list = (IList)Activator.CreateInstance (typeof(List<>).MakeGenericType (args));
                foreach (var slot in slots)
                    list.Add (Value (args[0], slot));
                return list;
            }
            if (node.Kind == SchemeNode.Array && (type.IsArray || def == typeof(IList<>)))
            {
                var element = type.IsArray ? type.GetElementType() : args[0];
                var array = Array.CreateInstance (element, slots.Length);
                for (int i = 0; i < slots.Length; ++i)
                    array.SetValue (Value (element, slots[i]), i);
                return array;
            }
            if (!contracts.ById.TryGetValue (node.Kind, out var model)
                || !type.IsAssignableFrom (model.Type) || model.Fields.Length != slots.Length)
                throw new InvalidDataException ("Invalid model for " + type.FullName);

            // Only fixed, local data contracts can reach this point. In particular
            // we never resolve names or invoke constructors supplied by a file.
            var obj = RuntimeHelpers.GetUninitializedObject (model.Type);
            for (int i = 0; i < slots.Length; ++i)
                model.Fields[i].SetValue (obj, Value (model.Fields[i].FieldType, slots[i]));
            model.Initialize?.Invoke (obj, new object[] { default(StreamingContext) });
            return obj;
        }
    }
}
