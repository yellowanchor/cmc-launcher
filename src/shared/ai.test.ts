import { describe, expect, it } from 'vitest'
import {
  REPORT_SECTIONS,
  buildFixedPrompt,
  buildSystemPrompt,
  contextBytes,
  defaultAiConfig,
  hasAllReportSections,
  normalizeAiConfig,
  truncateLines,
  type CrashContext
} from './ai'

function tinyContext(): CrashContext {
  return {
    createdAt: new Date('2026-11-29T14:00:00+08:00').toISOString(),
    system: {
      launcherVersion: '0.1.0',
      electron: '45.5.0',
      node: '24.22.3',
      os: 'Windows 11',
      arch: 'x64',
      totalMemMB: 32768
    },
    version: {
      id: '26.3',
      name: '26.3',
      mcVersion: '26.3',
      loader: { type: 'fabric', version: '0.20.1' },
      requiredJavaMajor: 25,
      memoryMB: 8192,
      windowMode: 'default',
      isolation: true,
      jvmArgs: []
    },
    java: { path: 'C:/jdk/bin/java.exe', version: '25.0.1', vendor: 'Eclipse Adoptium', arch: 'x64' },
    exit: { code: 1, uptimeMs: 4000, stoppedByUser: false, sawStopping: false, classified: 'crash' },
    logs: {
      launcherLog: 'launch: start',
      gameStdout: '[main/INFO]: Loading Minecraft 26.3',
      gameStderr: 'java.lang.UnsatisfiedLinkError: no lwjgl in java.library.path',
      latestLog: '',
      crashReport: ''
    },
    sources: {},
    notes: []
  }
}

describe('ai defaults and normalisation', () => {
  it('ships disabled with an http provider', () => {
    const config = defaultAiConfig()
    expect(config.enabled).toBe(false)
    expect(config.autoAnalyze).toBe(false)
    expect(config.provider).toBe('http')
    expect(config.include.launcherLog).toBe(true)
  })

  it('clamps numbers and rejects unknown providers', () => {
    const config = normalizeAiConfig({
      provider: 'nope',
      maxTotalKB: 99999,
      keepReports: 0,
      http: { temperature: 9, maxOutputTokens: 5, timeoutMs: 10 },
      include: { gameStdout: false }
    })
    expect(config.provider).toBe('http')
    expect(config.maxTotalKB).toBeLessThanOrEqual(1024)
    expect(config.keepReports).toBeGreaterThanOrEqual(1)
    expect(config.http.temperature).toBe(2)
    expect(config.http.maxOutputTokens).toBeGreaterThanOrEqual(128)
    expect(config.http.timeoutMs).toBeGreaterThanOrEqual(5000)
    expect(config.include.gameStdout).toBe(false)
    expect(config.include.latestLog).toBe(true)
  })
})

describe('log truncation', () => {
  it('keeps the tail and reports how many lines were dropped', () => {
    const text = Array.from({ length: 10 }, (_, index) => `line ${index}`).join('\n')
    const result = truncateLines(text, 3)
    expect(result.omitted).toBe(7)
    expect(result.text.split('\n')).toEqual(['line 7', 'line 8', 'line 9'])
  })

  it('leaves short logs untouched', () => {
    expect(truncateLines('a\nb', 5)).toEqual({ text: 'a\nb', omitted: 0 })
    expect(truncateLines('', 5)).toEqual({ text: '', omitted: 0 })
  })
})

describe('prompts', () => {
  it('asks for every fixed section', () => {
    const prompt = buildFixedPrompt(tinyContext())
    for (const section of REPORT_SECTIONS) {
      expect(prompt).toContain(section)
    }
    expect(buildSystemPrompt()).toContain('CMC')
  })

  it('detects whether a report follows the fixed layout', () => {
    const good = REPORT_SECTIONS.map((title, index) => `### ${'一二三四五六'[index]}、${title}\n内容`).join('\n\n')
    expect(hasAllReportSections(good)).toBe(true)
    expect(hasAllReportSections('## 结论\n看起来是缺少 lwjgl')).toBe(false)
  })
})

describe('context size', () => {
  it('counts UTF-8 bytes rather than characters', () => {
    const context = tinyContext()
    // Chinese text is 3 bytes per character, so the byte count must exceed the
    // character count of the same JSON string.
    context.version.name = '落幕曲 · 整合包'
    context.notes.push('缺少 crash-reports 目录')
    const bytes = contextBytes(context)
    expect(bytes).toBeGreaterThan(JSON.stringify(context).length)
  })
})
