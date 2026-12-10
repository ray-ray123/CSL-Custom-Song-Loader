using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using RebirthCommon.Lists;
using RebirthCommon.Parsing;

namespace StageTourCustomSongs.Game
{
    /// <summary>
    /// Low-level helpers for writing value-type data into IL2CPP objects.
    /// The interop's generic Add(ref T) mis-marshals value types, so elements are
    /// laid out by hand (offsets read from IL2CPP metadata) and passed by pointer.
    /// </summary>
    internal static unsafe class Il2CppUtil
    {
        private static readonly int ObjectHeader = IntPtr.Size * 2;
        private static readonly int ArrayHeader = IntPtr.Size * 4;

        private sealed class Layout
        {
            public int Size;
            public readonly Dictionary<string, int> Offsets = new();
        }

        private static readonly ConcurrentDictionary<IntPtr, Layout> Layouts = new();

        public static IntPtr ClassOf<T>() => Il2CppClassPointerStore<T>.NativeClassPtr;

        private static Layout GetLayout(IntPtr klass)
        {
            return Layouts.GetOrAdd(klass, k =>
            {
                var l = new Layout();
                uint align = 0;
                l.Size = IL2CPP.il2cpp_class_value_size(k, ref align);
                IntPtr iter = IntPtr.Zero;
                IntPtr field;
                while ((field = IL2CPP.il2cpp_class_get_fields(k, ref iter)) != IntPtr.Zero)
                {
                    var name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_field_get_name(field));
                    if ((IL2CPP.il2cpp_field_get_flags(field) & 0x10) != 0) continue; // static
                    l.Offsets[name] = (int)IL2CPP.il2cpp_field_get_offset(field) - ObjectHeader;
                }
                return l;
            });
        }

        public static int ValueSize(IntPtr klass) => GetLayout(klass).Size;

        public static int FieldOffset(IntPtr klass, string name)
        {
            var l = GetLayout(klass);
            if (l.Offsets.TryGetValue(name, out var o)) return o;
            throw new MissingFieldException($"IL2CPP field '{name}' not found");
        }

        public static Microseconds Us(long us) => Unsafe.As<long, Microseconds>(ref us);
        public static long Us(Microseconds m) => Unsafe.As<Microseconds, long>(ref m);

        /// <summary>Builds a native buffer of ValueTuple&lt;A,B&gt; elements and appends it to a NativeList.</summary>
        public static void AppendPairs<TW, A, B>(NativeList<TW> list, IReadOnlyList<(A, B)> items)
            where TW : Il2CppObjectBase, new()
            where A : unmanaged
            where B : unmanaged
        {
            if (list == null || items == null || items.Count == 0) return;
            IntPtr klass = ClassOf<TW>();
            int size = ValueSize(klass);
            int o1 = FieldOffset(klass, "Item1");
            int o2 = FieldOffset(klass, "Item2");

            byte* buf = (byte*)NativeMemory.AllocZeroed((nuint)(size * items.Count));
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    byte* e = buf + i * size;
                    *(A*)(e + o1) = items[i].Item1;
                    *(B*)(e + o2) = items[i].Item2;
                }
                AppendRaw(list, buf, size, items.Count);
            }
            finally { NativeMemory.Free(buf); }
        }

        /// <summary>Appends raw element data. Tries AddRange, then AddUninitialized.</summary>
        public static void AppendRaw<TW>(NativeList<TW> list, byte* data, int elemSize, int count) where TW : new()
        {
            try
            {
                list.AddRange((TW*)data, count);
                return;
            }
            catch (Exception e)
            {
                Plugin.Verbose($"NativeList<{typeof(TW).Name}>.AddRange unavailable ({e.Message}), falling back to AddUninitialized");
            }
            for (int i = 0; i < count; i++)
            {
                byte* dst = (byte*)list.AddUninitialized();
                Buffer.MemoryCopy(data + i * elemSize, dst, elemSize, elemSize);
            }
        }

        /// <summary>Creates a boxed Il2CppSystem.Nullable&lt;T&gt; holding a value.</summary>
        public static Il2CppSystem.Nullable<T> Nullable<T>(T value) where T : unmanaged
        {
            IntPtr klass = ClassOf<Il2CppSystem.Nullable<T>>();
            IntPtr obj = IL2CPP.il2cpp_object_new(klass);
            byte* data = (byte*)IL2CPP.il2cpp_object_unbox(obj);
            *(bool*)(data + FieldOffset(klass, "hasValue")) = true;
            *(T*)(data + FieldOffset(klass, "value")) = value;
            return new Il2CppSystem.Nullable<T>(obj);
        }

        /// <summary>
        /// Builds an IL2CPP array of a non-blittable value type (e.g. StringGroup) from boxed wrappers,
        /// copying each value in and re-writing reference fields through the GC write barrier.
        /// </summary>
        public static IntPtr ValueArray(IntPtr elemClass, IReadOnlyList<Il2CppObjectBase> boxedValues)
        {
            int size = ValueSize(elemClass);
            IntPtr arr = IL2CPP.il2cpp_array_new(elemClass, (ulong)boxedValues.Count);
            var refOffsets = ReferenceFieldOffsets(elemClass);
            for (int i = 0; i < boxedValues.Count; i++)
            {
                byte* src = (byte*)IL2CPP.il2cpp_object_unbox(IL2CPP.Il2CppObjectBaseToPtrNotNull(boxedValues[i]));
                byte* dst = (byte*)arr + ArrayHeader + i * size;
                Buffer.MemoryCopy(src, dst, size, size);
                foreach (var off in refOffsets)
                    IL2CPP.il2cpp_gc_wbarrier_set_field(arr, (IntPtr)(dst + off), *(IntPtr*)(dst + off));
            }
            return arr;
        }

        private static readonly ConcurrentDictionary<IntPtr, List<int>> RefFieldCache = new();

        private static List<int> ReferenceFieldOffsets(IntPtr klass)
        {
            return RefFieldCache.GetOrAdd(klass, k =>
            {
                var result = new List<int>();
                IntPtr iter = IntPtr.Zero;
                IntPtr field;
                while ((field = IL2CPP.il2cpp_class_get_fields(k, ref iter)) != IntPtr.Zero)
                {
                    if ((IL2CPP.il2cpp_field_get_flags(field) & 0x10) != 0) continue;
                    IntPtr type = IL2CPP.il2cpp_field_get_type(field);
                    int kind = IL2CPP.il2cpp_type_get_type(type);
                    bool isRef = kind switch
                    {
                        0x0e or 0x12 or 0x14 or 0x1c or 0x1d => true,               // string, class, array, object, szarray
                        0x15 => !IL2CPP.il2cpp_class_is_valuetype(IL2CPP.il2cpp_class_from_type(type)), // generic inst
                        _ => false,
                    };
                    if (isRef) result.Add((int)IL2CPP.il2cpp_field_get_offset(field) - ObjectHeader);
                }
                return result;
            });
        }

        /// <summary>Reads element i of a NativeList as raw bytes (for debug dumps).</summary>
        public static byte* ListElement<TW>(NativeList<TW> list, int i, out int size) where TW : new()
        {
            size = ValueSize(ClassOf<TW>());
            return (byte*)list._Data_k__BackingField + i * size;
        }
    }
}
