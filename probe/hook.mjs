import {createConnection} from 'node:net'
import {projectHook} from './events.mjs'

// This command is synchronous from Codex's perspective. It emits no model input,
// filesystem paths, CLI diagnostics or hook output, even if parsing fails.
async function main() {
  const key = process.argv[2]
  if (!/^[a-f0-9]{32}$/.test(key ?? '')) return
  let input = ''
  process.stdin.setEncoding('utf8')
  for await (const part of process.stdin) {
    if (input.length + part.length > 65536) return
    input += part
  }
  const event = projectHook(JSON.parse(input))
  if (!event) return
  const socket = createConnection('\\\\.\\pipe\\coroxy-' + key)
  socket.on('error', () => socket.destroy())
  socket.setTimeout(1500, () => socket.destroy())
  socket.once('connect', () => socket.end(JSON.stringify(event) + '\n'))
  socket.resume()
}
main().catch(() => { process.exitCode = 1 })
