// Local read-only telemetry. No raw records, session identifiers or paths in the report.
import fs from 'node:fs'
import path from 'node:path'
import {homedir} from 'node:os'
import {fileURLToPath} from 'node:url'
import assert from 'node:assert/strict'

const dir=path.dirname(fileURLToPath(import.meta.url))
const since=[15,60,180], now=Date.now(), start=now-180*60000
const testing=process.argv.includes('--test')
const settings=testing?{ClaudeTitles:['Example']}:JSON.parse(fs.readFileSync(path.join(dir,'settings.json'),'utf8'))
const restricted=new Set((settings.Restricted??[]).map(id=>id.toLowerCase()))
const codex=Object.create(null)
for(const [name,id] of Object.entries(settings.CodexSessions??{})){
  if(!/^[A-Za-z][A-Za-z0-9-]{0,38}$/.test(name)||!/^[a-f0-9-]{36}$/i.test(id))throw Error('Check CodexSessions')
  if(!restricted.has('codex-'+name.toLowerCase()))codex[name]=id
}
const allowed=new Set((settings.ClaudeTitles??[]).filter(n=>/^[a-z][a-z0-9-]{0,38}$/i.test(n)&&!restricted.has('claude-'+n.toLowerCase())))
const count=x=>Number.isSafeInteger(x)&&x>=0
const validTime=t=>Number.isFinite(t)&&t<=now
const stats=()=>({total:0,cached:0,output:0,events:0})
function accumulate(bins,t,total,cached,output) {
  if(![total,cached,output].every(count)||cached+output>total)return false
  since.forEach((m,i)=>{if(t>=now-m*60000){const b=bins[i];b.total+=total;b.cached+=cached;b.output+=output;b.events++}})
  return true
}
// Reverse complete lines only. Skip the file's unfinished tail and large non-meter records.
// Keep a single-line carry across block boundaries. Never parse conversation content for display.
function* lines(filename){
  const fd=fs.openSync(filename,'r'),cap=8*1024*1024
  try{
    let end=fs.fstatSync(fd).size, carry=Buffer.alloc(0),skip=true
    while(end){
      const len=Math.min(end,1024*1024),buf=Buffer.allocUnsafe(len)
      end-=len
      if(fs.readSync(fd,buf,0,len,end)!==len)throw Error('File changed during scan')
      let right=len
      while(right>0){
        const left=buf.lastIndexOf(10,right-1)
        if(!skip){
          const slice=buf.subarray(left+1,right)
          if(slice.length+carry.length<=cap)carry=carry.length?Buffer.concat([slice,carry]):slice
          else carry=null
          if(!carry){skip=true;carry=Buffer.alloc(0)}
        }
        if(left<0)break
        if(!skip&&carry.length)yield carry
        carry=Buffer.alloc(0);skip=false;right=left
      }
    }
    if(!skip&&carry.length)yield carry
  }finally{fs.closeSync(fd)}
}
function freshRow(name){
  return {name,at:null,context:null,limit:null,bins:since.map(stats),repeats:0,flags:[]}
}
function addFlag(row,s){if(!row.flags.includes(s))row.flags.push(s)}
let quota=null
function observeCodex(payload,t){
  const q=payload.rate_limits
  if(!validTime(t)||q?.limit_id!=='codex'||t<=Date.parse(quota?.observedAt??'1970-01-01'))return
  const windows=[]
  for(const raw of [q.primary,q.secondary]){
    if(!Number.isFinite(raw?.used_percent)||raw.used_percent<0||raw.used_percent>100||
       !count(raw.window_minutes)||raw.window_minutes===0||!count(raw.resets_at)||raw.resets_at*1000<=now||raw.resets_at>253402300799)continue
    windows.push({window:raw.window_minutes===10080?'Weekly (7 day)':raw.window_minutes+' min',usedPercent:raw.used_percent,
      remainingPercent:100-raw.used_percent,resetsAt:new Date(raw.resets_at*1000).toISOString()})
  }
  if(windows.length)quota={provider:'codex',source:'token_count.rate_limits',scope:'account',observedAt:new Date(t).toISOString(),windows}
}
function codexRow(name,file) {
  const row=freshRow(name)
  if(!file){addFlag(row,'No registered log');return row}
  let later=null
  for(const l of lines(file)){
    if(!l.includes('"token_count"'))continue
    let r;try{r=JSON.parse(l)}catch{continue}
    if(r.type!=='event_msg'||r.payload?.type!=='token_count')continue
    const i=r.payload.info, t=Date.parse(r.timestamp)
    observeCodex(r.payload,t)
    if(!validTime(t)||!i?.total_token_usage||!i.last_token_usage)continue
    const a=i.last_token_usage,u=i.total_token_usage
    if(row.at===null&&count(a.total_tokens)){
      row.at=t;row.context=a.total_tokens
      if(count(i.model_context_window)&&i.model_context_window>0)row.limit=i.model_context_window
    }
    if(later!==null&&u.total_tokens===later){row.repeats++;continue}
    if(later!==null&&u.total_tokens>later){addFlag(row,'Counter reset in sample');break}
    later=u.total_tokens
    if(t<start)break
    if(!accumulate(row.bins,t,a.total_tokens,a.cached_input_tokens,a.output_tokens))addFlag(row,'Incomplete counters')
  }
  if(!row.at)addFlag(row,'No metered calls')
  return row
}
function recognized(file,id) {
  // Only inspect title records to establish allowlist membership before counting usage.
  let scanned=0
  for(const line of lines(file)){
    scanned+=line.length
    if(scanned>8*1024*1024)break
    if(!line.includes('"custom-title"'))continue
    try{
      const r=JSON.parse(line)
      if(r.sessionId===id&&r.type==='custom-title')return allowed.has(r.customTitle)?r.customTitle:null
    }catch{}
  }
  return null
}
function claudeRow(file,id,registration=""){
  const row=freshRow(registration),seen=new Set()
  let oldest=null
  for(const l of lines(file)){
    if(!l.includes('"custom-title"')&&!l.includes('"usage"'))continue
    let r;try{r=JSON.parse(l)}catch{continue}
    if(r.sessionId!==id||r.isSidechain)continue
    if(r.type==='custom-title'&&!row.name){
      if(!allowed.has(r.customTitle))return null
      row.name=r.customTitle
      continue
    }
    if(r.type!=='assistant'||!r.message?.usage)continue
    const t=Date.parse(r.timestamp)
    if(!validTime(t))continue
    if(t<start-60000&&row.name)break
    if(t<start)continue
    const key=r.requestId||r.message.id
    if(!key){addFlag(row,'Missing request IDs');continue}
    if(seen.has(key)){row.repeats++;continue}
    const u=r.message.usage, amounts=[u.input_tokens,u.cache_read_input_tokens,u.cache_creation_input_tokens,u.output_tokens]
    if(!amounts.every(count)){addFlag(row,'Incomplete counters');continue}
    seen.add(key)
    const used=amounts[0]+amounts[1]+amounts[2]
    if(row.at===null||row.at<t){row.at=t;row.context=used}
    oldest=t
    accumulate(row.bins,t,used+u.output_tokens,u.cache_read_input_tokens,u.output_tokens)
  }
  return row.name&&oldest!==null?row:null
}
function collect(){
  const mapping=path.join(dir,'state','bindings.json')
  const names=fs.existsSync(mapping)?JSON.parse(fs.readFileSync(mapping,'utf8')):{}
  const people={}
  for(const [id,tag] of Object.entries(names)){
    if(restricted.has(tag))continue
    if(!/^[a-f\d-]{36}$/i.test(id)||!/^(claude|codex)-[a-z][a-z0-9-]{0,38}$/.test(tag))continue
    const label=tag.slice(tag.indexOf('-')+1),full=label[0].toUpperCase()+label.slice(1)
    if(tag.startsWith('claude-'))people[id]=full
    else codex[full]=id
  }
  const folder=path.join(homedir(),'.codex','sessions'), found={}
  if(Object.keys(codex).length&&fs.existsSync(folder))for(const name of fs.readdirSync(folder,{recursive:true})){
    if(!name.endsWith('.jsonl'))continue
    for(const [agent,id] of Object.entries(codex))if(name.endsWith(id+'.jsonl'))found[agent]=path.join(folder,name)
  }
  const rows={codex:Object.keys(codex).filter(n=>!restricted.has("codex-"+n.toLowerCase())).map(n=>codexRow(n,found[n])),claude:[]}
  const project=settings.ClaudeProject
  if(project&&fs.existsSync(project))for(const file of fs.readdirSync(project)){
    if(!/^[\da-f-]{36}\.jsonl$/i.test(file))continue
    const p=path.join(project,file),s=fs.lstatSync(p)
    if(!s.isFile()||s.mtimeMs<start)continue
    const id=file.slice(0,-6),registration=people[id]||recognized(p,id)
    if(!registration)continue
    const r=claudeRow(p,id,registration)
    if(r)rows.claude.push(r)
  }
  for(const row of rows.claude)if(rows.claude.some(x=>x!==row&&x.name===row.name))addFlag(row,'Title shared by multiple sessions')
  return rows
}
function selfTest(){
  const temp=fs.mkdtempSync(path.join(dir,'test-')),p=path.join(temp,'metrics.jsonl')
  try{
    const when=new Date(now-120000).toISOString()
    const c={timestamp:when,sessionId:'test',type:'assistant',requestId:'a',message:{usage:{input_tokens:25,cache_creation_input_tokens:20,cache_read_input_tokens:100,output_tokens:15}}}
    const a={timestamp:when,type:'event_msg',payload:{type:'token_count',info:{model_context_window:200,total_token_usage:{total_tokens:1800},last_token_usage:{total_tokens:150,cached_input_tokens:115,output_tokens:10}}}}
    fs.writeFileSync(p,[{sessionId:'test',type:'custom-title',customTitle:'Example'},c,c,{...c,requestId:'unrelated',sessionId:'other'},a,a,{padding:'x'.repeat(1050000)}].map(r=>JSON.stringify(r)).join('\r\n')+'\r\n{"partial":')
    const cl=claudeRow(p,'test'),cx=codexRow('test',p)
    assert.equal(cl.context,145);assert.equal(cl.bins[0].total,160);assert.equal(cl.repeats,1);assert.equal(cl.limit,null)
    assert.equal(cx.bins[0].total,150);assert.equal(cx.bins[0].cached,115);assert.equal(cx.repeats,1);assert.equal(cx.limit,200)
    assert.equal(claudeRow(p,'wrong'),null)
    const bins=since.map(stats);accumulate(bins,now-80*60000,100,30,20);assert.deepEqual(bins.map(b=>b.total),[0,0,100])
    observeCodex({rate_limits:{limit_id:'codex',primary:{used_percent:16,window_minutes:10080,resets_at:Math.ceil(now/1000)+60}}},now-300)
    observeCodex({rate_limits:{limit_id:'codex',primary:{used_percent:50,window_minutes:10080,resets_at:Math.ceil(now/1000)+60}}},now-400)
    observeCodex({rate_limits:{limit_id:'codex',primary:{used_percent:100,window_minutes:10080,resets_at:0}}},now-10)
    assert.equal(quota.windows[0].remainingPercent,84)
    assert.equal(quota.windows.length,1)
    console.log('12 checks passed')
  }finally{fs.unlinkSync(p);fs.rmdirSync(temp)}
}
if(process.argv.includes('--test'))selfTest()
else {
  const rows=collect()
  const data={at:now,since,rows}
  function publish(name,value){
    const f=path.join(dir,name+'.js'),temp=f+'.'+process.pid+'.tmp'
    fs.writeFileSync(temp,'window.'+name+'='+JSON.stringify(value)+';\n',{flag:'wx'})
    fs.renameSync(temp,f)
  }
  if(quota){
    let previous
    try{previous=JSON.parse(fs.readFileSync(path.join(dir,'codex.js'),'utf8').replace(/^window\.codex=/,'').replace(/;\s*$/,''))}catch{}
    if(!previous?.observedAt||Date.parse(previous.observedAt)<=Date.parse(quota.observedAt))publish('codex',quota)
  }
  publish('activity',data)
  for(const [key,list] of Object.entries(rows))for(const r of list)console.log(key,r.name,r.bins.map(b=>b.events),r.repeats,r.context,r.limit,r.flags)
}
