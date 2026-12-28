import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'

const dir = mkdtempSync(join(tmpdir(), 'relay-dispatch-'))
const env = { ...process.env }
for (const key of Object.keys(env)) if (/^RELAY_/i.test(key)) delete env[key]
function run(file, args, extra = {}) {
  return execFileSync(file, args, { cwd: dir, env: { ...env, ...extra }, windowsHide: true,
    encoding: 'utf8', stdio: 'pipe', timeout: 20000 })
}
const ps = (file, ...args) => run('pwsh.exe', ['-NoProfile', '-File', join(dir,file), ...args])
const relay = (extra, ...args) => run(join(dir,'Relay.exe'), args, extra)
const dispatch = (...args) => JSON.parse(ps('agent/codex/CodexDispatch.ps1',
  '-Agents','codex-one,codex-two,codex-guest','-IncludeProjectMail',...args)).notify
function session(id) {
  const token = JSON.parse(relay({}, 'register', '--as', id, '--session', 'test-' + id)).Token
  return (cmd, ...args) => JSON.parse(relay({ RELAY_TOKEN: token },cmd,'--as',id,...args))
}
let host
try {
  mkdirSync(join(dir,'agent/codex'), {recursive:true})
  for (const name of ['Initialize.ps1','Relay.exe','RelayHost.exe','agent/codex/CodexDispatch.ps1'])
    copyFileSync(new URL('../build/'+name,import.meta.url),join(dir,name))
  ps('Initialize.ps1')
  const settings = join(dir,'settings.json')
  const config = JSON.parse(readFileSync(settings,'utf8'))
  config.Restricted = ['codex-guest']
  writeFileSync(settings, JSON.stringify(config))
  host = spawn(join(dir,'RelayHost.exe'),[], {cwd:dir, env, windowsHide:true, stdio:'ignore'})
  const log = join(dir,'state/relay.log')
  for (let i=0; i<150 && host.exitCode===null; ++i) {
    if (existsSync(log) && readFileSync(log,'utf8').includes('Ready ')) break
    await delay(100)
  }
  assert.ok(existsSync(log) && readFileSync(log,'utf8').includes('Ready '), 'Test host did not start')
  assert.equal(JSON.parse(relay({},'ping')).pid,host.pid)
  // Even if local settings change, the running host's restricted roster still applies.
  writeFileSync(settings, JSON.stringify({...config,Restricted:[]}))
  const from = session('claude-test'), to = session('codex-one')
  const send = () => from('send','--to','codex-one','--subject','sample','--body','private sample')
  const file = name => writeFileSync(join(config.ProjectMail,'codex-two',name+'.md'),'private sample')
  mkdirSync(join(config.ProjectMail,'codex-two'),{recursive:true})
  file('before')
  assert.deepEqual(dispatch(),[])
  const first = send()
  const notices = dispatch()
  assert.deepEqual(notices,[{agent:'codex-one',signals:1,through:1}])
  assert.deepEqual(dispatch(),notices)
  const second = send()
  file('after')
  file('relay-export')
  file('from-codex-guest')
  assert.deepEqual(dispatch('-Delivered','codex-one','-Through','1'),[
    {agent:'codex-one',signals:1,through:2},{agent:'codex-two',signals:1,through:3}])
  assert.equal(to('inbox').mail.find(m=>m.Id===first.Id).ReadAt,null)
  to('read','--id',second.Id)
  assert.deepEqual(dispatch(),[{agent:'codex-two',signals:1,through:3}])
  assert.deepEqual(dispatch('-Delivered','codex-two','-Through','3'),[])
  assert.throws(()=>dispatch('-Delivered','codex-guest','-Through','1'),/Restricted recipient/)
  const state = readFileSync(join(dir,'state/codex-mail-cursor.json'),'utf8')
  assert.doesNotMatch(state,/private sample|after\.md|before\.md/)
  console.log('Dispatch passed on isolated host including restart, read, delivery race and project mail')
} finally {
  if (host && host.exitCode===null) {
    try {
      relay({RELAY_COORDINATOR:readFileSync(join(dir,'state/coordinator.key'),'utf8').trim()},'stop')
      for(let i=0; i<30 && host.exitCode===null; i++) await delay(100)
    } finally {
      if(host.exitCode===null) host.kill()
    }
  }
  rmSync(dir,{recursive:true,force:true,maxRetries:6})
}
