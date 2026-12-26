import type { EngineInterface, Register, SessionRateLimit } from 'claude-code'

// The Notch app watches ~/.notch/usage.json and draws the plan usage bars. Nothing is drawn in Claude Code itself.

let lastWritten = ''

async function write($: EngineInterface, rateLimits: readonly SessionRateLimit[]) {
  // Empty = not a subscription, or no API response yet this session. Never clobber a real reading with that.
  if (rateLimits.length === 0) return
  const windows = rateLimits.map(r => ({ kind: r.kind, percentUsed: r.percentUsed, resetsAt: r.resetsAt ?? null }))
  const key = JSON.stringify(windows)
  if (key === lastWritten) return
  const slashes = (path: string) => path.split(String.fromCharCode(92)).join('/')
  const custom = await $.env.get('NOTCH_DIR')
  const profile = await $.env.get('USERPROFILE')
  const dir = custom ? slashes(custom) : profile ? `${slashes(profile)}/.notch` : ''
  if (!dir) return
  const body = JSON.stringify({ updated: new Date(await $.clock.now()).toISOString(), rateLimits: windows })
  await $.fs.write(`${dir}/usage.json`, body + '\n')
  lastWritten = key
}

export const register: Register = on => {
  on('session.start', async ($, e, next) => {
    const result = await next(e)
    try {
      await write($, (await $.session.usage()).rateLimits)
    } catch {
      // A usage file is never worth breaking a session over.
    }
    return result
  })

  on('session.measure', async ($, e, next) => {
    try {
      if (e.changed.includes('rateLimits')) await write($, e.rateLimits)
    } catch {
      // Same: stay silent.
    }
    return next(e)
  })
}
