#!/usr/bin/env node
// OpenCode sudo MCP client (one stdio MCP server process per MCP connection).
// It never elevates itself. Privileged execution belongs to sudo-server.exe, which
// is started once via UAC ("runas") and stays in the system tray.
import fs from "node:fs"
import os from "node:os"
import path from "node:path"
import net from "node:net"
import crypto from "node:crypto"
import { execFile } from "node:child_process"
import { fileURLToPath } from "node:url"

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const SERVER_EXE = process.env.OPENCODE_SUDO_SERVER || path.resolve(__dirname, "..", "assets", "dist", "sudo-server.exe")
const CONFIG_DIR = process.env.OPENCODE_SUDO_HOME || path.join(os.homedir(), ".config", "opencode", "sudo")
const KEYS_FILE = path.join(CONFIG_DIR, "keys.json")
const PROJECT = process.cwd()
const CLIENT_VERSION = "0.1.0"

function logErr(...args) {
  try { process.stderr.write("[opencode-sudo-client] " + args.map(String).join(" ") + "\n") } catch {}
}

function normalizeProject(p) {
  let full = path.win32.resolve(p)
  if (full.length > 3) full = full.replace(/[\\/]+$/, "")
  return full
}

function projectId(p) {
  return normalizeProject(p).toLowerCase()
}

function pipeName() {
  const user = (os.userInfo().username || process.env.USERNAME || "").toLowerCase()
  // Same namespacing as the server: default keeps hash(user); OPENCODE_SUDO_HOME (tests / alternate
  // config) additionally salts by the config directory so it cannot reach a running production server.
  const alt = process.env.OPENCODE_SUDO_HOME
  const input = alt ? `${user}|${normalizeProject(alt).toLowerCase()}` : user
  const h = crypto.createHash("sha256").update(input, "utf8").digest("hex").slice(0, 12)
  return `opencode-sudo-v1-${h}`
}

const PIPE_PATH = `\\\\.\\pipe\\${pipeName()}`

// ------------------------------ keys.json ------------------------------

function readKeyFile() {
  try {
    const raw = fs.readFileSync(KEYS_FILE, "utf8")
    const data = JSON.parse(raw)
    if (data && typeof data === "object" && data.projects && typeof data.projects === "object") return data
  } catch {}
  return { projects: {} }
}

function lookupKey(project) {
  const data = readKeyFile()
  const id = projectId(project)
  for (const [p, k] of Object.entries(data.projects)) {
    if (projectId(p) === id && typeof k === "string" && /^\d{6}$/.test(k)) return k
  }
  return null
}

function saveKey(project, key) {
  const data = readKeyFile()
  const id = projectId(project)
  for (const p of Object.keys(data.projects)) {
    if (projectId(p) === id) delete data.projects[p]
  }
  data.projects[normalizeProject(project)] = key
  try {
    fs.mkdirSync(CONFIG_DIR, { recursive: true })
    const tmp = KEYS_FILE + ".tmp"
    fs.writeFileSync(tmp, JSON.stringify(data, null, 2), "utf8")
    fs.renameSync(tmp, KEYS_FILE)
  } catch (e) {
    logErr("failed to save keys.json:", e.message)
  }
}

// ------------------------------ pipe RPC ------------------------------

function connectPipe(timeoutMs) {
  return new Promise((resolve, reject) => {
    const sock = net.connect(PIPE_PATH)
    let done = false
    const timer = setTimeout(() => {
      if (done) return
      done = true
      sock.destroy()
      reject(new Error("pipe connect timeout"))
    }, timeoutMs)
    sock.once("connect", () => {
      if (done) return
      done = true
      clearTimeout(timer)
      resolve(sock)
    })
    sock.once("error", (err) => {
      if (done) return
      done = true
      clearTimeout(timer)
      reject(err)
    })
  })
}

function channelFromSocket(sock) {
  let buf = ""
  const waiters = []
  let closed = false
  const failAll = () => {
    closed = true
    while (waiters.length) waiters.shift()(null)
  }
  sock.on("data", (d) => {
    buf += d.toString("utf8")
    let i
    while ((i = buf.indexOf("\n")) >= 0) {
      const line = buf.slice(0, i)
      buf = buf.slice(i + 1)
      if (!line.trim()) continue
      let msg = null
      try { msg = JSON.parse(line) } catch { continue }
      const w = waiters.shift()
      if (w) w(msg)
    }
  })
  sock.on("close", failAll)
  sock.on("error", failAll)
  return {
    send(obj) {
      try { sock.write(JSON.stringify(obj) + "\n"); return true } catch { return false }
    },
    next() {
      if (closed) return Promise.resolve(null)
      return new Promise((resolve) => waiters.push(resolve))
    },
    close() { try { sock.destroy() } catch {} },
  }
}

function startServerViaUac() {
  if (process.platform !== "win32") return Promise.resolve({ ok: false, message: "仅支持 Windows" })
  const ps = `$ErrorActionPreference='Stop'; Start-Process -FilePath '${SERVER_EXE.replace(/'/g, "''")}' -ArgumentList '--tray' -Verb RunAs`
  return new Promise((resolve) => {
    execFile(
      "powershell.exe",
      ["-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden", "-Command", ps],
      { windowsHide: true, timeout: 300000 },
      (err, stdout, stderr) => {
        if (err) {
          const msg = String((stderr || err.message || "")).trim()
          resolve({ ok: false, message: "启动 sudo-server 失败或 UAC 被取消：" + msg })
        } else {
          resolve({ ok: true })
        }
      },
    )
  })
}

async function connectOrStart() {
  try {
    return await connectPipe(1200)
  } catch (err) {
    if (!fs.existsSync(SERVER_EXE)) {
      throw new Error(`找不到 sudo-server.exe：${SERVER_EXE}（可设置 OPENCODE_SUDO_SERVER）`)
    }
    const started = await startServerViaUac()
    if (!started.ok) throw new Error(started.message)
    const deadline = Date.now() + 20000
    let lastErr = null
    while (Date.now() < deadline) {
      try {
        return await connectPipe(800)
      } catch (e) {
        lastErr = e
        await new Promise((r) => setTimeout(r, 300))
      }
    }
    throw new Error("sudo-server 已启动但无法连接管道：" + (lastErr ? lastErr.message : "unknown"))
  }
}

// Sends hello (if auth given), then an optional follow-up op on the same connection.
async function rpcWithAuth(op, fields, opts = {}) {
  const auth = opts.auth || null
  let sock
  try {
    sock = await connectOrStart()
  } catch (e) {
    return { ok: false, error: "server_unavailable", message: e.message, __transport: true }
  }
  const ch = channelFromSocket(sock)
  try {
    if (auth) {
      ch.send(auth)
      const hello = await ch.next()
      if (!hello) return { ok: false, error: "server_closed", message: "sudo-server 关闭了连接" }
      if (!hello.ok) return hello
    }
    if (!op) return { ok: true }
    const req = { op, ...fields }
    ch.send(req)
    const resp = await ch.next()
    if (!resp) return { ok: false, error: "server_closed", message: "sudo-server 在执行过程中关闭了连接" }
    return resp
  } finally {
    ch.close()
  }
}

function helloMessage(project, key) {
  return {
    op: "hello",
    project: normalizeProject(project),
    key,
    clientPid: process.pid,
    clientImage: "node.exe",
    clientCwd: process.cwd(),
  }
}

// ------------------------------ formatting ------------------------------

function textResult(text, isError = false) {
  return { content: [{ type: "text", text }], isError }
}

const ASK_HINT = "请用 OpenCode 的 ask/question 工具向用户询问（不要猜测）。"

function authFailureText(resp, project) {
  switch (resp.error) {
    case "unconfigured":
      return `项目 ${normalizeProject(project)} 还没有在 sudo-server 中设置配对码。\n${ASK_HINT}请让用户右键系统托盘的 sudo-server 图标 →「设置项目配对码...」，填写该项目目录并设定一个 6 位数字；拿到后调用 sudo_pair(code)。`
    case "bad_key":
      return `配对码错误：${resp.message || ""}\n可以请用户再次确认托盘/设置中的 6 位配对码后调用 sudo_pair(code)。`
    case "locked":
      return `配对码已被锁定：${resp.message || ""}\n请用户在 sudo-server 托盘的状态窗口点击「解除失败锁定」。`
    case "disabled":
      return `${resp.message || "配对码已禁用。"}\n请用户查看 sudo-server 托盘弹出的「配对码尝试连接」窗口，选择「解除禁用并续期」或「销毁配对码」。在此之前不会自动放行。`
    case "server_unavailable":
      return `无法启动或连接 sudo-server：${resp.message || ""}\n首次调用需要用户在弹出的 UAC 对话框中点击「是」。`
    default:
      return `sudo-server 返回错误（${resp.error || "unknown"}）：${resp.message || ""}`
  }
}

function formatExec(r) {
  const lines = []
  if (!r.ok) {
    lines.push(`执行失败：${r.error || "error"}${r.message ? " - " + r.message : ""}`)
  }
  const meta = []
  if (r.identity) meta.push(`身份=${r.identity}`)
  if (typeof r.exitCode === "number" && (r.ok || r.timedOut)) meta.push(`退出码=${r.exitCode}`)
  if (typeof r.durationMs === "number") meta.push(`耗时=${r.durationMs}ms`)
  if (r.taskId) meta.push(`任务=${r.taskId}`)
  if (r.pid) meta.push(`PID=${r.pid}`)
  if (meta.length) lines.push(meta.join(" "))
  if (r.truncated) lines.push("注意：输出超过上限，已截断。")
  // No client-side truncation: the server's configurable per-stream capture limit
  // (settings.maxOutputKB, default 256 KB; "输出上限..." in the tray) is authoritative and reports truncation.
  if (r.stdout) {
    lines.push("--- stdout ---")
    lines.push(r.stdout)
  }
  if (r.stderr) {
    lines.push("--- stderr ---")
    lines.push(r.stderr)
  }
  if (!r.stdout && !r.stderr) lines.push("（无输出）")
  return textResult(lines.join("\n"), !r.ok)
}

function formatStatus(r, project, hasKey) {
  if (!r.ok) return textResult("查询状态失败：" + (r.message || r.error || "unknown"), true)
  const lines = []
  lines.push(`项目：${normalizeProject(project)}`)
  lines.push(`已保存配对码：${hasKey ? "是（是否启用/禁用请查看 sudo-server 托盘）" : "否"}`)
  lines.push(`server 管理员：${r.elevated ? "是" : "否"}`)
  const tasks = Array.isArray(r.tasks) ? r.tasks : []
  lines.push(`运行中任务（本项目）：${tasks.length}`)
  for (const t of tasks) lines.push(`  ${t.id}  ${t.identity}  PID=${t.pid}  ${t.command}`)
  return textResult(lines.join("\n"))
}

// ------------------------------ tools ------------------------------

const TOOLS = [
  {
    name: "sudo_exec",
    description:
      "以提升后的 Windows 身份执行一条命令（通过 cmd.exe /d /s /c）。" +
      "identity=admin 使用管理员令牌：同一配对码、同一解锁会话内，之前选择「允许并记住」的完全相同命令会直接执行，否则在 sudo-server 托盘弹窗请用户批准。" +
      "identity=system 或 trustedinstaller 使用对应系统令牌，每次都必须由用户在托盘单独批准，不能缓存。" +
      "identity=trustedinstaller 是实验性身份：先尝试复制 TrustedInstaller 令牌；若系统拒绝 OpenProcessToken（err=5），server 会自动改用父进程继承回退（以 TrustedInstaller 服务进程为父进程创建子进程）。两者都失败时返回 token_unavailable，此时改用 system 或 admin，不要反复重试。" +
      "能普通 shell 完成的事不要用本工具；仅当命令确实需要管理员/SYSTEM/TrustedInstaller 权限时使用。" +
      "首次使用某个项目需要用户先在 sudo-server 托盘设置 6 位配对码，再用 ask/question 工具问用户并通过 sudo_pair 提交。" +
      "如果返回提示配对码被禁用或仍缺配对码，请按提示询问用户，不要循环重试。",
    inputSchema: {
      type: "object",
      properties: {
        identity: { type: "string", enum: ["admin", "system", "trustedinstaller"], description: "执行身份。system/trustedinstaller 每次都会弹窗请求用户批准。trustedinstaller 为实验性：令牌复制失败时会自动尝试父进程继承回退，仍失败则改用 system 或 admin。" },
        command: { type: "string", description: "要执行的完整命令行，由 cmd.exe /d /s /c 执行，例如 whoami /groups 或 powershell -NoProfile -Command \"...\"。" },
        cwd: { type: "string", description: "工作目录，默认当前项目目录。" },
        timeoutMs: { type: "number", description: "超时毫秒，默认 120000，最大 600000；超时会结束整个进程树。" },
        reason: { type: "string", description: "简要说明为什么需要该权限，会显示在审批窗口中。" },
      },
      required: ["identity", "command"],
      additionalProperties: false,
    },
  },
  {
    name: "sudo_pair",
    description:
      "提交用户提供的 6 位项目配对码并保存到用户配置文件 ~/.config/opencode/sudo/keys.json。" +
      "只在 sudo_exec 返回缺少配对码、或用户给出/更改配对码后调用；配对码必须来自用户，绝不能自己编造或猜测。",
    inputSchema: {
      type: "object",
      properties: {
        code: { type: "string", description: "用户在 sudo-server 托盘为该项目的 6 位数字配对码。" },
      },
      required: ["code"],
      additionalProperties: false,
    },
  },
  {
    name: "sudo_status",
    description: "查看当前项目与 sudo-server 的配对状态、server 是否具备管理员权限，以及本项目仍在运行的任务。不会提升权限。",
    inputSchema: { type: "object", properties: {}, additionalProperties: false },
  },
]

async function callTool(name, args) {
  if (process.platform !== "win32") return textResult("该插件仅支持 Windows。", true)
  args = args && typeof args === "object" ? args : {}

  if (name === "sudo_pair") {
    const code = String(args.code ?? "").trim()
    const project = PROJECT
    if (!/^\d{6}$/.test(code)) return textResult("配对码必须是 6 位数字。", true)
    const resp = await rpcWithAuth(null, null, { auth: helloMessage(project, code) })
    if (resp.ok) {
      saveKey(project, code)
      return textResult(`配对成功：项目 ${normalizeProject(project)} 已保存配对码（${CONFIG_DIR}\\keys.json），现在可以调用 sudo_exec。`)
    }
    if (resp.error === "disabled") saveKey(project, code)
    return textResult(authFailureText(resp, project), true)
  }

  if (name === "sudo_status") {
    const project = PROJECT
    const key = lookupKey(project)
    // Status should not start the server nor trigger disabled-attempt popups. Try existing server with saved key only.
    let sock
    try { sock = await connectPipe(1000) } catch {
      return textResult(`sudo-server 未运行（首次调用 sudo_exec 时会通过 UAC 启动）。\n项目：${normalizeProject(project)}\n已保存配对码：${key ? "是" : "否"}`)
    }
    const ch = channelFromSocket(sock)
    try {
      ch.send({ op: "status", project: normalizeProject(project) })
      const r = await ch.next()
      if (!r) return textResult("sudo-server 关闭了连接。", true)
      return formatStatus(r, project, key)
    } finally { ch.close() }
  }

  if (name === "sudo_exec") {
    const project = PROJECT
    const identity = String(args.identity ?? "")
    const command = String(args.command ?? "")
    if (!["admin", "system", "trustedinstaller"].includes(identity)) return textResult("identity 只能是 admin / system / trustedinstaller。", true)
    if (!command.trim()) return textResult("command 不能为空。", true)
    const key = lookupKey(project)
    if (!key) {
      // Start the server (UAC) first so the user has a tray icon to set the project's pairing code.
      const up = await rpcWithAuth(null, null, {})
      if (!up.ok) {
        return textResult(
          authFailureText(up, project) +
            `\n如果用户刚刚取消了 UAC，请让用户重新发起特权操作；启动后右键托盘 sudo-server 图标 →「设置项目配对码...」为项目 ${normalizeProject(project)} 设置 6 位配对码。`,
          true,
        )
      }
      return textResult(
        `尚未配对项目 ${normalizeProject(project)}，sudo-server 已启动（见系统托盘）。\n${ASK_HINT}请让用户右键托盘图标 sudo-server →「设置项目配对码...」，填写项目目录 ${normalizeProject(project)} 并设定 6 位数字，然后告诉你配对码。拿到后调用 sudo_pair(code)，成功后再重试 sudo_exec。`,
        true,
      )
    }
    const cwd = args.cwd ? path.win32.resolve(String(args.cwd)) : project
    const timeoutMs = Number.isFinite(Number(args.timeoutMs)) ? Math.floor(Number(args.timeoutMs)) : undefined
    const fields = {
      identity,
      command,
      cwd: normalizeProject(cwd),
      timeoutMs,
      reason: args.reason ? String(args.reason) : "",
    }
    const resp = await rpcWithAuth("exec", fields, { auth: helloMessage(project, key) })
    if (!resp.ok && ["unconfigured", "bad_key", "locked", "disabled", "server_unavailable"].includes(resp.error)) {
      return textResult(authFailureText(resp, project), true)
    }
    return formatExec(resp)
  }

  return textResult("未知工具：" + name, true)
}

// ------------------------------ MCP stdio loop ------------------------------

let initialized = false

function send(msg) {
  process.stdout.write(JSON.stringify(msg) + "\n")
}

async function handleMessage(msg) {
  if (!msg || typeof msg !== "object") return
  const { id, method, params } = msg
  const isNotification = id === undefined || id === null

  if (method === "initialize") {
    initialized = true
    const requested = params && typeof params.protocolVersion === "string" ? params.protocolVersion : "2025-06-18"
    send({
      jsonrpc: "2.0",
      id,
      result: {
        protocolVersion: requested,
        capabilities: { tools: {} },
        serverInfo: { name: "opencode-sudo", version: CLIENT_VERSION },
        instructions:
          "Privileged Windows command execution. Only use when normal shell cannot do the job. " +
          "When a tool tells you a pairing code is needed or disabled, ask the user via the ask/question tool; never guess codes. " +
          "system/trustedinstaller calls always require the user to approve in the sudo-server tray window. " +
          "trustedinstaller is experimental and may fail with token_unavailable (OpenProcessToken err=5) on some systems; fall back to system or admin instead of retrying.",
      },
    })
    return
  }
  if (isNotification) return // notifications/initialized, notifications/cancelled, ...

  if (method === "ping") { send({ jsonrpc: "2.0", id, result: {} }); return }

  if (method === "tools/list") {
    send({
      jsonrpc: "2.0", id,
      result: { tools: TOOLS.map((t) => ({ name: t.name, description: t.description, inputSchema: t.inputSchema })) },
    })
    return
  }

  if (method === "tools/call") {
    const name = params && params.name
    const args = params && params.arguments
    try {
      const result = await callTool(name, args)
      send({ jsonrpc: "2.0", id, result })
    } catch (e) {
      logErr("tool error:", e && e.stack || e)
      send({ jsonrpc: "2.0", id, result: textResult("内部错误：" + (e && e.message ? e.message : String(e)), true) })
    }
    return
  }

  send({ jsonrpc: "2.0", id, error: { code: -32601, message: "Method not found: " + method } })
}

let inBuf = ""
process.stdin.setEncoding("utf8")
process.stdin.on("data", (chunk) => {
  inBuf += chunk
  let i
  while ((i = inBuf.indexOf("\n")) >= 0) {
    const line = inBuf.slice(0, i).trim()
    inBuf = inBuf.slice(i + 1)
    if (!line) continue
    let msg
    try { msg = JSON.parse(line) } catch { continue }
    handleMessage(msg).catch((e) => logErr("handler error:", e && e.stack || e))
  }
})
process.stdin.on("end", () => process.exit(0))
process.on("SIGINT", () => process.exit(0))
process.on("SIGTERM", () => process.exit(0))
logErr(`started; pid=${process.pid} project=${normalizeProject(PROJECT)} pipe=${PIPE_PATH}`)
