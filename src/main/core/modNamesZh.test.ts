import { describe, expect, it } from 'vitest'
import { parseMcmodSearch } from './modNamesZh'

const PAGE = `
<ul class="result">
  <li><a target="_blank" href="https://www.mcmod.cn/class/2021.html">机械动力 (<em>Create</em>)</a></li>
  <li><a target="_blank" href="https://www.mcmod.cn/class/4446.html">钠 (<em>Sodium</em>)</a></li>
  <li><a target="_blank" href="https://www.mcmod.cn/class/714.html">[Mek] 通用机械 (<em>Mekanism</em>)</a></li>
</ul>
`

describe('modNamesZh', () => {
  it('extracts the chinese name that precedes the english title', () => {
    expect(parseMcmodSearch(PAGE, 'Create')).toBe('机械动力')
    expect(parseMcmodSearch(PAGE, 'sodium')).toBe('钠')
    expect(parseMcmodSearch(PAGE, 'Mekanism')).toBe('通用机械')
  })

  it('returns empty when nothing matches the english title', () => {
    expect(parseMcmodSearch(PAGE, 'Totally Unknown Mod')).toBe('')
    expect(parseMcmodSearch('', 'Create')).toBe('')
  })

  it('ignores rows whose chinese part is missing', () => {
    const html = '<a href="#">(<em>Create</em>)</a>'
    expect(parseMcmodSearch(html, 'Create')).toBe('')
  })
})
