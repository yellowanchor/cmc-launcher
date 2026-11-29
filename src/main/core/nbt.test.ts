import { describe, expect, it } from 'vitest'
import { parseNbt, writeNbt, type CompoundTag } from './nbt'

describe('nbt', () => {
  it('round-trips a servers-style compound', () => {
    const root: CompoundTag = {
      type: 'compound',
      value: {
        servers: {
          type: 'list',
          elementType: 10,
          value: [
            {
              type: 'compound',
              value: {
                name: { type: 'string', value: '本地' },
                ip: { type: 'string', value: '127.0.0.1:25565' },
                acceptTextures: { type: 'byte', value: 1 }
              }
            }
          ]
        }
      }
    }
    const parsed = parseNbt(writeNbt(root))
    expect(parsed).toEqual(root)
  })

  it('round-trips every supported scalar and array tag', () => {
    const root: CompoundTag = {
      type: 'compound',
      value: {
        b: { type: 'byte', value: -7 },
        s: { type: 'short', value: -300 },
        i: { type: 'int', value: 123456 },
        l: { type: 'long', value: 9007199254740993n },
        f: { type: 'float', value: 1.5 },
        d: { type: 'double', value: 2.25 },
        ba: { type: 'byteArray', value: [1, -2, 3] },
        ia: { type: 'intArray', value: [1, 2, 3] },
        la: { type: 'longArray', value: [4n, 5n] },
        str: { type: 'string', value: '中文 and ASCII' }
      }
    }
    expect(parseNbt(writeNbt(root))).toEqual(root)
  })

  it('keeps nested compounds and empty lists intact', () => {
    const root: CompoundTag = {
      type: 'compound',
      value: {
        nested: { type: 'compound', value: { a: { type: 'int', value: 1 } } },
        empty: { type: 'list', elementType: 0, value: [] }
      }
    }
    const parsed = parseNbt(writeNbt(root))
    expect(parsed.value['nested']).toEqual(root.value['nested'])
    expect(parsed.value['empty']).toEqual({ type: 'list', elementType: 0, value: [] })
  })

  it('rejects a truncated buffer instead of returning garbage', () => {
    const buf = writeNbt({ type: 'compound', value: { a: { type: 'string', value: 'hello' } } })
    expect(() => parseNbt(buf.subarray(0, buf.length - 2))).toThrow()
  })

  it('rejects a root that is not a compound', () => {
    expect(() => parseNbt(Buffer.from([8, 0, 0, 0, 0]))).toThrow(/compound/)
  })
})
