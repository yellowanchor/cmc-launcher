import { describe, expect, it } from 'vitest'
import { autoJoinArgs, splitExtraArgs } from './launchArgs'

describe('splitExtraArgs', () => {
  it('splits on whitespace and keeps quoted values together', () => {
    expect(splitExtraArgs('--foo bar "a b" -Dx=1')).toEqual(['--foo', 'bar', 'a b', '-Dx=1'])
    expect(splitExtraArgs('   ')).toEqual([])
  })
})

describe('autoJoinArgs', () => {
  it('defaults to port 25565', () => {
    expect(autoJoinArgs('play.example.com')).toEqual(['--server', 'play.example.com', '--port', '25565'])
  })

  it('honours an explicit port', () => {
    expect(autoJoinArgs('host:25566')).toEqual(['--server', 'host', '--port', '25566'])
  })

  it('returns nothing for an empty or invalid address', () => {
    expect(autoJoinArgs('')).toEqual([])
    expect(autoJoinArgs('host:99999')).toEqual([])
  })
})
