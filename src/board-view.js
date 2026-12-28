(() => {
  'use strict'
  const box=document.getElementById('registry')
  let last='',generation=0
  const safe=s=>String(s??'').replace(/[&<>"']/g,x=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[x]))
  const time=t=>new Date(t).toLocaleString(undefined,{day:'numeric',month:'short',hour:'numeric',minute:'2-digit'})
  const task=(s,scope)=>'<td>'+(s?safe(s):'<span class="muted">—</span>')+(scope?'<small>'+safe(scope)+'</small>':'')+'</td>'
  const labels={unexpected:'Unexpected shutdown',bugcheck:'Windows bug check',orderly:'Orderly shutdown',unknown:'Cause unknown','shutdown-requested':'Shutdown requested'}
  function render(){
    const info=window.relay
    if(!info?.board){box.textContent='Waiting for a local relay snapshot.';return}
    const b=info.board,r=info.recovery,stale=Date.now()-b.at>75000
    if(last===b.at+'-'+stale)return
    last=b.at+'-'+stale
    const goals=document.getElementById('goals')
    const limits=new Set((b.restricted||[]).map(a=>a.name))
    const ago=stale?'Last snapshot':'Updated'
    const fresh=document.getElementById('fresh'),metrics=document.getElementById('metrics')
    if(fresh)fresh.textContent=(stale?'Stale snapshot · ':ago+' ')+time(b.at)
    const active=b.agents.filter(a=>['working','waiting-lock','waiting-answer','idle','free'].includes(a.state)).length+(b.restricted||[]).filter(a=>a.state==='active').length
    const counts=[['Online',stale?'—':active],['Conflicts',b.conflicts.length],['Queued',b.locks.tickets.filter(t=>t.Phase==='waiting').length],['To review',r.interrupted.length+r.blocked.length]]
    if(metrics)metrics.innerHTML=counts.map(([k,v],i)=>'<div class="'+(v>0&&(i===1||i===3)?'flag':'')+'"><strong>'+v+'</strong><span>'+k+'</span></div>').join('')
    const group=(Array.isArray(info.goals)?info.goals:[]).filter(g=>g&&typeof g.title==='string').map((g,i)=>{
      const owners=(Array.isArray(g.owners)?g.owners:[]).filter(n=>typeof n==="string").filter(n=>!limits.has(n)).map(n=>safe(n.replace(/^(codex|claude)-/,'').replace(/^./,c=>c.toUpperCase()))).join(' · ')
      const link=typeof g.link==="string"&&/^[a-zA-Z0-9/. _-]+$/.test(g.link)&&!g.link.startsWith('/')?'<a href="'+safe(encodeURI(g.link))+'">'+safe(g.label)+' ↗</a>':''
      return '<article class="goal"><div class="spread"><span class="small">'+safe(g.state)+'</span><span class="number">'+String(i+1).padStart(2,'0')+'</span></div><h3>'+safe(g.title)+'</h3><div class="names">'+owners+'</div><p>'+safe(g.outcome)+'</p><p class="next"><b>Next</b> · '+safe(g.next)+'</p><p class="note">'+safe(g.open)+'</p>'+link+'</article>'
    }).join('')
    goals.innerHTML=group?'<div class="spread"><h2>Team goals</h2></div><div class="cards">'+group+'</div>':''
    const m=info.collector
    document.getElementById('collector').textContent=m?'Checked '+time(m.finished)+' · every '+m.minutes+' min'+(m.activity==='ok'?'':' · activity unavailable')+(m.claude.startsWith('vscode')?'':' · Claude panel unavailable'):'No automatic reading yet'
    const alerts=b.conflicts.map(c=>'<p class="alert"><strong>'+safe(c.scope)+'</strong> · '+safe(c.first)+' ('+c.left+') and '+safe(c.second)+' ('+c.right+') · '+safe(c.kind)+'</p>').join('')
    const ago2=t=>{const m=Math.max(0,Math.round((b.at-t)/60000));return m<90?m+' min':Math.round(m/60)+' h'}
    const chips=list=>(list||[]).map(x=>'<span class="chip">'+safe(x)+'</span>').join('')
    const roleRows=(b.roleHolders||[]).filter(r=>r.role!=='free').map(r=>'<p class="role"><b>'+safe(r.role)+'</b>'+(r.holders.map(h=>'<span class="chip'+(['offline','unknown','interrupted'].includes(h.state)?' off':'')+'" title="'+safe(h.state)+'">'+safe(h.name)+'</span>').join('')||'<span class="muted">no holder</span>')+'</p>').join('')
    const freeRows=(b.free||[]).map(f=>'<tr><td><b>'+safe(f.name)+'</b><small>'+safe(f.provider)+' · free '+ago2(f.since)+'</small></td>'+task(f.was,f.checkpoint)+'<td>'+(f.loaded?safe(f.loaded):'<span class="muted">—</span>')+'</td><td>'+chips(f.roles)+'</td></tr>').join('')
    const panels='<div class="roles" id="roles"><h3>Roles</h3>'+(roleRows||'<p class="note">No roles assigned.</p>')+'</div>'+
      '<div class="free" id="free"><h3>Free agents</h3>'+(freeRows?'<div class="tablewrap"><table><thead><tr><th>Agent</th><th>Last work</th><th>Loaded context</th><th>Roles</th></tr></thead><tbody>'+freeRows+'</tbody></table></div>':'<p class="note">No agent is free.</p>')+'</div>'
    const series=info.usage?.series||{},candidates=info.usage?.candidates||[]
    // Working share (green) and reported context (amber) per 15-minute sample over the last day.
    const spark=list=>{
      if(!list||list.length<2)return ''
      const x=i=>(i*96/(list.length-1)).toFixed(1),y=v=>(20-Math.min(100,Math.max(0,v))*0.2).toFixed(1)
      let ctx=null
      const work=list.map((s,i)=>x(i)+','+y((s.Working||0)/9000)).join(' ')
      const context=list.map((s,i)=>{if(typeof s.Context==='number')ctx=s.Context;return ctx===null?null:x(i)+','+y(ctx)}).filter(Boolean).join(' ')
      return '<svg class="spark" viewBox="0 0 96 20" width="96" height="20" aria-label="Activity over the last day"><polyline points="'+work+'" class="work"/>'+(context?'<polyline points="'+context+'" class="ctx"/>':'')+'</svg>'
    }
    const owned=name=>(Array.isArray(info.goals)?info.goals:[]).filter(g=>g&&Array.isArray(g.owners)&&g.owners.includes(name)).map(g=>'<span class="chip aim">'+safe(g.title)+(g.state?' · '+safe(g.state):'')+'</span>').join('')
    const retire=candidates.map(c=>'<p class="alert"><b>'+safe(c.name)+'</b> · '+(c.reasons||[]).map(safe).join(' · ')+'</p>').join('')
    const watch='<div class="retire" id="retire"><h3>Retirement candidates</h3><p class="note">A view for the coordinator or operator. Nothing is retired automatically.</p>'+(retire||'<p class="note">No candidates.</p>')+'</div>'
    const agents=b.agents.map(a=>'<tr><td><b>'+safe(a.Name)+'</b>'+chips((a.Roles||[]).filter(x=>x!=='free'))+owned(a.Name)+spark(series[a.Name])+'<small class="'+(a.Interrupted?'warn':'')+'">'+safe(stale?'last seen':a.ReportedBy?'via '+a.ReportedBy:a.state)+' · '+time(a.Seen)+'</small></td>'+task(a.Was)+task(a.Now,a.Touch)+task(a.Next,a.Plan)+task(a.Checkpoint)+'</tr>').join('')
    const locks=b.locks
    const gpu=locks.owner||(locks.gpuProviders.length?'No external reservation':'GPU grants disabled')
    const queue=locks.tickets.map(t=>'<p class="note">'+safe(t.Agent)+' · '+safe(t.Resource)+' · '+safe(t.Phase)+(t.position?' #'+t.position:'')+' · '+safe(t.Purpose)+'</p>').join('')
    const history=r.history.slice(0,4).map(h=>'<p>'+time(h.At)+' · '+safe(labels[h.Kind])+(h.Evidence.length?' · events '+h.Evidence.join(', '):'')+'</p>').join('')
    const pending=r.interrupted.map(a=>'<p class="alert">Check '+safe(a.Name)+' before resuming '+safe(a.Now)+(a.Checkpoint?' · '+safe(a.Checkpoint):'')+'</p>').join('')
    const restricted=(b.restricted||[]).map(a=>{
      const name=a.name.replace(/^(claude|codex)-/,'').replace(/^./,c=>c.toUpperCase())
      const status=a.state==='stale'||stale?'Awaiting update':a.state==='active'?'Active':a.state==='offline'?'Offline':'No report'
      const seen=a.seen?'Last seen '+time(a.seen):'No check-in yet'
      return '<tr class="restricted" id="'+safe(a.name)+'"><td><b>'+safe(name)+'</b><small>'+safe(a.name)+'</small></td><td colspan="4"><div class="presence"><strong>Restricted</strong><b>'+status+'</b><span>'+seen+'</span></div><small>Presence only. Only the local operator or the Claude coordinator can message this agent.</small></td></tr>'
    }).join('')
    const presence=document.getElementById('presence')
    if(presence)presence.innerHTML=(b.restricted||[]).map(a=>'<a href="#'+safe(a.name)+'">'+safe(a.name.replace(/^(claude|codex)-/,'').replace(/^./,c=>c.toUpperCase()))+' · restricted</a>').join('')
    const expanded=box.querySelector('details')?.open
    box.innerHTML='<div class="toolbar"><h2>Work by agent</h2><span class="'+(stale?'warn':'note')+'">'+(stale?'Stale snapshot':'Relay update')+' · '+time(b.at)+'</span></div>'+
      '<p class="note">Reported by agents. Scopes below tasks identify shared files and areas. A missing update does not mean an agent is free.</p>'+alerts+pending+panels+watch+
      '<div class="table"><div class="tablewrap"><table class="work"><thead><tr><th>Agent</th><th>Previous</th><th>Now</th><th>Next</th><th>Checkpoint</th></tr></thead><tbody>'+
      (restricted+agents||'<tr><td colspan="5">No agents have registered yet.</td></tr>')+'</tbody></table></div>'+
      '<div class="head"><div><span class="small">GPU · '+safe(locks.gpuProviders.join(', ')||'off')+' · '+locks.slots+' slot</span><p>'+safe(gpu)+'</p>'+queue+'</div><span class="note">Owner reported by lock file</span></div></div>'+
      '<details id="recovery" '+(expanded?'open':'')+'><summary>Recovery · '+safe(b.restart==='relay stopped normally'?'last stop was orderly':b.restart)+' · '+r.interrupted.length+' to review</summary>'+
      '<p>Relay started '+time(b.started)+'. Times below show the following Windows startup. Unexpected shutdowns can have several causes.</p>'+
      (history||'<p>Windows event history unavailable.</p>')+'<p>'+r.blocked.length+' blocked reservations · '+safe(r.pendingMail)+' pending mail exports</p></details>'
  }
  function refresh(){
    if(document.hidden)return
    const script=document.createElement('script')
    script.src='board.js?read='+ ++generation
    script.onload=script.onerror=()=>{script.remove();render()}
    document.head.appendChild(script)
  }
  render()
  const recovery=()=>{if(location.hash==='#recovery'){const d=box.querySelector('#recovery');if(d)d.open=true}}
  window.addEventListener?.('hashchange',recovery)
  if(typeof location!=='undefined')recovery()
  setInterval(refresh,15000)
  document.addEventListener('visibilitychange',refresh)
})()
