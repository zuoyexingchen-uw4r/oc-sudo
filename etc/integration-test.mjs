// Integration test for the sudo MCP client + test build of sudo-server (non-elevated, SUDO_TEST auto-approval).
// Run: node sudo/etc/integration-test.mjs
import fs from "node:fs"
import os from "node:os"
import path from "node:path"
import net from "node:net"
import crypto from "node:crypto"
import readline from "node:readline"
import { spawn } from "node:child_process"
import { fileURLToPath } from "node:url"

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const ROOT = path.resolve(__dirname, "..")
const CLIENT = path.join(ROOT, "plugin", "client.mjs")
const TEST_SERVER = path.join(ROOT, "etc", "dist", "sudo-server-test.exe")

const base = fs.mkdtempSync(path.join(os.tmpdir(), "opencode-sudo-it-"))
const home = path.join(base, "sudodata")
const project = path.join(base, "Project One")
const disabledProject = path.join(base, "Disabled Project")
const lockProject = path.join(base, "Lock Project")
for (const d of [home, project, disabledProject, lockProject]) fs.mkdirSync(d, { recursive: true })

function pipeName() {
  const user = (os.userInfo().username || "").toLowerCase()
  // The test server runs with OPENCODE_SUDO_HOME set, so its pipe namespace is salted by that directory.
  let homeNorm = path.win32.resolve(home)
  if (homeNorm.length > 3) homeNorm = homeNorm.replace(/[\\/]+$/, "")
  const input = `${user}|${homeNorm.toLowerCase()}`
  const h = crypto.createHash("sha256").update(input, "utf8").digest("hex").slice(0, 12)
  return `opencode-sudo-v1-${h}`
}
const PIPE = `\\\\.\\pipe\\${pipeName()}`

const now = new Date().toISOString()
function presetCacheKey(command, cwd) {
  const cmdExe = path.join(process.env.SystemRoot || "C:\\Windows", "System32", "cmd.exe")
  const cmdHash = crypto.createHash("sha256").update(fs.readFileSync(cmdExe)).digest("hex")
  const s = `admin\n${cwd}\n${command}\ncmd:${cmdHash}\n`
  return crypto.createHash("sha256").update(s, "utf8").digest("hex")
}
const presetCmd = "echo preset-hit"
const changeScript = path.join(project, "changes.cmd")
fs.writeFileSync(changeScript, "@echo off\r\necho debug-v1\r\n")
const noHashCmd = `call "${changeScript}"`
fs.writeFileSync(path.join(home, "server.json"), JSON.stringify({
  projects: {
    [project]: { key: "123456", enabled: true, lastCall: now, failures: 0, locked: false },
    [disabledProject]: { key: "654321", enabled: false, lastCall: now, failures: 0, locked: false },
    [lockProject]: { key: "111111", enabled: true, lastCall: now, failures: 0, locked: false },
  },
  settings: { idleMinutes: 15, keepRunningOnDisconnect: false, maxOutputKB: 64 },
  presets: [
    { project, cwd: project, command: presetCmd, cacheKey: presetCacheKey(presetCmd, project), createdAt: now },
    { project, cwd: project, command: noHashCmd, cacheKey: "", matchHash: false, createdAt: now },
  ],
}, null, 2))

const server = spawn(TEST_SERVER, ["--tray"], {
  env: {
    ...process.env,
    OPENCODE_SUDO_HOME: home,
    OPENCODE_SUDO_ALLOW_UNELEVATED: "1",
    OPENCODE_SUDO_TEST_AUTOAPPROVE: "remember",
    OPENCODE_SUDO_TEST_ATTEMPT: "ignore",
  },
  stdio: "ignore",
})

function sleep(ms) { return new Promise((r) => setTimeout(r, ms)) }
function connectRaw(timeout = 800) {
  return new Promise((resolve, reject) => {
    const s = net.connect(PIPE)
    const t = setTimeout(() => { s.destroy(); reject(new Error("connect timeout")) }, timeout)
    s.once("connect", () => { clearTimeout(t); resolve(s) })
    s.once("error", (e) => { clearTimeout(t); reject(e) })
  })
}
async function waitServer() {
  const deadline = Date.now() + 15000
  while (Date.now() < deadline) {
    try { const s = await connectRaw(); s.destroy(); return } catch { await sleep(200) }
  }
  throw new Error("test server did not start")
}

class Mcp {
  constructor(cwd) {
    this.proc = spawn(process.execPath, [CLIENT], {
      cwd,
      env: { ...process.env, OPENCODE_SUDO_HOME: home, OPENCODE_SUDO_SERVER: TEST_SERVER },
      stdio: ["pipe", "pipe", "pipe"],
    })
    this.nextId = 1
    this.pending = new Map()
    this.stderr = ""
    readline.createInterface({ input: this.proc.stdout }).on("line", (line) => {
      let m; try { m = JSON.parse(line) } catch { return }
      if (m.id && this.pending.has(m.id)) { this.pending.get(m.id)(m); this.pending.delete(m.id) }
    })
    this.proc.stderr.on("data", (d) => { this.stderr += d.toString() })
  }
  rpc(method, params) {
    return new Promise((resolve, reject) => {
      const id = this.nextId++
      const t = setTimeout(() => { this.pending.delete(id); reject(new Error("mcp timeout: " + method)) }, 30000)
      this.pending.set(id, (m) => { clearTimeout(t); resolve(m) })
      this.proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n")
    })
  }
  notify(method, params) { this.proc.stdin.write(JSON.stringify({ jsonrpc: "2.0", method, params }) + "\n") }
  async init() {
    const r = await this.rpc("initialize", { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "sudo-it", version: "1" } })
    this.notify("notifications/initialized")
    return r
  }
  async tool(name, args) {
    const r = await this.rpc("tools/call", { name, arguments: args })
    if (r.error) throw new Error("rpc error: " + JSON.stringify(r.error))
    return { text: r.result.content.map((c) => c.text).join("\n"), isError: !!r.result.isError }
  }
  close() { try { this.proc.stdin.end(); this.proc.kill() } catch {} }
}

let passed = 0
const failures = []
function check(name, cond, detail) {
  if (cond) { passed++; console.log("PASS", name) }
  else { failures.push(name); console.log("FAIL", name, detail !== undefined ? ":: " + String(detail).slice(0, 400) : "") }
}
function auditLines() {
  try { return fs.readFileSync(path.join(home, "audit.jsonl"), "utf8").trim().split("\n").filter(Boolean).map((l) => JSON.parse(l)) } catch { return [] }
}
function keys() {
  try { return JSON.parse(fs.readFileSync(path.join(home, "keys.json"), "utf8")).projects } catch { return {} }
}

async function rawSession(key, projectPath, ops) {
  const s = await connectRaw(2000)
  let buf = ""; const waiters = []
  s.on("data", (d) => { buf += d.toString(); let i; while ((i = buf.indexOf("\n")) >= 0) { const line = buf.slice(0, i); buf = buf.slice(i + 1); const w = waiters.shift(); if (w) w(JSON.parse(line)) } })
  const next = () => new Promise((res) => waiters.push(res))
  const send = (o) => s.write(JSON.stringify(o) + "\n")
  send({ op: "hello", project: projectPath, key, clientPid: process.pid, clientImage: "it", clientCwd: projectPath })
  const hello = await next()
  const out = []
  if (hello.ok) for (const o of ops) { send(o); out.push(await next()) }
  s.destroy()
  return { hello, out }
}

let client = null
try {
  await waitServer()
  client = new Mcp(project)
  const init = await client.init()
  check("initialize returns tools capability", init.result && init.result.capabilities && init.result.capabilities.tools, JSON.stringify(init))
  const list = await client.rpc("tools/list", {})
  const names = (list.result.tools || []).map((t) => t.name).sort().join(",")
  check("tools/list exposes sudo_exec, sudo_pair, sudo_status", names === "sudo_exec,sudo_pair,sudo_status", names)

  let r = await client.tool("sudo_exec", { identity: "admin", command: "echo pre-pair" })
  check("exec without key asks user for pairing code", r.isError && r.text.includes("尚未配对") && r.text.includes("ask/question"), r.text)

  r = await client.tool("sudo_pair", { code: "000000" })
  check("wrong pair code rejected", r.isError && r.text.includes("配对码错误"), r.text)
  check("wrong pair code is not saved", !keys()[project], JSON.stringify(keys()))

  r = await client.tool("sudo_pair", { code: "123456" })
  check("correct pair code accepted and saved", !r.isError && r.text.includes("配对成功") && keys()[project] === "123456", r.text + " | " + JSON.stringify(keys()))

  r = await client.tool("sudo_exec", { identity: "admin", command: "echo hello-admin", cwd: project, reason: "integration test" })
  check("admin exec succeeds (auto-approved in test build)", !r.isError && r.text.includes("hello-admin") && r.text.includes("身份=admin") && r.text.includes("退出码=0"), r.text)

  r = await client.tool("sudo_exec", { identity: "admin", command: "echo hello-admin", cwd: project, reason: "integration test" })
  check("same admin command succeeds again", !r.isError && r.text.includes("hello-admin"), r.text)
  const approvals = auditLines().filter((l) => l.action === "approval" && l.command === "echo hello-admin")
  check("first call approved+remembered, second served from admin cache", approvals.length === 2 && approvals[0].decision.startsWith("AllowRemember") && approvals[1].decision === "cache_hit", JSON.stringify(approvals))

  r = await client.tool("sudo_exec", { identity: "admin", command: presetCmd, cwd: project })
  const presetApprovals = auditLines().filter((l) => l.action === "approval" && l.command === presetCmd)
  check("preset command is auto-approved without a prompt", !r.isError && r.text.includes("preset-hit") && presetApprovals.length === 1 && presetApprovals[0].decision === "preset_hit", r.text + " | " + JSON.stringify(presetApprovals))

  // Text-only preset (matchHash=false): same path, script content changes between calls, still auto-approved.
  r = await client.tool("sudo_exec", { identity: "admin", command: noHashCmd, cwd: project })
  check("text-only preset runs v1 without prompt", !r.isError && r.text.includes("debug-v1"), r.text)
  fs.writeFileSync(changeScript, "@echo off\r\necho debug-v2\r\n")
  r = await client.tool("sudo_exec", { identity: "admin", command: noHashCmd, cwd: project })
  const textPresetApprovals = auditLines().filter((l) => l.action === "approval" && l.command === noHashCmd)
  check("text-only preset still matches after file content changes (debug loop)", !r.isError && r.text.includes("debug-v2") && textPresetApprovals.length === 2 && textPresetApprovals.every((l) => l.decision === "preset_hit"), r.text + " | " + JSON.stringify(textPresetApprovals))

  r = await client.tool("sudo_exec", { identity: "admin", command: "echo other", cwd: project })
  check("different admin command asks again", !r.isError && r.text.includes("other"), r.text)
  const approvals2 = auditLines().filter((l) => l.action === "approval" && l.command === "echo other")
  check("different admin command is not a cache hit", approvals2.length === 1 && approvals2[0].decision.startsWith("AllowRemember"), JSON.stringify(approvals2))

  r = await client.tool("sudo_exec", { identity: "system", command: "whoami", cwd: project })
  check("system identity not available in unelevated test server", r.isError && r.text.includes("token_unavailable"), r.text)
  const sysApprovals = auditLines().filter((l) => l.action === "approval" && l.identity === "system")
  check("system request still went through approval (never cached)", sysApprovals.length === 1 && sysApprovals[0].decision !== "cache_hit", JSON.stringify(sysApprovals))

  // Per-token logs: logs/<identity>.log, token + command + output preview capped at 100 chars.
  r = await client.tool("sudo_exec", { identity: "admin", command: "powershell -NoProfile -Command \"Write-Output ('x' * 300)\"", cwd: project })
  check("long output command succeeds", !r.isError && r.text.includes("x".repeat(300)), r.text.slice(0, 200))
  // Server output cap from settings.maxOutputKB (64 KB here), and the client does not re-truncate at 60k chars.
  r = await client.tool("sudo_exec", { identity: "admin", command: "powershell -NoProfile -Command \"Write-Output ('y' * 70000)\"", cwd: project })
  check("server output cap is configurable and client forwards more than 60k chars", !r.isError && r.text.includes("注意：输出超过上限，已截断。") && r.text.length > 65000, "len=" + r.text.length + " head=" + r.text.slice(0, 200))

  const adminLogFile = path.join(home, "logs", "admin.log")
  const sysLogFile = path.join(home, "logs", "system.log")
  let adminLogs = []
  try { adminLogs = fs.readFileSync(adminLogFile, "utf8").trim().split("\n").filter(Boolean).map((l) => JSON.parse(l)) } catch {}
  let sysLogs = []
  try { sysLogs = fs.readFileSync(sysLogFile, "utf8").trim().split("\n").filter(Boolean).map((l) => JSON.parse(l)) } catch {}
  check("admin token log exists under logs/ with token + command + outputPreview", adminLogs.length > 0 && adminLogs[0].token === "admin" && adminLogs.some((l) => l.command === "echo hello-admin" && l.outputPreview.includes("hello-admin")), JSON.stringify(adminLogs.slice(0, 2)))
  const longEntry = adminLogs.find((l) => l.command.includes("Write-Output"))
  check("output preview is capped at 100 characters", longEntry && longEntry.outputPreview.length === 100 && /^x+$/.test(longEntry.outputPreview), longEntry && longEntry.outputPreview.length)
  check("system token log exists with system identity and command", sysLogs.length > 0 && sysLogs[0].token === "system" && sysLogs.some((l) => l.command === "whoami"), JSON.stringify(sysLogs))

  r = await client.tool("sudo_status", {})
  check("status reports running server", !r.isError && r.text.includes("server 管理员：否") && r.text.includes("运行中任务"), r.text)

  // Long-running command + kill via raw pipe op (what the tray "end task" uses).
  const longPromise = client.tool("sudo_exec", { identity: "admin", command: "ping -n 30 127.0.0.1 >nul", cwd: project, timeoutMs: 60000 })
  await sleep(1200)
  const s = await connectRaw(2000)
  let buf = ""; const waiters = []
  s.on("data", (d) => { buf += d.toString(); let i; while ((i = buf.indexOf("\n")) >= 0) { const line = buf.slice(0, i); buf = buf.slice(i + 1); const w = waiters.shift(); if (w) w(JSON.parse(line)) } })
  const next = () => new Promise((res) => waiters.push(res))
  const send = (o) => s.write(JSON.stringify(o) + "\n")
  send({ op: "hello", project, key: "123456", clientPid: process.pid, clientImage: "it", clientCwd: project })
  const hello = await next()
  send({ op: "status" })
  const st = await next()
  const task = (st.tasks || []).find((t) => t.command.includes("ping -n 30"))
  check("running task is visible in task table", !!task, JSON.stringify(st))
  let killed = null
  if (task) { send({ op: "kill", id: task.id }); killed = await next() }
  check("kill op terminates the task", killed && killed.ok === true, JSON.stringify(killed))
  s.destroy()
  const t0 = Date.now()
  const longRes = await longPromise
  check("killed task returns promptly with the killed process exit code", (Date.now() - t0) < 10000 && !longRes.text.includes("超时") && longRes.text.includes("退出码=1"), longRes.text)

  // Disabled project: pair attempt is refused and flagged, key saved for retry after user renews.
  const client2 = new Mcp(disabledProject)
  await client2.init()
  r = await client2.tool("sudo_pair", { code: "654321" })
  check("disabled pairing code is refused with renew instructions", r.isError && r.text.includes("禁用") && r.text.includes("解除禁用并续期"), r.text)
  check("disabled code is still saved for retry", keys()[disabledProject] === "654321", JSON.stringify(keys()))
  client2.close()

  // Lockout after 5 bad attempts.
  const client3 = new Mcp(lockProject)
  await client3.init()
  for (let i = 0; i < 5; i++) r = await client3.tool("sudo_pair", { code: "999999" })
  check("5th bad attempt locks the code", r.isError && r.text.includes("锁定"), r.text)
  r = await client3.tool("sudo_pair", { code: "111111" })
  check("correct code refused while locked", r.isError && r.text.includes("锁定") && !r.text.includes("配对成功"), r.text)
  client3.close()
} catch (e) {
  failures.push("exception: " + e.stack)
  console.log("EXCEPTION", e.stack)
} finally {
  try { if (client) client.close() } catch {}
  try { server.kill() } catch {}
  await sleep(600)
  try { fs.rmSync(base, { recursive: true, force: true }) } catch {}
}
console.log(`\n${passed} passed, ${failures.length} failed`)
if (failures.length) { console.log("Failed:", failures.join(" | ")); process.exit(1) }
