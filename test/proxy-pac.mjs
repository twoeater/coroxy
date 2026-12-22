import assert from 'node:assert/strict'
import {readFileSync} from 'node:fs'
import {runInNewContext} from 'node:vm'

const script = readFileSync(process.argv[2], 'ascii')
const lookup = runInNewContext(script + '\nFindProxyForURL', Object.create(null), {timeout: 1000})
const relay = lookup('https://chatgpt.com/', 'chatgpt.com')
assert.match(relay, /^PROXY 127\.0\.0\.1:\d+; DIRECT$/)
for (const url of [
  'https://chatgpt.com/backend-api/f/conversation',
  'https://www.chatgpt.com:443', 'https://chat.openai.com/',
  'https://desktop.chatgpt.com/', 'wss://ws.chatgpt.com/', 'wss://chatgpt.com:443/'
]) assert.equal(lookup(url, new URL(url).hostname.toUpperCase()), relay)
for (const url of [
  'http://chatgpt.com/', 'ws://ws.chatgpt.com/', 'https://chatgpt.com:8443/',
  'https://chatgpt.com.example/', 'https://notchatgpt.com/', 'https://example.com/',
  'https://auth.openai.com/', 'https://cdn.oaistatic.com/', 'https://ab.chatgpt.com/',
  'https://files.oaiusercontent.com/', 'http://127.0.0.1/', 'https://localhost/'
]) assert.equal(lookup(url, new URL(url).hostname), 'DIRECT')
console.log('PASS desktop proxy selection for HTTPS, WSS, login, assets, helpers and unrelated destinations')
