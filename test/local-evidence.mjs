import {existsSync, readFileSync} from 'node:fs'
import {test} from 'node:test'

const local = path => new URL('../' + path, import.meta.url)

// Only replay tests require the locally captured data. Invalid files still fail.
export function localEvidence(report, ...names) {
  const files = names.map(name => local('evidence/' + name + '.json'))
  const ready = files.every(file => existsSync(file))
  const replay = (name, fn) => test(name, {skip: !ready && 'requires local evidence'}, fn)
  const compare = (name, fn) => test(name, {
    skip: !(ready && existsSync(local(report))) && 'requires local evidence and report'
  }, fn)
  const read = name => ready ? readFileSync(local('evidence/' + name + '.json'), 'utf8') : undefined
  const json = name => ready ? JSON.parse(read(name)) : undefined
  return {replay, compare, read, json}
}
