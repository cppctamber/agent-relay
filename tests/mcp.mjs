import { spawn, execFileSync } from 'node:child_process'
import { createInterface } from 'node:readline'
import { mkdtempSync, mkdirSync, copyFileSync, readFileSync, writeFileSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { setTimeout as delay } from 'node:timers/promises'
import assert from 'node:assert/strict'

const dir=mkdtempSync(join(tmpdir(),'agent-relay-smoke-'))
const exe=join(dir,'Relay.exe')
const env={...process.env}
delete env.RELAY_AGENT
delete env.RELAY_OPERATOR
delete env.RELAY_COORDINATOR
delete env.RELAY_TOKEN
const runWith=(extra,...args)=>execFileSync(exe,args,{cwd:dir,env:{...env,...extra},encoding:'utf8',windowsHide:true,stdio:'pipe',timeout:20000})
const run=(...args)=>runWith({},...args)
const stopKey=()=>({RELAY_COORDINATOR:readFileSync(join(dir,'state','coordinator.key'),'utf8').trim()})
// PowerShell 7 when installed, otherwise Windows PowerShell.
const shell=(()=>{try{execFileSync('pwsh.exe',['-NoProfile','-Command','exit'],{windowsHide:true,stdio:'ignore'});return 'pwsh.exe'}catch{return 'powershell.exe'}})()
const clients=[]
let started=false
const client=(...args)=>clientWith({},...args)
async function clientWith(extra,...args){
  const proc=spawn(exe,['mcp',...args],{cwd:dir,env:{...env,...extra},windowsHide:true,stdio:['pipe','pipe','inherit']})
  const exit=new Promise(resolve=>proc.once('exit',resolve))
  clients.push({proc,exit})
  const lines=createInterface({input:proc.stdout})[Symbol.asyncIterator]()
  let seq=0
  async function rpc(method,params={}){
    const id=++seq
    proc.stdin.write(JSON.stringify({jsonrpc:'2.0',id,method,params})+'\n')
    const next=await lines.next()
    assert(!next.done,'MCP closed unexpectedly')
    const response=JSON.parse(next.value)
    assert.equal(response.id,id)
    assert.equal(response.jsonrpc,'2.0')
    return response
  }
  assert.equal((await rpc('tools/list')).error.code,-32002)
  const init=await rpc('initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'test',version:'1'}})
  assert.equal(init.result.protocolVersion,'2025-11-25')
  proc.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
  const list=(await rpc('tools/list')).result.tools.map(t=>t.name)
  const call=(name,args={})=>rpc('tools/call',{name:'relay_'+name,arguments:args})
  const data=async(...params)=>{
    const out=await call(...params)
    assert(!out.error&&!out.result.isError,JSON.stringify(out))
    const text=out.result.content[0].text
    assert(!text.includes('fixture-session'))
    assert(!text.includes('"Token"'))
    return JSON.parse(text)
  }
  return {list,call,data}
}
try{
  for(const file of ['Relay.exe','RelayHost.exe','Initialize.ps1'])
    copyFileSync(new URL('../build/'+file,import.meta.url),join(dir,file))
  execFileSync(shell,['-NoProfile','-ExecutionPolicy','Bypass','-File',join(dir,'Initialize.ps1')],{cwd:dir,windowsHide:true})
  const config=JSON.parse(readFileSync(join(dir,'settings.json'),'utf8'))
  assert.deepEqual(config.GpuProviders,[])
  assert.equal(config.RefreshMinutes,0)
  config.Restricted=['claude-guest']
  config.Roles={review:['claude-beta']}
  writeFileSync(join(dir,'settings.json'),JSON.stringify(config))
  const reader=await client()
  assert.equal(reader.list.length,11)
  assert.equal((await reader.call('set',{now:'unexpected'})).error.code,-32602)
  assert.equal((await reader.call('stop')).error.code,-32602)
  started=true
  assert.deepEqual((await reader.data('status')).agents,[])
  for(const name of ['goals','recovery','usage','usage_agents','skills','locks','events'])await reader.data(name)
  const a=await client('--as','codex-alpha','--session','fixture-session','--allow','work,queue,mail')
  const b=await client('--as','claude-beta','--session','other','--allow','work,mail')
  assert(!b.list.includes('relay_request'))
  assert((await a.call('set',{as:'claude-beta',now:'invalid'})).result.isError)
  assert((await a.call('set',{now:3})).result.isError)
  await a.data('register')
  await a.data('set',{now:'Review π',touch:'app',next:'Write tests'})
  await b.data('set',{now:'Styles',touch:'app/ui'})
  assert.equal((await reader.data('status')).conflicts.length,1)
  const guest=await client('--as','claude-guest','--session','another','--allow','work')
  await guest.data('heartbeat')
  assert((await guest.call('set',{now:'denied'})).result.isError)
  assert((await a.call('send',{to:'claude-guest',subject:'test',body:'test','request-id':'denied'})).result.isError)
  assert((await a.call('request',{resource:'gpu',seconds:'10',purpose:'test','request-id':'denied-gpu'})).result.isError)
  const t=await a.data('request',{resource:'test',seconds:'45',purpose:'fixture','request-id':'q1'})
  assert.equal(t.Phase,'granted')
  const intruder=await client('--as','codex-alpha','--session','intruder','--allow','work,queue')
  assert((await intruder.call('heartbeat')).result.isError)
  assert((await intruder.call('release',{ticket:t.Id})).result.isError)
  assert.throws(()=>run('mcp','--as','codex-alpha','--session','fixture-session','--allow','work','--token','x'),/Unknown MCP option/)
  const issued=JSON.parse(run('register','--as','claude-cli','--session','cli-1')).Token
  assert(/^[A-Za-z0-9_-]{43}$/.test(issued))
  assert.throws(()=>run('heartbeat','--as','claude-cli','--session','cli-1'),/token/)
  assert.throws(()=>run('heartbeat','--as','claude-cli','--session','cli-1','--token',issued+'x'),/Token does not match/)
  runWith({RELAY_TOKEN:issued},'heartbeat','--as','claude-cli','--session','cli-1')
  runWith({RELAY_TOKEN:issued},'heartbeat','--as','claude-cli')
  assert.throws(()=>runWith({RELAY_TOKEN:issued},'heartbeat','--as','claude-cli','--session','cli-2'),/--session differs/)
  const again=JSON.parse(run('register','--as','claude-cli','--session','cli-1')).Token
  assert.notEqual(again,issued)
  assert.throws(()=>runWith({RELAY_TOKEN:issued},'heartbeat','--as','claude-cli'),/Token does not match/)
  assert.throws(()=>run('register','--as','claude-cli','--session','cli-2'),/held by a live session/)
  run('leave','--as','claude-cli','--token',again)
  assert.throws(()=>run('stop'),/Coordinator key required/)
  assert.throws(()=>runWith(stopKey(),'stop'),/outstanding tickets/)
  await a.data('renew',{ticket:t.Id})
  await a.data('release',{ticket:t.Id})
  const letter={to:'claude-beta',body:'line one\nline two',subject:'test','request-id':'m1'}
  const m=await a.data('send',letter)
  assert.equal((await a.data('send',letter)).Id,m.Id)
  assert.equal((await b.data('inbox')).mail.length,1)
  const fan=await a.data('send',{to:'role:review',subject:'role test',body:'by role','request-id':'role1'})
  assert.equal(fan.Messages.length,1)
  assert.equal((await b.data('inbox')).mail[0].Target,'role:review')
  assert((await a.call('send',{to:'role:missing',subject:'x',body:'y','request-id':'role2'})).result.isError)
  const v1=await a.data('send',{to:'claude-beta',subject:'v',body:'first','request-id':'v1'})
  await a.data('send',{to:'claude-beta',subject:'v',body:'second','request-id':'v2',supersedes:v1.Id,expires:'2'})
  assert(!(await b.data('inbox')).mail.some(x=>x.Id===v1.Id))
  assert.equal((await b.data('inbox',{all:'true'})).mail.find(x=>x.Id===v1.Id).State,'superseded')
  assert.equal((await b.data('inbox',{unread:'true'})).mail[0].Body,'second')
  assert((await a.call('send',{to:'all',subject:'x',body:'y','request-id':'all1'})).result.isError)
  assert.equal((await reader.data('roles')).find(r=>r.role==='review').holders[0].name,'claude-beta')
  await b.data('set',{now:'-',state:'free','context-loaded':'tests'})
  assert.equal((await reader.data('free'))[0].loaded,'tests')
  assert.deepEqual((await reader.data('usage',{agent:'codex-alpha'})).samples,[])
  assert(Array.isArray(await reader.data('candidates')))
  await b.data('read',{id:m.Id})
  await b.data('reply',{id:m.Id,body:'ack','request-id':'reply1'})
  assert((await a.data('inbox')).mail.some(x=>x.Thread===m.Thread))
  mkdirSync(config.ProjectMail,{recursive:true})
  writeFileSync(join(config.ProjectMail,'COORDINATOR.md'),'Coordinator: Claude Delta')
  const delta=await clientWith(stopKey(),'--as','claude-delta','--session','delta-1','--allow','work,mail')
  await delta.data('send',{to:'claude-beta',subject:'keyed',body:'from the coordinator','request-id':'k1'})
  assert.equal((await b.data('inbox')).mail[0].Authority,'coordinator')
  assert.equal((await b.data('inbox')).mail.find(x=>x.Body==='second').Authority,null)
  await a.data('heartbeat')
  await a.data('done',{checkpoint:'ok'})
  await a.data('leave')
  assert((await reader.data('events',{after:'0'})).cursor>0)
  assert.equal((await reader.data('locks')).tickets.length,0)
  assert.equal((await reader.data('status')).agents.length,4)
  console.log('MCP stdio, pipe, role limits, registration, conflicts, private test mail and queue passed')
}finally{
  for(const {proc,exit} of clients){proc.stdin.end();await exit}
  if(started)runWith(stopKey(),'stop')
  await delay(300)
  rmSync(dir,{recursive:true,force:true,maxRetries:6})
}
