import fs from 'node:fs'
import vm from 'node:vm'
import assert from 'node:assert/strict'

const read=name=>fs.readFileSync(new URL('../src/'+name,import.meta.url),'utf8')
const elements={}
for(const id of ['stamp','range','basis','quota','rows','caption','registry','collector','presence','metrics','goals','fresh']){
  elements[id]={querySelector(){return null},children:Array.from({length:id==='range'?3:2},()=>({setAttribute(){}}))}
}
const window={}
const context=vm.createContext({window,document:{getElementById:id=>elements[id],addEventListener(){}},setInterval(){}})
const html=read('Usage.html').split('<script>')[1].split('</script>')[0]
const board=read('board-view.js')
vm.runInContext(html,context)
vm.runInContext(board,context)
assert.match(elements.stamp.textContent,/No activity/)
assert.match(elements.registry.textContent,/Waiting/)
const now=Date.now()
window.relay={
 board:{at:now,started:now,conflicts:[],agents:[],restricted:[],locks:{owner:'',gpuProviders:[],tickets:[],slots:1}},
 recovery:{blocked:[],interrupted:[],history:[],pendingMail:0},goals:[]
}
vm.runInContext(board,context)
assert.match(elements.registry.innerHTML,/GPU grants disabled/)
assert.match(elements.registry.innerHTML,/No agents/)
assert.doesNotMatch(elements.registry.innerHTML,/undefined/)
window.relay.board.agents.push({Name:'codex-example',Now:'<img src=x>',state:'working',Seen:now,Roles:['docs','free']})
window.relay.board.roleHolders=[{role:'docs',source:'settings',holders:[{name:'codex-example',state:'working'},{name:'claude-<b>',state:'offline'}]},{role:'free',source:'keyed',holders:[]}]
window.relay.board.free=[{name:'claude-free',provider:'claude',since:now-600000,was:'Old task',checkpoint:'half',loaded:'skill-a,<script>',roles:['review']}]
window.relay.board.restricted.push({name:'claude-guest',seen:now-100000,state:'stale'})
window.relay.goals.push({title:'Test',owners:['claude-guest','codex-example']})
vm.runInContext(board,context)
assert.match(elements.metrics.innerHTML,/1<\/strong><span>Online/)
assert.match(elements.registry.innerHTML,/&lt;img src=x&gt;/)
assert.match(elements.registry.innerHTML,/Awaiting update/)
assert.match(elements.presence.innerHTML,/Guest · restricted/)
assert.match(elements.registry.innerHTML,/<h3>Roles<\/h3><p class="role"><b>docs<\/b>/)
assert.match(elements.registry.innerHTML,/<span class="chip off" title="offline">claude-&lt;b&gt;<\/span>/)
assert.match(elements.registry.innerHTML,/<b>codex-example<\/b><span class="chip">docs<\/span><small/)
assert.match(elements.registry.innerHTML,/<h3>Free agents<\/h3>.*claude-free.*free 10 min.*Old task.*skill-a,&lt;script&gt;.*review/)
assert.doesNotMatch(elements.registry.innerHTML,/<b>free<\/b>/)
assert.doesNotMatch(elements.goals.innerHTML,/Guest|undefined/)
const bins=[10,20,30].map(total=>({total,cached:3,events:1,output:1}))
window.activity={at:now,rows:{codex:[{name:'Example',flags:[],bins}],claude:[]}}
const second=vm.createContext({window,document:context.document})
vm.runInContext(html,second)
for(let i=0;i<3;i++)for(let k=0;k<2;k++){
  elements.range.children[i].onclick()
  elements.basis.children[k].onclick()
  assert(elements.rows.innerHTML.includes('title="'+(bins[i].total-3*k)+'"'))
  assert.doesNotMatch(elements.rows.innerHTML,/NaN|undefined|Infinity|<script/)
}
console.log('Empty dashboard, activity filters, status, escaping and limited presence passed')
