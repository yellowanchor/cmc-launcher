/**
 * Minimal NBT (Named Binary Tag) reader/writer.
 *
 * Minecraft stores a handful of small files as NBT — most importantly
 * `servers.dat` (`{ servers: [ { name, ip, icon, acceptTextures } ] }`) and
 * `level.dat`. The launcher only needs to round-trip those files, so this is a
 * compact implementation of every tag the game currently uses instead of a
 * dependency. Big-endian, as defined by the format.
 *
 * Unknown / unsupported tags fail loudly rather than silently dropping data:
 * writing a broken `servers.dat` back would make Minecraft reset the list.
 */

/** Tag ids from the NBT specification. */
export const TAG = {
  byte: 1,
  short: 2,
  int: 3,
  long: 4,
  float: 5,
  double: 6,
  byteArray: 7,
  string: 8,
  list: 9,
  compound: 10,
  intArray: 11,
  longArray: 12
} as const

/** `0` is TAG_End: only valid as the element type of an empty list. */
export type TagId = 0 | (typeof TAG)[keyof typeof TAG]

export type NbtTag =
  | { type: 'byte'; value: number }
  | { type: 'short'; value: number }
  | { type: 'int'; value: number }
  | { type: 'long'; value: bigint }
  | { type: 'float'; value: number }
  | { type: 'double'; value: number }
  | { type: 'byteArray'; value: number[] }
  | { type: 'string'; value: string }
  | { type: 'list'; elementType: TagId; value: NbtTag[] }
  | { type: 'compound'; value: Record<string, NbtTag> }
  | { type: 'intArray'; value: number[] }
  | { type: 'longArray'; value: bigint[] }

export type CompoundTag = { type: 'compound'; value: Record<string, NbtTag> }

const TAG_NAME: Record<number, NbtTag['type']> = {
  [TAG.byte]: 'byte',
  [TAG.short]: 'short',
  [TAG.int]: 'int',
  [TAG.long]: 'long',
  [TAG.float]: 'float',
  [TAG.double]: 'double',
  [TAG.byteArray]: 'byteArray',
  [TAG.string]: 'string',
  [TAG.list]: 'list',
  [TAG.compound]: 'compound',
  [TAG.intArray]: 'intArray',
  [TAG.longArray]: 'longArray'
}

class Reader {
  private offset = 0

  constructor(private readonly buf: Buffer) {}

  get remaining(): number {
    return this.buf.length - this.offset
  }

  byte(): number {
    if (this.remaining < 1) throw new Error('NBT 数据提前结束（byte）')
    return this.buf.readInt8(this.offset++)
  }

  ubyte(): number {
    if (this.remaining < 1) throw new Error('NBT 数据提前结束（ubyte）')
    return this.buf.readUInt8(this.offset++)
  }

  short(): number {
    this.need(2)
    const value = this.buf.readInt16BE(this.offset)
    this.offset += 2
    return value
  }

  ushort(): number {
    this.need(2)
    const value = this.buf.readUInt16BE(this.offset)
    this.offset += 2
    return value
  }

  int(): number {
    this.need(4)
    const value = this.buf.readInt32BE(this.offset)
    this.offset += 4
    return value
  }

  long(): bigint {
    this.need(8)
    const value = this.buf.readBigInt64BE(this.offset)
    this.offset += 8
    return value
  }

  float(): number {
    this.need(4)
    const value = this.buf.readFloatBE(this.offset)
    this.offset += 4
    return value
  }

  double(): number {
    this.need(8)
    const value = this.buf.readDoubleBE(this.offset)
    this.offset += 8
    return value
  }

  /** NBT strings are UTF-8 with a 16-bit unsigned length prefix. */
  string(): string {
    const length = this.ushort()
    this.need(length)
    const value = this.buf.toString('utf8', this.offset, this.offset + length)
    this.offset += length
    return value
  }

  skip(count: number): void {
    this.need(count)
    this.offset += count
  }

  private need(count: number): void {
    if (this.remaining < count) throw new Error('NBT 数据提前结束')
  }
}

function readPayload(reader: Reader, id: TagId): NbtTag {
  switch (id) {
    case TAG.byte:
      return { type: 'byte', value: reader.byte() }
    case TAG.short:
      return { type: 'short', value: reader.short() }
    case TAG.int:
      return { type: 'int', value: reader.int() }
    case TAG.long:
      return { type: 'long', value: reader.long() }
    case TAG.float:
      return { type: 'float', value: reader.float() }
    case TAG.double:
      return { type: 'double', value: reader.double() }
    case TAG.byteArray: {
      const length = reader.int()
      if (length < 0) throw new Error('NBT 字节数组长度非法')
      const value: number[] = []
      for (let i = 0; i < length; i += 1) value.push(reader.byte())
      return { type: 'byteArray', value }
    }
    case TAG.string:
      return { type: 'string', value: reader.string() }
    case TAG.list: {
      const elementType = reader.ubyte() as TagId
      const length = reader.int()
      if (length < 0) throw new Error('NBT 列表长度非法')
      const value: NbtTag[] = []
      for (let i = 0; i < length; i += 1) {
        // Empty lists carry TAG_End (0) as their element type; no payload follows.
        if (elementType === 0) break
        value.push(readPayload(reader, elementType))
      }
      return { type: 'list', elementType, value }
    }
    case TAG.compound: {
      const value: Record<string, NbtTag> = {}
      for (;;) {
        const childId = reader.ubyte() as TagId
        if (childId === 0) break
        const name = reader.string()
        value[name] = readPayload(reader, childId)
      }
      return { type: 'compound', value }
    }
    case TAG.intArray: {
      const length = reader.int()
      if (length < 0) throw new Error('NBT int 数组长度非法')
      const value: number[] = []
      for (let i = 0; i < length; i += 1) value.push(reader.int())
      return { type: 'intArray', value }
    }
    case TAG.longArray: {
      const length = reader.int()
      if (length < 0) throw new Error('NBT long 数组长度非法')
      const value: bigint[] = []
      for (let i = 0; i < length; i += 1) value.push(reader.long())
      return { type: 'longArray', value }
    }
    default:
      throw new Error(`不支持的 NBT 标签类型 ${String(id)}`)
  }
}

/**
 * Parse a whole NBT document. `servers.dat` and `level.dat` both use a nameless
 * root compound: tag id 10, empty name, then the payload.
 */
export function parseNbt(input: Buffer): CompoundTag {
  const reader = new Reader(input)
  const id = reader.ubyte() as TagId
  if (id !== TAG.compound) throw new Error('NBT 根标签不是 compound')
  reader.string() // root name is empty in practice, but the format has room for one
  const root = readPayload(reader, id)
  if (root.type !== 'compound') throw new Error('NBT 根标签不是 compound')
  return root
}

class Writer {
  private readonly chunks: Buffer[] = []

  ubyte(value: number): void {
    this.chunks.push(Buffer.from([value & 0xff]))
  }

  short(value: number): void {
    const buf = Buffer.alloc(2)
    buf.writeInt16BE(value)
    this.chunks.push(buf)
  }

  int(value: number): void {
    const buf = Buffer.alloc(4)
    buf.writeInt32BE(value)
    this.chunks.push(buf)
  }

  long(value: bigint): void {
    const buf = Buffer.alloc(8)
    buf.writeBigInt64BE(value)
    this.chunks.push(buf)
  }

  float(value: number): void {
    const buf = Buffer.alloc(4)
    buf.writeFloatBE(value)
    this.chunks.push(buf)
  }

  double(value: number): void {
    const buf = Buffer.alloc(8)
    buf.writeDoubleBE(value)
    this.chunks.push(buf)
  }

  /** Length-prefixed UTF-8; the format counts bytes, not characters. */
  string(value: string): void {
    const raw = Buffer.from(value, 'utf8')
    if (raw.length > 0xffff) throw new Error('NBT 字符串超过 65535 字节')
    this.short(raw.length)
    this.chunks.push(raw)
  }

  concat(): Buffer {
    return Buffer.concat(this.chunks)
  }
}

function writePayload(writer: Writer, tag: NbtTag): void {
  switch (tag.type) {
    case 'byte':
      writer.ubyte(tag.value)
      return
    case 'short':
      writer.short(tag.value)
      return
    case 'int':
      writer.int(tag.value)
      return
    case 'long':
      writer.long(tag.value)
      return
    case 'float':
      writer.float(tag.value)
      return
    case 'double':
      writer.double(tag.value)
      return
    case 'byteArray':
      writer.int(tag.value.length)
      for (const item of tag.value) writer.ubyte(item)
      return
    case 'string':
      writer.string(tag.value)
      return
    case 'list': {
      writer.ubyte(tag.value.length === 0 ? 0 : tag.elementType)
      writer.int(tag.value.length)
      for (const item of tag.value) writePayload(writer, item)
      return
    }
    case 'compound': {
      for (const [name, child] of Object.entries(tag.value)) {
        writer.ubyte(tagIdOf(child))
        writer.string(name)
        writePayload(writer, child)
      }
      writer.ubyte(0)
      return
    }
    case 'intArray':
      writer.int(tag.value.length)
      for (const item of tag.value) writer.int(item)
      return
    case 'longArray':
      writer.int(tag.value.length)
      for (const item of tag.value) writer.long(item)
      return
  }
}

export function tagIdOf(tag: NbtTag): TagId {
  const entry = Object.entries(TAG_NAME).find(([, name]) => name === tag.type)
  if (!entry) throw new Error(`未知 NBT 标签 ${tag.type}`)
  return Number(entry[0]) as TagId
}

/** Serialise a compound with the conventional nameless root. */
export function writeNbt(root: CompoundTag): Buffer {
  const writer = new Writer()
  writer.ubyte(TAG.compound)
  writer.short(0)
  writePayload(writer, root)
  return writer.concat()
}
