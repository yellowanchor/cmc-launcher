export interface OsRule {
  name?: 'windows' | 'osx' | 'linux'
  arch?: string
  version?: string
}

export interface Rule {
  action: 'allow' | 'deny'
  os?: OsRule
  features?: Record<string, boolean>
}

export interface RuleContext {
  osName: 'windows' | 'osx' | 'linux'
  osArch: string
  osVersion: string
  features: Record<string, boolean>
}

export function currentContext(features: Record<string, boolean> = {}): RuleContext {
  const arch = process.arch === 'x64' ? 'x64' : process.arch === 'arm64' ? 'arm64' : process.arch
  return {
    osName: process.platform === 'win32' ? 'windows' : process.platform === 'darwin' ? 'osx' : 'linux',
    osArch: arch,
    osVersion: process.getSystemVersion?.() ?? '',
    features
  }
}

function matches(rule: Rule, ctx: RuleContext): boolean {
  if (rule.os) {
    if (rule.os.name && rule.os.name !== ctx.osName) return false
    if (rule.os.arch && rule.os.arch !== ctx.osArch) return false
    if (rule.os.version) {
      try {
        if (!new RegExp(rule.os.version).test(ctx.osVersion)) return false
      } catch {
        return false
      }
    }
  }
  if (rule.features) {
    for (const [key, value] of Object.entries(rule.features)) {
      if ((ctx.features[key] ?? false) !== value) return false
    }
  }
  return true
}

/**
 * Mojang rule evaluation: no rules means allowed; otherwise the *last* matching
 * rule wins and anything unmatched is denied.
 */
export function isAllowed(rules: Rule[] | undefined, ctx: RuleContext): boolean {
  if (!rules || rules.length === 0) return true
  let allowed = false
  for (const rule of rules) {
    if (matches(rule, ctx)) allowed = rule.action === 'allow'
  }
  return allowed
}
