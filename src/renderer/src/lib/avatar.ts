/**
 * Procedural player head, used when the real skin cannot be fetched.
 *
 * Why not always use `mc-heads.net`: that host is frequently unreachable from
 * mainland China, and an offline account has no server-side skin at all. PCL
 * draws a stand-in head in that case; we draw an 8×8 "Minecraft face" whose
 * colours are derived from the account id, so every account keeps a stable,
 * recognisable avatar without any network round-trip.
 */

/** Small deterministic string hash (FNV-1a), keeps the same account on the same face. */
function hashString(value: string): number {
  let hash = 0x811c9dc5
  for (let i = 0; i < value.length; i += 1) {
    hash ^= value.charCodeAt(i)
    hash = Math.imul(hash, 0x01000193)
  }
  return hash >>> 0
}

function hsl(hue: number, saturation: number, lightness: number): string {
  return `hsl(${hue} ${saturation}% ${lightness}%)`
}

export function faceAvatarDataUrl(seed: string, size = 64): string {
  const hash = hashString(seed)
  const skinHue = hash % 40 // 0–40 ≈ warm skin tones
  const skin = hsl(skinHue, 45, 62)
  const shadow = hsl(skinHue, 45, 48)
  const hairHue = (hash >>> 8) % 360
  const hair = hsl(hairHue, 40, 28)
  const eyeHue = (hash >>> 16) % 360
  const iris = hsl(eyeHue, 55, 35)
  const hasHair = (hash >>> 24) % 3 !== 0 // 2/3 of accounts get hair on top

  // 8×8 grid; each cell is 8 units in a 64-unit viewBox.
  const cells: string[] = []
  const rect = (x: number, y: number, fill: string): string =>
    `<rect x="${x * 8}" y="${y * 8}" width="8" height="8" fill="${fill}"/>`

  cells.push(rect(0, 0, skin), rect(1, 0, skin), rect(2, 0, skin), rect(3, 0, skin))
  cells.push(rect(4, 0, skin), rect(5, 0, skin), rect(6, 0, skin), rect(7, 0, skin))
  for (let y = 1; y <= 6; y += 1) {
    for (let x = 0; x <= 7; x += 1) cells.push(rect(x, y, skin))
  }
  cells.push(rect(0, 7, shadow), rect(1, 7, shadow), rect(6, 7, shadow), rect(7, 7, shadow))

  if (hasHair) {
    for (let x = 0; x <= 7; x += 1) cells.push(rect(x, 0, hair))
    cells.push(rect(0, 1, hair), rect(7, 1, hair))
  }

  // Eyes: white sclera + coloured pupil, two cells wide each.
  const eyeRow = 3
  for (const startX of [1, 5]) {
    cells.push(rect(startX, eyeRow, '#f2f5f8'))
    cells.push(rect(startX + 1, eyeRow, '#f2f5f8'))
    cells.push(rect(startX, eyeRow, iris))
    cells.push(rect(startX + 1, eyeRow, iris))
  }

  // Mouth: one dark cell per side of the centre line.
  cells.push(rect(3, 5, shadow), rect(4, 5, shadow))

  const svg =
    `<svg xmlns="http://www.w3.org/2000/svg" width="${size}" height="${size}" viewBox="0 0 64 64" ` +
    `shape-rendering="crispEdges">${cells.join('')}</svg>`
  return `data:image/svg+xml;utf8,${encodeURIComponent(svg)}`
}

/** Remote skin head when the account is a real Mojang/MSA account. */
export function remoteAvatarUrl(uuid: string, size = 64): string {
  return `https://mc-heads.net/avatar/${encodeURIComponent(uuid)}/${size}`
}
