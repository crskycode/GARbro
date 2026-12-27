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
    // Slots are integers, string indexes or node indexes. Non-negative node
    // kinds index this file's layouts, never a global registry of model IDs.
    [MessagePackObject]
    internal partial class SchemeGraph
    {
        [Key(0)] public Dictionary<string, int> Roots { get; set; }
        [Key(1)] public string[] Strings { get; set; }
        [Key(2)] public SchemeNode[] Nodes { get; set; }
        [Key(3)] public SchemeLayout[] Layouts { get; set; }
    }

    [MessagePackObject]
    internal partial class SchemeLayout
    {
        [Key(0)] public string Name { get; set; }
        [Key(1)] public string[] Fields { get; set; }
    }

    [MessagePackObject]
    internal partial class SchemeNode
    {
        internal const int Bytes = -1, Array = -2, Map = -3, MapIgnoreCase = -4,
                           Set = -5, SetIgnoreCase = -6, List = -7, Words = -8;
        [Key(0)] public int Kind { get; set; }
        [Key(1)] public long?[] Slots { get; set; }
        [Key(2)] public byte[] BytesValue { get; set; }
    }

    internal sealed class SchemeContracts
    {
        internal sealed class Model (Type type, FieldInfo[] fields, MethodInfo initialize)
        {
            public readonly Type Type = type;
            public readonly FieldInfo[] Fields = fields;
            public readonly MethodInfo Initialize = initialize;
        }

        // No assembly versions in these keys. The declaring type disambiguates
        // shadowed fields; the field type prevents reinterpreting a changed slot.
        internal static string FieldKey (FieldInfo f) => $"{f.DeclaringType.FullName}:{f.Name}:{f.FieldType}";

        // The shipped layouts predate multi-assembly support. Keep their keys
        // byte-for-byte; distinguish new models by simple assembly name only.
        internal static string ModelName (Type type)
        {
            var assembly = type.Assembly.GetName().Name;
            return assembly == "ArcFormats" ? type.FullName : $"{type.FullName}, {assembly}";
        }

        public readonly Dictionary<string, Model> ByName = new(StringComparer.Ordinal);
        public readonly Dictionary<Type, Model> ByType = new();
        readonly Dictionary<string, Type> roots = new(StringComparer.Ordinal);
        internal static readonly Lazy<SchemeContracts> Shared = new (() => new SchemeContracts());

        private SchemeContracts ()
        {
            // Use the same plugin boundary as the catalog, not all loaded assemblies.
            var assemblies = new HashSet<Assembly>();
            foreach (var format in FormatCatalog.Instance.Formats)
            {
                var assembly = format.GetType().Assembly;
                assemblies.Add (assembly);
                // DPK's getter needs an already populated array. DAT/AI5WIN
                // is a historical alias with no Scheme override of its own.
                var type = format.Tag switch {
                    "DPK" => assembly.GetType ("GameRes.Formats.Dac.ArchiveScheme", true),
                    "DAT/AI5WIN" => assembly.GetType ("GameRes.Formats.Elf.Ai5Scheme", true),
                    // Only explicit overrides participate. Their value may be
                    // null until the first database load.
                    _ when format.GetType().GetProperty (nameof(IResource.Scheme)).DeclaringType == typeof(IResource) => null,
                    _ => format.Scheme?.GetType() ?? typeof(ResourceScheme)
                };
                if (type != null)
                    roots.Add (format.Tag, type);
            }

            foreach (var (type, fields) in Discover (assemblies))
            {
                var name = ModelName (type);
                // Hibiki is stored separately and has no format getter.
                if (name == "GameRes.Formats.YaneSDK.HibikiScheme")
                    roots.Add (SchemeCodec.HibikiTag, type);
                var model = new Model (type, fields, Initializer (type));
                ByName.Add (name, model);
                ByType.Add (type, model);
            }
        }

        internal bool AllowsRoot (string tag, Type type)
        {
            if (type == null || !roots.TryGetValue (tag, out var expected) || !ByType.ContainsKey (type))
                return false;
            if (expected != typeof(ResourceScheme))
                return type == expected;
            return type.IsSubclassOf (typeof(ResourceScheme))
                && (!roots.TryGetValue (SchemeCodec.HibikiTag, out var hibiki) || type != hibiki);
        }

        // Follow local declarations only. A database must never select a CLR
        // type by name, or gain access to arbitrary serializable plugin types.
        static IEnumerable<(Type Type, FieldInfo[] Fields)> Discover (HashSet<Assembly> assemblies)
        {
            var candidates = assemblies.SelectMany (a => a.GetTypes())
                .Where (t => !t.IsAbstract && !t.ContainsGenericParameters
                    && (t.IsEnum || t.IsDefined (typeof(SerializableAttribute), false))).ToHashSet();
            // Discover roots from declarations, not a snapshot of live values.
            var pending = new Stack<Type> (candidates.Where (t => t.IsSubclassOf (typeof(ResourceScheme))));
            var seen = new HashSet<Type>();
            while (pending.Count != 0)
            {
                var type = pending.Pop();
                if (!seen.Add (type))
                    continue;
                if (type.IsArray)
                {
                    pending.Push (type.GetElementType());
                    continue;
                }
                foreach (var arg in type.GetGenericArguments())
                    pending.Push (arg);
                if (!assemblies.Contains (type.Assembly))
                    continue;

                if (!type.IsSealed)
                    foreach (var candidate in candidates)
                        if (candidate != type && type.IsAssignableFrom (candidate))
                            pending.Push (candidate);
                if (!candidates.Contains (type))
                    continue;
                var fields = Fields (type).ToArray();
                yield return (type, fields);
                foreach (var field in fields)
                    pending.Push (field.FieldType);
            }
        }

        const BindingFlags Declared = BindingFlags.Instance | BindingFlags.DeclaredOnly
                                    | BindingFlags.Public | BindingFlags.NonPublic;

        // Slots are bound by field identity, independent of reflection order.
        static IEnumerable<FieldInfo> Fields (Type type)
        {
            for (var t = type; t != typeof(object); t = t.BaseType)
                foreach (var field in t.GetFields (Declared))
                    if (!field.IsDefined (typeof(NonSerializedAttribute), false))
                        yield return field;
        }

        static MethodInfo Initializer (Type type)
        {
            // Only these two existing models have a cache to reinitialize.
            for (var t = type; t != typeof(object); t = t.BaseType)
                if (ModelName (t) is "GameRes.Formats.KiriKiri.CxEncryption"
                                  or "GameRes.Formats.KiriKiri.PureMoreCrypt")
                    return t.GetMethods (Declared).Single (m => m.IsDefined (typeof(OnDeserializedAttribute), false));
            return null;
        }

        // Treat on-disk names only as keys in the local, reachable model set.
        // Bind once per model instead of looking up fields on every object.
        internal Model[] Bind (SchemeLayout[] layouts)
        {
            if (layouts == null || layouts.Length > ByName.Count)
                throw new InvalidDataException ("Invalid scheme layouts.");
            var result = new Model[layouts.Length];
            var seen = new HashSet<string> (StringComparer.Ordinal);
            for (int i = 0; i < layouts.Length; ++i)
            {
                var layout = layouts[i];
                if (layout?.Name == null || !seen.Add (layout.Name) || !ByName.TryGetValue (layout.Name, out var model)
                    || layout.Fields == null || layout.Fields.Length > model.Fields.Length)
                    throw new InvalidDataException ("Invalid scheme layout: " + layout?.Name);
                var available = model.Fields.ToDictionary (FieldKey, StringComparer.Ordinal);
                var ordered = new FieldInfo[layout.Fields.Length];
                for (int j = 0; j < ordered.Length; ++j)
                {
                    var key = layout.Fields[j];
                    if (key == null || !available.TryGetValue (key, out ordered[j]))
                        throw new InvalidDataException ("Unknown or duplicate scheme field: " + key);
                    available.Remove (key);
                }
                // Newly added local fields retain their default values.
                result[i] = new Model (model.Type, ordered, model.Initialize);
            }
            return result;
        }
    }

    internal sealed class SchemeWriter
    {
        readonly SchemeContracts contracts = SchemeContracts.Shared.Value;
        readonly Dictionary<Type, int> kinds = new();
        readonly List<SchemeLayout> layouts = new();
        readonly List<SchemeNode> nodes = new();
        readonly Dictionary<object, int> ids = new(new IdentityComparer());

        sealed class IdentityComparer : IEqualityComparer<object>
        {
            public new bool Equals (object x, object y) => ReferenceEquals (x, y);
            public int GetHashCode (object obj) => RuntimeHelpers.GetHashCode (obj);
        }

        readonly Dictionary<string, int> strings = new(StringComparer.Ordinal);

        public SchemeGraph Encode (IDictionary<string, ResourceScheme> source, bool hibiki)
        {
            var roots = new Dictionary<string, int>();
            foreach (var pair in source)
            {
                var tag = pair.Key;
                var value = pair.Value;
                if (hibiki != (tag == SchemeCodec.HibikiTag)
                    || !contracts.AllowsRoot (tag, value?.GetType()))
                    throw new NotSupportedException ("Unregistered scheme for " + tag);
                roots.Add (tag, Reference (value));
            }
            return new SchemeGraph {
                Roots = roots, Nodes = nodes.ToArray(), Layouts = layouts.ToArray(),
                Strings = strings.OrderBy (p => p.Value).Select (p => p.Key).ToArray()
            };
        }

        int Reference (object value)
        {
            if (ids.TryGetValue (value, out int id))
                return id;
            ids.Add (value, id = nodes.Count);
            nodes.Add (null);
            nodes[id] = MakeNode (value);
            return id;
        }

        long? Slot (object value)
        {
            if (value == null)
                return null;
            if (value is string s)
            {
                if (!strings.TryGetValue (s, out int id))
                    strings.Add (s, id = strings.Count);
                return id;
            }
            // Store IEEE 754 bits in integer slots without numerical conversion.
            if (value is float f)
                return Unsafe.As<float, int> (ref f);
            if (value is double d)
                return BitConverter.DoubleToInt64Bits (d);
            if (value is ulong u)
                return unchecked ((long)u);
            if (value.GetType().IsPrimitive || value.GetType().IsEnum)
                return Convert.ToInt64 (value);
            return Reference (value);
        }

        SchemeNode MakeNode (object value)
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
            if (!contracts.ByType.TryGetValue (value.GetType(), out var model))
                throw new NotSupportedException ("Unregistered scheme model " + value.GetType().FullName);
            if (!kinds.TryGetValue (model.Type, out int kind))
            {
                kind = layouts.Count;
                kinds.Add (model.Type, kind);
                layouts.Add (new SchemeLayout {
                    Name = SchemeContracts.ModelName (model.Type),
                    Fields = model.Fields.Select (SchemeContracts.FieldKey).ToArray()
                });
            }
            return new SchemeNode { Kind = kind, Slots = model.Fields.Select (f => Slot (f.GetValue (value))).ToArray() };
        }
    }

    internal sealed class SchemeReader
    {
        readonly SchemeContracts contracts = SchemeContracts.Shared.Value;
        readonly SchemeContracts.Model[] models;
        readonly SchemeGraph graph;
        readonly object[] cache;
        readonly HashSet<int> reading = new();

        internal SchemeReader (SchemeGraph graph)
        {
            if (graph.Nodes == null || graph.Nodes.Length > 250000 || graph.Strings == null || graph.Roots == null)
                throw new InvalidDataException ("Invalid scheme graph.");
            this.graph = graph;
            models = contracts.Bind (graph.Layouts);
            cache = new object[graph.Nodes.Length];
        }

        internal Dictionary<string, ResourceScheme> Decode (bool hibiki)
        {
            var result = new Dictionary<string, ResourceScheme>();
            foreach (var pair in graph.Roots)
            {
                var tag = pair.Key;
                int id = pair.Value;
                if (hibiki != (tag == SchemeCodec.HibikiTag) || (uint)id >= (uint)graph.Nodes.Length
                    || graph.Nodes[id] == null || (uint)graph.Nodes[id].Kind >= (uint)models.Length)
                    throw new InvalidDataException ("Invalid scheme root: " + tag);
                var type = models[graph.Nodes[id].Kind].Type;
                if (!contracts.AllowsRoot (tag, type))
                    throw new InvalidDataException ("Mismatched scheme: " + tag);
                result.Add (tag, (ResourceScheme)Value (type, id));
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
            if (expected == typeof(float))
            {
                int bits = checked ((int)number);
                return Unsafe.As<int, float> (ref bits);
            }
            if (expected == typeof(double))
                return BitConverter.Int64BitsToDouble (number);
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
            if ((uint)node.Kind >= (uint)models.Length)
                throw new InvalidDataException ("Unknown scheme model.");
            var model = models[node.Kind];
            if (!type.IsAssignableFrom (model.Type) || model.Fields.Length != slots.Length)
                throw new InvalidDataException ("Invalid model for " + type.FullName);

            // Only fixed, local data contracts can reach this point. In particular
            // we never resolve names or invoke constructors supplied by a file.
#if NET10_0_OR_GREATER
            var obj = RuntimeHelpers.GetUninitializedObject (model.Type);
#else
            var obj = FormatterServices.GetUninitializedObject (model.Type);
#endif
            for (int i = 0; i < slots.Length; ++i)
                model.Fields[i].SetValue (obj, Value (model.Fields[i].FieldType, slots[i]));
            model.Initialize?.Invoke (obj, new object[] { default(StreamingContext) });
            return obj;
        }
    }
}
