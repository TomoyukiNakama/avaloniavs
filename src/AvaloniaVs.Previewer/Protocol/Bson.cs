using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AvaloniaVs.Previewer.Protocol
{
    /// <summary>
    /// A minimal BSON codec covering exactly what the Avalonia designer protocol uses:
    /// documents, arrays, strings, int32/int64, doubles, booleans, binary and null.
    /// Ported in spirit from AvaloniaRider's Jackson-based BSON handling, but dependency-free so that it
    /// can be loaded inside devenv.exe without clashing with other extensions' assemblies.
    /// </summary>
    internal static class Bson
    {
        private const byte TypeDouble = 0x01;
        private const byte TypeString = 0x02;
        private const byte TypeDocument = 0x03;
        private const byte TypeArray = 0x04;
        private const byte TypeBinary = 0x05;
        private const byte TypeBoolean = 0x08;
        private const byte TypeNull = 0x0A;
        private const byte TypeInt32 = 0x10;
        private const byte TypeInt64 = 0x12;

        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        // ---------- Writing ----------

        public static byte[] Write(IEnumerable<KeyValuePair<string, object?>> document)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Utf8, leaveOpen: true))
                WriteDocument(writer, document);
            return stream.ToArray();
        }

        private static void WriteDocument(BinaryWriter writer, IEnumerable<KeyValuePair<string, object?>> document)
        {
            var stream = writer.BaseStream;
            var start = stream.Position;
            writer.Write(0); // length placeholder
            foreach (var pair in document)
                WriteElement(writer, pair.Key, pair.Value);
            writer.Write((byte)0);
            var end = stream.Position;
            stream.Position = start;
            writer.Write((int)(end - start));
            stream.Position = end;
        }

        private static void WriteElement(BinaryWriter writer, string name, object? value)
        {
            switch (value)
            {
                case null:
                    WriteHeader(writer, TypeNull, name);
                    break;
                case string s:
                    WriteHeader(writer, TypeString, name);
                    var bytes = Utf8.GetBytes(s);
                    writer.Write(bytes.Length + 1);
                    writer.Write(bytes);
                    writer.Write((byte)0);
                    break;
                case bool b:
                    WriteHeader(writer, TypeBoolean, name);
                    writer.Write(b ? (byte)1 : (byte)0);
                    break;
                case int i:
                    WriteHeader(writer, TypeInt32, name);
                    writer.Write(i);
                    break;
                case Enum e:
                    WriteHeader(writer, TypeInt32, name);
                    writer.Write(Convert.ToInt32(e));
                    break;
                case long l:
                    WriteHeader(writer, TypeInt64, name);
                    writer.Write(l);
                    break;
                case double d:
                    WriteHeader(writer, TypeDouble, name);
                    writer.Write(d);
                    break;
                case float f:
                    WriteHeader(writer, TypeDouble, name);
                    writer.Write((double)f);
                    break;
                case byte[] data:
                    WriteHeader(writer, TypeBinary, name);
                    writer.Write(data.Length);
                    writer.Write((byte)0); // generic subtype
                    writer.Write(data);
                    break;
                case IEnumerable<KeyValuePair<string, object?>> doc:
                    WriteHeader(writer, TypeDocument, name);
                    WriteDocument(writer, doc);
                    break;
                case IEnumerable list:
                    WriteHeader(writer, TypeArray, name);
                    var items = new List<KeyValuePair<string, object?>>();
                    var index = 0;
                    foreach (var item in list)
                        items.Add(new KeyValuePair<string, object?>((index++).ToString(), item));
                    WriteDocument(writer, items);
                    break;
                default:
                    throw new NotSupportedException($"BSON: unsupported value type {value.GetType()} for '{name}'.");
            }
        }

        private static void WriteHeader(BinaryWriter writer, byte type, string name)
        {
            writer.Write(type);
            writer.Write(Utf8.GetBytes(name));
            writer.Write((byte)0);
        }

        // ---------- Reading ----------

        /// <summary>Reads a BSON document. Keys are matched case-insensitively (as AvaloniaRider does).</summary>
        public static Dictionary<string, object?> Read(byte[] data)
        {
            using var reader = new BinaryReader(new MemoryStream(data), Utf8);
            return ReadDocument(reader);
        }

        private static Dictionary<string, object?> ReadDocument(BinaryReader reader)
        {
            var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            var length = reader.ReadInt32();
            var end = reader.BaseStream.Position - 4 + length;
            while (reader.BaseStream.Position < end)
            {
                var type = reader.ReadByte();
                if (type == 0) break;
                var name = ReadCString(reader);
                result[name] = ReadValue(reader, type, name);
            }
            reader.BaseStream.Position = end;
            return result;
        }

        private static object? ReadValue(BinaryReader reader, byte type, string name)
        {
            switch (type)
            {
                case TypeDouble: return reader.ReadDouble();
                case TypeString:
                {
                    var len = reader.ReadInt32();
                    var bytes = reader.ReadBytes(len);
                    return Utf8.GetString(bytes, 0, Math.Max(0, len - 1));
                }
                case TypeDocument: return ReadDocument(reader);
                case TypeArray:
                {
                    var doc = ReadDocument(reader);
                    var list = new List<object?>(doc.Count);
                    foreach (var v in doc.Values) list.Add(v);
                    return list;
                }
                case TypeBinary:
                {
                    var len = reader.ReadInt32();
                    var subtype = reader.ReadByte();
                    if (subtype == 0x02) // old binary subtype: has an extra inner length
                    {
                        var inner = reader.ReadInt32();
                        return reader.ReadBytes(inner);
                    }
                    return reader.ReadBytes(len);
                }
                case TypeBoolean: return reader.ReadByte() != 0;
                case TypeNull: return null;
                case 0x06: return null; // undefined
                case 0x07: return reader.ReadBytes(12); // ObjectId
                case 0x09: return reader.ReadInt64(); // UTC datetime
                case TypeInt32: return reader.ReadInt32();
                case 0x11: return reader.ReadInt64(); // timestamp
                case TypeInt64: return reader.ReadInt64();
                default:
                    throw new InvalidDataException($"BSON: unsupported element type 0x{type:X2} for '{name}'.");
            }
        }

        private static string ReadCString(BinaryReader reader)
        {
            var bytes = new List<byte>();
            byte b;
            while ((b = reader.ReadByte()) != 0) bytes.Add(b);
            return Utf8.GetString(bytes.ToArray());
        }

        // ---------- Typed accessors ----------

        public static string? GetString(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) ? v as string : null;

        public static long GetInt64(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) && v != null ? Convert.ToInt64(v) : 0L;

        public static int GetInt32(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v) : 0;

        public static int? GetNullableInt32(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v) : (int?)null;

        public static double GetDouble(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) && v != null ? Convert.ToDouble(v) : 0.0;

        public static byte[] GetBytes(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) && v is byte[] b ? b : Array.Empty<byte>();

        public static Dictionary<string, object?>? GetDocument(this Dictionary<string, object?> doc, string key) =>
            doc.TryGetValue(key, out var v) ? v as Dictionary<string, object?> : null;
    }
}
