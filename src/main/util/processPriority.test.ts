import { describe, expect, it } from 'vitest'
import { priorityClassFor } from './processPriority'

describe('priorityClassFor', () => {
  it("maps the three levels exactly like PCL's ModLaunch.vb", () => {
    // PCL: 高 → AboveNormal, 中 → Normal, 低 → BelowNormal
    expect(priorityClassFor('high')).toBe('AboveNormal')
    expect(priorityClassFor('normal')).toBe('Normal')
    expect(priorityClassFor('low')).toBe('BelowNormal')
  })

  it('never returns the realtime/idle classes', () => {
    for (const level of ['high', 'normal', 'low'] as const) {
      expect(['AboveNormal', 'Normal', 'BelowNormal']).toContain(priorityClassFor(level))
    }
  })
})
