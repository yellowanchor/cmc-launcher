/**
 * Parsing helpers for the per-version 「高级设置」 fields.
 *
 * Kept apart from ipc.ts so they can be unit-tested without Electron.
 */

/** Split a free-form argument line, honouring double quotes. */
export function splitExtraArgs(raw: string): string[] {
  const out: string[] = []
  const pattern = /"([^"]*)"|(\S+)/g
  for (const match of raw.matchAll(pattern)) {
    const value = match[1] ?? match[2]
    if (value) out.push(value)
  }
  return out
}

/** `play.example.com` / `host:25566` → `--server host --port 25566`. */
export function autoJoinArgs(raw: string): string[] {
  const address = raw.trim()
  if (!address) return []
  const match = /^\[?([^\]]+?)\]?(?::(\d{1,5}))?$/.exec(address)
  if (!match) return []
  const port = Number(match[2] ?? 25565)
  if (!Number.isInteger(port) || port < 1 || port > 65535) return []
  return ['--server', match[1] ?? address, '--port', String(port)]
}
