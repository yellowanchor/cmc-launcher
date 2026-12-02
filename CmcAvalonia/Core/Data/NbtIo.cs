using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using CmcAvalonia.Core.Launcher;

namespace CmcAvalonia.Core.Data;

/// <summary>
/// 最小 NBT（Named Binary Tag）读写实现，只服务 <c>servers.dat</c> 这类小文件。
///
/// 为什么要自己写：启动器不想为一个 30 行的文件引入 NBT 库依赖；而且必须
/// **读进来什么就写回去什么**——PCL / 别的启动器可能往 servers.dat 里塞了我们不认识的
/// 字段，丢掉它们等于悄悄改坏玩家的服务器列表。
///
/// 格式要点（大端）：
/// <list type="bullet">
///   <item>TAG_Compound 根标签：1 字节 tag id(10) + 2 字节名字长度(0) + payload；</item>
///   <item>TAG_String：2 字节 UTF-8 字节长度 + 内容；</item>
///   <item>TAG_List：1 字节元素类型 + 4 字节长度 + 元素 payload（类型 0 = 空表，无 payload）。</item>
/// </list>
/// </summary>
public abstract class NbtTag
{
    public abstract byte Id { get; }
}

public sealed class NbtByte : NbtTag
{
    public NbtByte(byte value) => Value = value;
    public byte Value { get; set; }
    public override byte Id => 1;
}

public sealed class NbtShort : NbtTag
{
    public NbtShort(short value) => Value = value;
    public short Value { get; set; }
    public override byte Id => 2;
}

public sealed class NbtInt : NbtTag
{
    public NbtInt(int value) => Value = value;
    public int Value { get; set; }
    public override byte Id => 3;
}

public sealed class NbtLong : NbtTag
{
    public NbtLong(long value) => Value = value;
    public long Value { get; set; }
    public override byte Id => 4;
}

public sealed class NbtFloat : NbtTag
{
    public NbtFloat(float value) => Value = value;
    public float Value { get; set; }
    public override byte Id => 5;
}

public sealed class NbtDouble : NbtTag
{
    public NbtDouble(double value) => Value = value;
    public double Value { get; set; }
    public override byte Id => 6;
}

public sealed class NbtByteArray : NbtTag
{
    public NbtByteArray(byte[] value) => Value = value;
    public byte[] Value { get; set; }
    public override byte Id => 7;
}

public sealed class NbtString : NbtTag
{
    public NbtString(string value) => Value = value;
    public string Value { get; set; }
    public override byte Id => 8;
}

public sealed class NbtList : NbtTag
{
    public NbtList(byte elementId, List<NbtTag>? items = null)
    {
        ElementId = elementId;
        Items = items ?? new List<NbtTag>();
    }

    /// <summary>元素类型；空表写 0（TAG_End），见格式说明。</summary>
    public byte ElementId { get; set; }

    public List<NbtTag> Items { get; }

    public override byte Id => 9;
}

public sealed class NbtCompound : NbtTag
{
    /// <summary>用 List 而不是 Dictionary：保持文件里的字段顺序，写回去时字节级更接近原文件。</summary>
    public List<KeyValuePair<string, NbtTag>> Items { get; } = new();

    public override byte Id => 10;

    public NbtTag? this[string name]
    {
        get
        {
            foreach (var item in Items)
            {
                if (string.Equals(item.Key, name, StringComparison.Ordinal)) return item.Value;
            }
            return null;
        }
        set
        {
            for (var i = 0; i < Items.Count; i += 1)
            {
                if (!string.Equals(Items[i].Key, name, StringComparison.Ordinal)) continue;
                if (value is null) Items.RemoveAt(i);
                else Items[i] = new KeyValuePair<string, NbtTag>(name, value);
                return;
            }
            if (value is not null) Items.Add(new KeyValuePair<string, NbtTag>(name, value));
        }
    }

    public void Add(string name, NbtTag tag) => Items.Add(new KeyValuePair<string, NbtTag>(name, tag));

    /// <summary>读字符串字段；字段不是 TAG_String 时返回 null（不是抛异常——文件可能被别的工具改过）。</summary>
    public string? String(string name) => this[name] is NbtString text ? text.Value : null;

    public byte? Byte(string name) => this[name] is NbtByte value ? value.Value : null;
}

public static class NbtIo
{
    /// <summary>读 NBT。文件是 gzip 还是裸 NBT 都能认（servers.dat 裸存，level.dat 用 gzip）。</summary>
    public static NbtCompound Read(byte[] data)
    {
        if (data.Length >= 2 && data[0] == 0x1f && data[1] == 0x8b)
        {
            using var input = new MemoryStream(data);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var buffer = new MemoryStream();
            gzip.CopyTo(buffer);
            data = buffer.ToArray();
        }

        var reader = new NbtReader(data);
        var id = reader.ReadByte();
        if (id != 10) throw new InvalidDataException("NBT 根标签不是 TAG_Compound");
        reader.ReadString(); // 根标签名字（实际总是空串）
        var root = ReadPayload(reader, id);
        return root as NbtCompound ?? throw new InvalidDataException("NBT 根标签不是 compound");
    }

    /// <summary>写 NBT。<paramref name="gzip"/> 为 true 时 gzip 压缩（level.dat 风格）。</summary>
    public static byte[] Write(NbtCompound root, bool gzip = false)
    {
        using var payload = new MemoryStream();
        payload.WriteByte(10); // TAG_Compound
        NbtWriter.WriteString(payload, string.Empty);
        NbtWriter.WritePayload(payload, root);

        if (!gzip) return payload.ToArray();

        using var output = new MemoryStream();
        using (var gzipStream = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            payload.Position = 0;
            payload.CopyTo(gzipStream);
        }
        return output.ToArray();
    }

    internal static NbtTag ReadPayload(NbtReader reader, byte id) => id switch
    {
        1 => new NbtByte(reader.ReadByte()),
        2 => new NbtShort(reader.ReadInt16()),
        3 => new NbtInt(reader.ReadInt32()),
        4 => new NbtLong(reader.ReadInt64()),
        5 => new NbtFloat(reader.ReadSingle()),
        6 => new NbtDouble(reader.ReadDouble()),
        7 => new NbtByteArray(reader.ReadBytes(reader.ReadInt32())),
        8 => new NbtString(reader.ReadString()),
        9 => ReadList(reader),
        10 => ReadCompound(reader),
        11 => ReadIntArray(reader),
        12 => ReadLongArray(reader),
        _ => throw new InvalidDataException($"不支持的 NBT 标签类型 {id}")
    };

    private static NbtList ReadList(NbtReader reader)
    {
        var elementId = reader.ReadByte();
        var count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("NBT 列表长度非法");

        var list = new NbtList(elementId);
        if (elementId == 0) return list; // 空表：只有类型 + 长度
        for (var i = 0; i < count; i += 1) list.Items.Add(ReadPayload(reader, elementId));
        return list;
    }

    private static NbtCompound ReadCompound(NbtReader reader)
    {
        var compound = new NbtCompound();
        while (true)
        {
            var id = reader.ReadByte();
            if (id == 0) return compound;
            var name = reader.ReadString();
            compound.Add(name, ReadPayload(reader, id));
        }
    }

    private static NbtByteArray ReadIntArray(NbtReader reader)
    {
        var count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("NBT int 数组长度非法");
        var bytes = new byte[count * 4];
        for (var i = 0; i < count; i += 1)
        {
            var value = reader.ReadInt32();
            bytes[i * 4] = (byte)(value >> 24);
            bytes[(i * 4) + 1] = (byte)(value >> 16);
            bytes[(i * 4) + 2] = (byte)(value >> 8);
            bytes[(i * 4) + 3] = (byte)value;
        }
        return new NbtByteArray(bytes);
    }

    private static NbtByteArray ReadLongArray(NbtReader reader)
    {
        var count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("NBT long 数组长度非法");
        var bytes = new byte[count * 8];
        for (var i = 0; i < count; i += 1)
        {
            var value = reader.ReadInt64();
            for (var b = 0; b < 8; b += 1) bytes[(i * 8) + b] = (byte)(value >> (56 - (b * 8)));
        }
        return new NbtByteArray(bytes);
    }
}

internal sealed class NbtReader
{
    private readonly byte[] _data;
    private int _offset;

    public NbtReader(byte[] data) => _data = data;

    public byte ReadByte()
    {
        Need(1);
        return _data[_offset++];
    }

    public short ReadInt16()
    {
        Need(2);
        var value = (short)((_data[_offset] << 8) | _data[_offset + 1]);
        _offset += 2;
        return value;
    }

    public int ReadInt32()
    {
        Need(4);
        var value = (_data[_offset] << 24) | (_data[_offset + 1] << 16) | (_data[_offset + 2] << 8) | _data[_offset + 3];
        _offset += 4;
        return value;
    }

    public long ReadInt64()
    {
        var high = (uint)ReadInt32();
        var low = (uint)ReadInt32();
        return (long)(((ulong)high << 32) | low);
    }

    public float ReadSingle() => BitConverter.Int32BitsToSingle(ReadInt32());

    public double ReadDouble() => BitConverter.Int64BitsToDouble(ReadInt64());

    public byte[] ReadBytes(int count)
    {
        if (count < 0) throw new InvalidDataException("NBT 字节数组长度非法");
        Need(count);
        var value = new byte[count];
        Array.Copy(_data, _offset, value, 0, count);
        _offset += count;
        return value;
    }

    public string ReadString()
    {
        var length = (ushort)((ReadByte() << 8) | ReadByte());
        Need(length);
        var value = Encoding.UTF8.GetString(_data, _offset, length);
        _offset += length;
        return value;
    }

    private void Need(int count)
    {
        if (_data.Length - _offset < count) throw new InvalidDataException("NBT 数据提前结束");
    }
}

internal static class NbtWriter
{
    public static void WritePayload(Stream stream, NbtTag tag)
    {
        switch (tag)
        {
            case NbtByte b: stream.WriteByte(b.Value); break;
            case NbtShort s: WriteInt16(stream, s.Value); break;
            case NbtInt i: WriteInt32(stream, i.Value); break;
            case NbtLong l: WriteInt64(stream, l.Value); break;
            case NbtFloat f: WriteInt32(stream, BitConverter.SingleToInt32Bits(f.Value)); break;
            case NbtDouble d: WriteInt64(stream, BitConverter.DoubleToInt64Bits(d.Value)); break;
            case NbtByteArray a: WriteInt32(stream, a.Value.Length); stream.Write(a.Value, 0, a.Value.Length); break;
            case NbtString str:
                var raw = Encoding.UTF8.GetBytes(str.Value ?? string.Empty);
                if (raw.Length > 0xffff) throw new InvalidDataException("NBT 字符串超过 65535 字节");
                WriteInt16(stream, (short)raw.Length);
                stream.Write(raw, 0, raw.Length);
                break;
            case NbtList list:
                stream.WriteByte(list.Items.Count == 0 ? (byte)0 : list.ElementId);
                WriteInt32(stream, list.Items.Count);
                foreach (var item in list.Items) WritePayload(stream, item);
                break;
            case NbtCompound compound:
                foreach (var item in compound.Items)
                {
                    stream.WriteByte(item.Value.Id);
                    WriteString(stream, item.Key);
                    WritePayload(stream, item.Value);
                }
                stream.WriteByte(0);
                break;
            default:
                throw new InvalidDataException($"不支持的 NBT 标签 {tag.GetType().Name}");
        }
    }

    public static void WriteString(Stream stream, string value)
    {
        var raw = Encoding.UTF8.GetBytes(value ?? string.Empty);
        if (raw.Length > 0xffff) throw new InvalidDataException("NBT 字符串超过 65535 字节");
        WriteInt16(stream, (short)raw.Length);
        stream.Write(raw, 0, raw.Length);
    }

    private static void WriteInt16(Stream stream, short value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        for (var shift = 56; shift >= 0; shift -= 8) stream.WriteByte((byte)(value >> shift));
    }
}
