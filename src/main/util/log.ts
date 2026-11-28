import { createWriteStream, mkdirSync, WriteStream } from 'node:fs'
import { join } from 'node:path'
import { CH, LogLine } from '@shared/types'
import { getPaths } from '../paths'
import { electron } from '../electron'

let sink: WriteStream | null = null
let sinkDay = ''

function dayStamp(): string {
  const d = new Date()
  return `${d.getFullYear()}${String(d.getMonth() + 1).padStart(2, '0')}${String(d.getDate()).padStart(2, '0')}`
}

function logSink(): WriteStream {
  const day = dayStamp()
  if (!sink || sinkDay !== day) {
    sink?.end()
    mkdirSync(getPaths().logsDir, { recursive: true })
    sink = createWriteStream(join(getPaths().logsDir, `cmc-${day}.log`), { flags: 'a' })
    sinkDay = day
  }
  return sink
}

function nowTime(): string {
  const d = new Date()
  return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}:${String(
    d.getSeconds()
  ).padStart(2, '0')}`
}

/** Append a log line; `tag` is kept in the file, UI treats non-std streams as system. */
export function log(tag: LogLine['stream'] | string, text: string): void {
  const stream: LogLine['stream'] = tag === 'stdout' || tag === 'stderr' ? tag : 'system'
  const line: LogLine = { time: nowTime(), stream, text: text.replace(/\r?\n$/, '') }
  try {
    logSink().write(`[${line.time}] ${tag}: ${line.text}\n`)
  } catch {
    /* logging must never throw */
  }
  const windows = electron()?.BrowserWindow.getAllWindows() ?? []
  for (const win of windows) {
    if (!win.isDestroyed()) win.webContents.send(CH.eventLog, line)
  }
}

export const sys = (text: string): void => log('system', text)
