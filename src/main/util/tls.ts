/** Whether TLS certificates must be verified (设置 → 下载 → 正版登录时验证 SSL). */
let verify = true

export function setVerifySsl(enabled: boolean): void {
  verify = enabled
}

export function shouldVerifySsl(): boolean {
  return verify
}
